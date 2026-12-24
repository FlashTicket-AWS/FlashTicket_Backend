using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.Core;
using Amazon.Lambda.DynamoDBEvents;
using Amazon.Scheduler;
using Amazon.Scheduler.Model;

namespace SeatService.Lambda;

public sealed record ExpiryRequest(string HoldId, string EventId, long ExpiresAt);
public sealed record ExpiryResult(string HoldId, bool Expired);
public sealed record ScheduleOptions(string GroupName, string FunctionArn, string RoleArn, string FailureQueueArn);
public interface IHoldSchedulePlanner { Task<string> Ensure(ExpiryRequest request); }
public interface IExpiryOperation { Task<bool> Expire(ExpiryRequest request); }
public sealed class DynamoDbExpiryOperation(DynamoDbHolds holds) : IExpiryOperation
{
    public Task<bool> Expire(ExpiryRequest request) => holds.ExpireIfDue(request.HoldId, request.EventId, null, request.ExpiresAt);
}

public sealed class HoldSchedulePlanner(IAmazonDynamoDB database, IAmazonScheduler scheduler, string holdsTable,
    ScheduleOptions options, TimeProvider clock) : IHoldSchedulePlanner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<string> Ensure(ExpiryRequest request)
    {
        Validate(request);
        var row = (await database.GetItemAsync(new GetItemRequest
        {
            TableName = holdsTable, ConsistentRead = true,
            Key = new() { ["holdId"] = new AttributeValue { S = request.HoldId } }
        })).Item;
        if (row is null || row.Count == 0 || row["status"].S != "HELD") return "NOT_ACTIVE";
        if (row["eventId"].S != request.EventId || long.Parse(row["expiresAt"].N, CultureInfo.InvariantCulture) != request.ExpiresAt)
            return "STALE_RECORD";
        if (row.ContainsKey("boundOrderId")) return "ORDER_BOUND";
        var deadline = DateTimeOffset.FromUnixTimeSeconds(request.ExpiresAt);
        // A delayed stream record must schedule in the future rather than create a past one-time job.
        var runAt = deadline <= clock.GetUtcNow().AddSeconds(15) ? clock.GetUtcNow().AddMinutes(1) : deadline;
        var name = ScheduleName(request.HoldId);
        var input = JsonSerializer.Serialize(request, Json);
        try
        {
            await scheduler.CreateScheduleAsync(new CreateScheduleRequest
            {
                Name = name, GroupName = options.GroupName, ClientToken = request.HoldId,
                ScheduleExpression = "at(" + runAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + ")",
                ScheduleExpressionTimezone = "UTC", State = ScheduleState.ENABLED,
                FlexibleTimeWindow = new() { Mode = FlexibleTimeWindowMode.OFF },
                ActionAfterCompletion = ActionAfterCompletion.DELETE,
                Target = new()
                {
                    Arn = options.FunctionArn, RoleArn = options.RoleArn, Input = input,
                    DeadLetterConfig = new() { Arn = options.FailureQueueArn },
                    RetryPolicy = new() { MaximumEventAgeInSeconds = 3600, MaximumRetryAttempts = 3 }
                }
            });
            return "CREATED";
        }
        catch (Amazon.Scheduler.Model.ConflictException)
        {
            var existing = await scheduler.GetScheduleAsync(new GetScheduleRequest { Name = name, GroupName = options.GroupName });
            if (existing.Target is null || existing.Target.Arn != options.FunctionArn || existing.Target.RoleArn != options.RoleArn || string.IsNullOrWhiteSpace(existing.Target.Input))
                throw new InvalidOperationException("An incompatible schedule already exists for this hold.");
            var payload = JsonSerializer.Deserialize<ExpiryRequest>(existing.Target.Input, Json);
            if (payload != request ||
                existing.State != ScheduleState.ENABLED || existing.ActionAfterCompletion != ActionAfterCompletion.DELETE ||
                existing.ScheduleExpressionTimezone != "UTC" || existing.Target.DeadLetterConfig?.Arn != options.FailureQueueArn ||
                existing.Target.RetryPolicy?.MaximumRetryAttempts != 3 || existing.Target.RetryPolicy?.MaximumEventAgeInSeconds != 3600 ||
                existing.FlexibleTimeWindow?.Mode != FlexibleTimeWindowMode.OFF || existing.ScheduleExpression is null || !existing.ScheduleExpression.StartsWith("at(", StringComparison.Ordinal))
                throw new InvalidOperationException("An incompatible schedule already exists for this hold.");
            return "ALREADY_EXISTS";
        }
    }
    public static string ScheduleName(string holdId) => "expire-" + holdId;
    public static void Validate(ExpiryRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.HoldId) || !request.HoldId.StartsWith("hold_", StringComparison.Ordinal) ||
            request.HoldId.Length > 50 || request.HoldId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) || request.ExpiresAt <= 0)
            throw new ArgumentException("Invalid expiry request.");
        DynamoDbHolds.ValidateEvent(request.EventId);
        _ = DateTimeOffset.FromUnixTimeSeconds(request.ExpiresAt);
    }
}

