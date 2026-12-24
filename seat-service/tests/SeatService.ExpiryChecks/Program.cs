using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.Core;
using Amazon.Lambda.DynamoDBEvents;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Runtime;
using Amazon.Scheduler;
using Amazon.Scheduler.Model;
using SeatService.Lambda;

var failures = 0;
var options = new ScheduleOptions("group", "function-arn", "role-arn", "queue-arn");
var clock = new FixedClock();
var request = new ExpiryRequest("hold_abc", "evt_01", clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds());
await Check("one-time job uses original UTC deadline, auto-delete and bounded retry", async () =>
{
    using var db = new FakeDatabase(request);
    using var scheduler = new FakeScheduler();
    var planner = new HoldSchedulePlanner(db, scheduler, "holds", options, clock);
    Assert(await planner.Ensure(request) == "CREATED");
    var call = scheduler.Last!;
    Assert(call.Name == "expire-hold_abc" && call.GroupName == "group");
    Assert(call.ScheduleExpression == "at(2027-01-01T00:10:00)" && call.ScheduleExpressionTimezone == "UTC");
    Assert(call.ActionAfterCompletion == ActionAfterCompletion.DELETE && call.FlexibleTimeWindow.Mode == FlexibleTimeWindowMode.OFF);
    Assert(call.Target.Arn == "function-arn" && call.Target.RoleArn == "role-arn");
    Assert(call.Target.DeadLetterConfig.Arn == "queue-arn" && call.Target.RetryPolicy.MaximumRetryAttempts == 3);
});
await Check("duplicate stream delivery validates and reuses existing job", async () =>
{
    using var db = new FakeDatabase(request);
    using var scheduler = new FakeScheduler();
    var planner = new HoldSchedulePlanner(db, scheduler, "holds", options, clock);
    await planner.Ensure(request);
    Assert(await planner.Ensure(request) == "ALREADY_EXISTS" && scheduler.Created == 1);
    scheduler.Mismatch = true;
    await Throws<InvalidOperationException>(() => planner.Ensure(request));
});
await Check("terminal, order-bound and stale records do not create a schedule", async () =>
{
    using var db = new FakeDatabase(request);
    using var scheduler = new FakeScheduler();
    var planner = new HoldSchedulePlanner(db, scheduler, "holds", options, clock);
    db.State = "EXPIRED";
    Assert(await planner.Ensure(request) == "NOT_ACTIVE");
    db.State = "HELD"; db.Bound = true;
    Assert(await planner.Ensure(request) == "ORDER_BOUND");
    db.Bound = false;
    Assert(await planner.Ensure(request with { ExpiresAt = request.ExpiresAt + 1 }) == "STALE_RECORD");
    Assert(scheduler.Created == 0);
});
await Check("overdue stream record runs soon without extending the hold deadline", async () =>
{
    using var db = new FakeDatabase(request);
    using var scheduler = new FakeScheduler();
    var late = new FixedClock { Now = DateTimeOffset.FromUnixTimeSeconds(request.ExpiresAt + 10) };
    await new HoldSchedulePlanner(db, scheduler, "holds", options, late).Ensure(request);
    Assert(scheduler.Last!.ScheduleExpression == "at(2027-01-01T00:11:10)");
    var payload = JsonSerializer.Deserialize<ExpiryRequest>(scheduler.Last.Target.Input, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    Assert(payload == request);
});
await Check("early invocation retries instead of releasing; due and duplicate calls are safe", async () =>
{
    var operation = new FakeExpiry();
    var localClock = new FixedClock();
    var function = new ExpiryFunction(operation, localClock);
    await Throws<InvalidOperationException>(() => function.Handle(request, new TestContext()));
    Assert(operation.Calls == 0);
    localClock.Now = DateTimeOffset.FromUnixTimeSeconds(request.ExpiresAt);
    Assert((await function.Handle(request, new TestContext())).Expired);
    Assert(!(await function.Handle(request, new TestContext())).Expired && operation.Last == request);
});
await Check("old schedule deadline cannot release a changed hold", async () =>
{
    using var db = new FakeDatabase(request);
    var now = new FixedClock { Now = DateTimeOffset.FromUnixTimeSeconds(request.ExpiresAt + 60) };
    var holds = new DynamoDbHolds(db, "events", "seats", "holds", now);
    Assert(!await holds.ExpireIfDue(request.HoldId, request.EventId, null, request.ExpiresAt - 1));
    Assert(db.Writes == 0);
});
await Check("partial stream failures return the failed sequence number only", async () =>
{
    const string json = """
    {"Records":[
      {"eventName":"INSERT","eventID":"one","dynamodb":{"SequenceNumber":"100","NewImage":{"status":{"S":"HELD"},"holdId":{"S":"hold_good"},"eventId":{"S":"evt_01"},"expiresAt":{"N":"1800000000"}}}},
      {"eventName":"INSERT","eventID":"two","dynamodb":{"SequenceNumber":"101","NewImage":{"status":{"S":"HELD"},"holdId":{"S":"hold_bad"},"eventId":{"S":"evt_01"},"expiresAt":{"N":"1800000000"}}}},
      {"eventName":"MODIFY","eventID":"three","dynamodb":{"SequenceNumber":"102"}}
    ]}
    """;
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
    var input = new DefaultLambdaJsonSerializer().Deserialize<DynamoDBEvent>(stream);
    var planner = new FakePlanner();
    var result = await new HoldScheduleFunction(planner).Handle(input, new TestContext());
    Assert(planner.Calls == 2 && result.BatchItemFailures.Count == 1 && result.BatchItemFailures[0].ItemIdentifier == "101");
    Assert(JsonSerializer.Serialize(result).Contains("\"batchItemFailures\":[{\"itemIdentifier\":\"101\"}]"));
});
Console.WriteLine(failures == 0 ? "All 7 expiry checks passed." : $"{failures} expiry check(s) failed.");
return failures == 0 ? 0 : 1;

async Task Check(string name, Func<Task> run)
{
    try { await run(); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + ex.Message); }
}
static void Assert(bool condition) { if (!condition) throw new Exception("Assertion failed."); }
static async Task Throws<T>(Func<Task> run) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
sealed class FixedClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}
sealed class FakeDatabase(ExpiryRequest original) : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"), RegionEndpoint.APSouth1)
{
    public string State { get; set; } = "HELD";
    public bool Bound { get; set; }
    public int Writes { get; private set; }
    public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken cancellationToken = default)
    {
        var row = new Dictionary<string, AttributeValue>
        {
            ["holdId"] = new() { S = original.HoldId }, ["eventId"] = new() { S = original.EventId },
            ["userId"] = new() { S = "buyer" }, ["status"] = new() { S = State },
            ["expiresAt"] = new() { N = original.ExpiresAt.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            ["seatIds"] = new() { L = [new() { S = "A01" }] }, ["totalPrice"] = new() { N = "250000" }
        };
        if (Bound) row["boundOrderId"] = new() { S = "ord_test" };
        return Task.FromResult(new GetItemResponse { Item = row });
    }
    public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(TransactWriteItemsRequest request, CancellationToken cancellationToken = default)
    {
        Writes++;
        throw new InvalidOperationException("Unexpected database write.");
    }
}
sealed class FakeScheduler() : AmazonSchedulerClient(new BasicAWSCredentials("local", "local"), RegionEndpoint.APSouth1)
{
    public CreateScheduleRequest? Last { get; private set; }
    public int Created { get; private set; }
    public bool Mismatch { get; set; }
    public override Task<CreateScheduleResponse> CreateScheduleAsync(CreateScheduleRequest request, CancellationToken cancellationToken = default)
    {
        if (Created > 0) throw new Amazon.Scheduler.Model.ConflictException("Exists");
        Last = request; Created++;
        return Task.FromResult(new CreateScheduleResponse());
    }
    public override Task<GetScheduleResponse> GetScheduleAsync(GetScheduleRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GetScheduleResponse
        {
            Target = Mismatch ? new() { Arn = "other" } : Last!.Target,
            State = Last!.State, ActionAfterCompletion = Last.ActionAfterCompletion,
            FlexibleTimeWindow = Last.FlexibleTimeWindow, ScheduleExpression = Last.ScheduleExpression,
            ScheduleExpressionTimezone = Last.ScheduleExpressionTimezone
        });
}
sealed class FakeExpiry : IExpiryOperation
{
    public int Calls { get; private set; }
    public ExpiryRequest? Last { get; private set; }
    public Task<bool> Expire(ExpiryRequest request) { Last = request; Calls++; return Task.FromResult(Calls == 1); }
}
sealed class FakePlanner : IHoldSchedulePlanner
{
    public int Calls { get; private set; }
    public Task<string> Ensure(ExpiryRequest request)
    {
        Calls++;
        if (request.HoldId == "hold_bad") throw new InvalidOperationException("Simulated failure");
        return Task.FromResult("CREATED");
    }
}
sealed class TestContext : ILambdaContext
{
    public string AwsRequestId => "test";
    public IClientContext ClientContext => null!;
    public string FunctionName => "test";
    public string FunctionVersion => "1";
    public ICognitoIdentity Identity => null!;
    public string InvokedFunctionArn => "test";
    public ILambdaLogger Logger { get; } = new TestLogger();
    public string LogGroupName => "test";
    public string LogStreamName => "test";
    public int MemoryLimitInMB => 256;
    public TimeSpan RemainingTime => TimeSpan.FromSeconds(30);
}
sealed class TestLogger : ILambdaLogger
{
    public void Log(string message) { }
    public void LogLine(string message) { }
}