public sealed class ExpiryFunction
{
    private readonly IExpiryOperation operation;
    private readonly TimeProvider clock;
    public ExpiryFunction()
    {
        clock = TimeProvider.System;
        var holds = new DynamoDbHolds(new AmazonDynamoDBClient(), Required("EVENTS_TABLE"), Required("SEATS_TABLE"), Required("HOLDS_TABLE"), clock);
        operation = new DynamoDbExpiryOperation(holds);
    }
    public ExpiryFunction(IExpiryOperation operation, TimeProvider clock) { this.operation = operation; this.clock = clock; }
    public async Task<ExpiryResult> Handle(ExpiryRequest request, ILambdaContext context)
    {
        HoldSchedulePlanner.Validate(request);
        if (clock.GetUtcNow().ToUnixTimeSeconds() < request.ExpiresAt)
            throw new InvalidOperationException("Hold deadline has not arrived; retry later.");
        bool expired;
        try { expired = await operation.Expire(request); }
        catch (SeatRequestException ex) when (ex.Code == "HOLD_BOUND_TO_ORDER") { expired = false; }
        context.Logger.LogLine(JsonSerializer.Serialize(new { action = "HoldExpiry", request.HoldId, request.ExpiresAt, expired }));
        return new(request.HoldId, expired);
    }
    private static string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Missing " + name);
}

public sealed record StreamFailure([property: JsonPropertyName("itemIdentifier")] string ItemIdentifier);
public sealed record StreamResult([property: JsonPropertyName("batchItemFailures")] List<StreamFailure> BatchItemFailures);
public sealed class HoldScheduleFunction
{
    private readonly IHoldSchedulePlanner planner;
    public HoldScheduleFunction() : this(new HoldSchedulePlanner(new AmazonDynamoDBClient(), new AmazonSchedulerClient(), Required("HOLDS_TABLE"),
        new(Required("SCHEDULE_GROUP"), Required("EXPIRY_FUNCTION_ARN"), Required("SCHEDULER_ROLE_ARN"), Required("EXPIRY_FAILURE_QUEUE_ARN")), TimeProvider.System)) { }
    public HoldScheduleFunction(IHoldSchedulePlanner planner) => this.planner = planner;
    public async Task<StreamResult> Handle(DynamoDBEvent input, ILambdaContext context)
    {
        var failures = new List<StreamFailure>();
        foreach (var record in input.Records)
        {
            if (Convert.ToString(record.EventName, CultureInfo.InvariantCulture) != "INSERT") continue;
            var sequence = record.Dynamodb?.SequenceNumber ?? throw new InvalidOperationException("Missing stream sequence number.");
            try
            {
                var image = record.Dynamodb!.NewImage;
                if (image is null || image["status"].S != "HELD") continue;
                var request = new ExpiryRequest(image["holdId"].S, image["eventId"].S, long.Parse(image["expiresAt"].N, CultureInfo.InvariantCulture));
                var outcome = await planner.Ensure(request);
                context.Logger.LogLine(JsonSerializer.Serialize(new { action = "ScheduleHoldExpiry", request.HoldId, outcome }));
            }
            catch (Exception ex)
            {
                failures.Add(new(sequence));
                context.Logger.LogLine($"ScheduleRegistrationFailed type={ex.GetType().Name} sequence={sequence}");
            }
        }
        return new(failures);
    }
    private static string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Missing " + name);
}
