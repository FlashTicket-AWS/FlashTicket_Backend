// End-to-end acceptance on real AWS (no mocks): real Seat holds (DynamoDbHolds), real Order
// store, Seat internal Step Functions, payment workflow, Tickets table, private S3, EventBridge
// and, with --with-expiry, EventBridge Scheduler + Pipes + HoldExpired consumer.
// Compute that would run in the Order/Seat Lambda runs in this process because Lambda is blocked.
using System.Diagnostics;
using System.Text.Json;
using Amazon;
using Amazon.CloudFormation;
using ExecutionStatus = Amazon.StepFunctions.ExecutionStatus;
using InvalidOperationException = System.InvalidOperationException;
using Amazon.CloudFormation.Model;
using Amazon.CloudWatchLogs;
using Amazon.CloudWatchLogs.Model;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.Scheduler;
using Amazon.Scheduler.Model;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.StepFunctions;
using Amazon.StepFunctions.Model;
using OrderService.Lambda;
using SeatService.Lambda;

var argsList = args.ToList();
string Arg(string name, string? fallback = null)
{
    var index = argsList.IndexOf(name);
    return index >= 0 && index + 1 < argsList.Count ? argsList[index + 1] : fallback ?? throw new ArgumentException("Missing " + name);
}
if (!argsList.Contains("--allow-aws-writes")) { Console.Error.WriteLine("Pass --allow-aws-writes: this creates real AWS data and executions."); return 2; }
var account = Arg("--account"); var profile = Arg("--profile", "flashticket-seat"); var stage = Arg("--stage", "dev");
var evidencePath = Arg("--evidence", "docs/evidence/order-e2e-aws.json");
var withExpiry = argsList.Contains("--with-expiry"); var keep = argsList.Contains("--keep");
var region = RegionEndpoint.APSouth1;
if (!new CredentialProfileStoreChain().TryGetAWSCredentials(profile, out var credentials)) throw new InvalidOperationException("Run aws login first.");
using (var sts = new AmazonSecurityTokenServiceClient(credentials, region))
    if ((await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest())).Account != account) throw new InvalidOperationException("Wrong account; nothing written.");

using var cfn = new AmazonCloudFormationClient(credentials, region);
async Task<Dictionary<string, string>> Outputs(string stack) =>
    (await cfn.DescribeStacksAsync(new DescribeStacksRequest { StackName = stack })).Stacks[0].Outputs.ToDictionary(o => o.OutputKey, o => o.OutputValue);
var seatData = await Outputs($"flashticket-seat-data-{stage}");
var seatIntegration = await Outputs($"flashticket-seat-integration-{stage}");
var orderData = await Outputs($"flashticket-order-data-{stage}");
var orderWorkflow = await Outputs($"flashticket-order-workflow-{stage}");
string eventsTable = seatData["EventsTableName"], seatsTable = seatData["SeatsTableName"], holdsTable = seatData["HoldsTableName"];
string ordersTable = orderData["OrdersTableName"], ticketsTable = orderData["TicketsTableName"], bucket = orderData["TicketsBucketName"];
string paymentArn = orderWorkflow["PaymentStateMachineArn"], auditLog = seatIntegration["EventAuditLogGroup"], scheduleGroup = seatIntegration["ScheduleGroupName"];

using var ddb = new AmazonDynamoDBClient(credentials, region);
using var sfn = new AmazonStepFunctionsClient(credentials, region);
using var s3 = new AmazonS3Client(credentials, region);
using var logs = new AmazonCloudWatchLogsClient(credentials, region);
using var scheduler = new AmazonSchedulerClient(credentials, region);
var seat = new DynamoDbHolds(ddb, eventsTable, seatsTable, holdsTable, TimeProvider.System);
var orders = new Orders(new DynamoDbOrders(ddb, ordersTable), new OrderService.Lambda.SeatClient(sfn, seatIntegration["GetHoldArn"]),
    TimeProvider.System, new PaymentWorkflow(sfn, paymentArn));

var runId = Guid.NewGuid().ToString("N")[..12];
var eventId = $"evt_e2e_{runId}";
string Buyer(string name) => $"e2e-{runId}-{name}";
var created = new Created();
var checks = new List<object>();
var failed = 0;
var started = DateTimeOffset.UtcNow;

async Task Check(string name, Func<Task<object>> body)
{
    var watch = Stopwatch.StartNew();
    try { var detail = await body(); checks.Add(new { name, passed = true, ms = watch.ElapsedMilliseconds, detail }); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; checks.Add(new { name, passed = false, ms = watch.ElapsedMilliseconds, error = ex.Message }); Console.WriteLine($"FAIL {name}: {ex.Message}"); }
}
static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task<Dictionary<string, AttributeValue>> Row(string table, Dictionary<string, AttributeValue> key) =>
    (await ddb.GetItemAsync(new GetItemRequest { TableName = table, Key = key, ConsistentRead = true })).Item ?? [];
Dictionary<string, AttributeValue> K(string name, string value) => new() { [name] = new AttributeValue { S = value } };
Dictionary<string, AttributeValue> SeatKey(string seatId) => new() { ["eventId"] = new AttributeValue { S = eventId }, ["seatId"] = new AttributeValue { S = seatId } };
async Task<string> Expect(string code, Func<Task> action)
{
    try { await action(); }
    catch (SeatRequestException ex) when (ex.Code == code) { return code; }
    catch (OrderException ex) when (ex.Code == code) { return code; }
    throw new Exception("Expected " + code);
}
async Task<DescribeExecutionResponse> WaitExecution(string orderId)
{
    var arn = paymentArn.Replace(":stateMachine:", ":execution:") + ":" + orderId;
    for (var i = 0; i < 90; i++)
    {
        var execution = await sfn.DescribeExecutionAsync(new DescribeExecutionRequest { ExecutionArn = arn });
        if (execution.Status != ExecutionStatus.RUNNING) return execution;
        await Task.Delay(2000);
    }
    throw new TimeoutException("Payment execution did not finish in 180 s.");
}
async Task<bool> AuditContains(string detailType, string id, DateTimeOffset since)
{
    for (var i = 0; i < 30; i++)
    {
        var found = await logs.FilterLogEventsAsync(new FilterLogEventsRequest
        {
            LogGroupName = auditLog, StartTime = since.AddMinutes(-1).ToUnixTimeMilliseconds(),
            FilterPattern = $"\"{detailType}\" \"{id}\""
        });
        if (found.Events.Count > 0) return true;
        await Task.Delay(3000);
    }
    return false;
}
async Task<HoldItem> Hold(string buyer, params string[] seats)
{
    var hold = await seat.Create(eventId, buyer, seats);
    created.Holds.Add(hold.HoldId);
    return hold;
}
async Task<OrderItem> NewOrder(HoldItem hold)
{
    var result = await orders.Create(hold.HoldId, hold.UserId);
    created.Orders.Add(result.Order.OrderId); created.Claims.Add("HOLD#" + hold.HoldId);
    return result.Order;
}

try
{
    // Isolated fixture event; the demo evt_01 inventory is never touched.
    await ddb.PutItemAsync(new PutItemRequest { TableName = eventsTable, ConditionExpression = "attribute_not_exists(eventId)", Item = new()
    {
        ["eventId"] = new() { S = eventId }, ["name"] = new() { S = "FlashTicket E2E " + runId },
        ["startsAt"] = new() { S = "2027-01-19T12:00:00Z" }, ["venue"] = new() { S = "E2E fixture" }
    } });
    created.Event = true;
    foreach (var seatId in Enumerable.Range(1, 6).Select(i => $"S{i:00}"))
        await ddb.PutItemAsync(new PutItemRequest { TableName = seatsTable, ConditionExpression = "attribute_not_exists(seatId)", Item = new()
        {
            ["eventId"] = new() { S = eventId }, ["seatId"] = new() { S = seatId }, ["entityType"] = new() { S = "SEAT" },
            ["price"] = new() { N = "250000" }, ["status"] = new() { S = "AVAILABLE" }, ["revision"] = new() { N = "0" }
        } });

    HoldItem? expiringHold = null; OrderItem? expiringOrder = null;
    if (withExpiry)
    {
        // Started first so the 10-minute wait overlaps with the other checks.
        expiringHold = await Hold(Buyer("d"), "S05");
        expiringOrder = await NewOrder(expiringHold);
    }

    OrderItem paidOrder = null!; HoldItem paidHold = null!;
    await Check("TC06/TC08: hold -> order -> 8 concurrent pays with one key -> one workflow -> PAID, SOLD, tickets, S3, OrderPaid", async () =>
    {
        paidHold = await Hold(Buyer("a"), "S01", "S02");
        paidOrder = await NewOrder(paidHold);
        var replay = await orders.Create(paidHold.HoldId, paidHold.UserId);
        Assert(!replay.Created && replay.Order.OrderId == paidOrder.OrderId && paidOrder.TotalPrice == 500000, "Order replay or price wrong.");
        await Expect("ORDER_NOT_FOUND", () => orders.Get(paidOrder.OrderId, Buyer("intruder")));
        var since = DateTimeOffset.UtcNow;
        var key = "e2e-" + runId + "-pay";
        var pays = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => orders.Pay(paidOrder.OrderId, paidHold.UserId, key, "sim_ok")));
        Assert(pays.All(p => p.Order.Status is "PROCESSING" or "PAID"), "Concurrent pay returned an unexpected state.");
        await Expect("PAYMENT_ALREADY_SUBMITTED", () => orders.Pay(paidOrder.OrderId, paidHold.UserId, "e2e-other-key", "sim_ok"));
        await Expect("IDEMPOTENCY_KEY_REUSED", () => orders.Pay(paidOrder.OrderId, paidHold.UserId, key, "sim_decline"));
        var execution = await WaitExecution(paidOrder.OrderId);
        Assert(execution.Status == ExecutionStatus.SUCCEEDED, "Payment execution " + execution.Status + " " + execution.Error + " " + execution.Cause);
        var order = await orders.Get(paidOrder.OrderId, paidHold.UserId);
        Assert(order.Status == "PAID" && order.PaymentResult == "APPROVED" && order.Tickets is { Count: 2 }, "Order not PAID with two tickets.");
        foreach (var ticket in order.Tickets!)
        {
            created.Tickets.Add(ticket.TicketId);
            var stored = await Row(ticketsTable, K("ticketId", ticket.TicketId));
            Assert(stored["status"].S == "VALID" && stored["userId"].S == paidHold.UserId && ticket.QrContent.EndsWith(stored["qrCode"].S), "Ticket row mismatch.");
            var key3 = stored["s3Key"].S; created.Objects.Add(key3);
            var head = await s3.GetObjectMetadataAsync(bucket, key3);
            Assert(head.ServerSideEncryptionMethod == ServerSideEncryptionMethod.AES256, "Ticket object not encrypted.");
        }
        foreach (var seatId in new[] { "S01", "S02" })
        {
            var row = await Row(seatsTable, SeatKey(seatId));
            Assert(row["status"].S == "SOLD" && row["orderId"].S == paidOrder.OrderId && !row.ContainsKey("expiresAt"), seatId + " not SOLD for the order.");
        }
        var holdRow = await Row(holdsTable, K("holdId", paidHold.HoldId));
        Assert(holdRow["status"].S == "SOLD" && holdRow["soldOrderId"].S == paidOrder.OrderId, "Hold not SOLD.");
        var counter = await Row(seatsTable, SeatKey("COUNTER#" + paidHold.UserId));
        Assert(counter["reservedCount"].N == "2" && !(counter.TryGetValue("activeHoldIds", out var set) && set.SS.Contains(paidHold.HoldId)), "Counter must keep SOLD seats and drop the hold id.");
        // Re-delivering the same start must not create a second payment or tickets.
        await new PaymentWorkflow(sfn, paymentArn).Start(paidOrder.OrderId);
        var again = await orders.Get(paidOrder.OrderId, paidHold.UserId);
        Assert(again.Tickets!.Count == 2 && again.Tickets.Select(t => t.TicketId).SequenceEqual(order.Tickets.Select(t => t.TicketId)), "Duplicate tickets.");
        Assert(await AuditContains("OrderPaid", paidOrder.OrderId, since), "OrderPaid not observed on the bus.");
        return new { order.OrderId, order.Status, tickets = order.Tickets.Count, order.EmailStatus, concurrentPays = 8, executionArn = execution.ExecutionArn };
    });
    await Check("Sold seats stay sold: buyer release and other buyers are rejected", async () =>
    {
        var release = await Expect("HOLD_NOT_RELEASABLE", () => seat.Release(paidHold.HoldId, paidHold.UserId));
        var other = await Expect("SEAT_NOT_AVAILABLE", () => seat.Create(eventId, Buyer("b2"), ["S01"]));
        return new { release, other };
    });
    await Check("TC07: declined payment -> FAILED, exactly that hold released, quota restored, OrderFailed", async () =>
    {
        var hold = await Hold(Buyer("b"), "S03");
        var order = await NewOrder(hold);
        var since = DateTimeOffset.UtcNow;
        await orders.Pay(order.OrderId, hold.UserId, "e2e-" + runId + "-decline", "sim_decline");
        var execution = await WaitExecution(order.OrderId);
        Assert(execution.Status == ExecutionStatus.SUCCEEDED, "Decline execution " + execution.Status + " " + execution.Cause);
        var final = await orders.Get(order.OrderId, hold.UserId);
        Assert(final.Status == "FAILED" && final.FailureReason == "PAYMENT_DECLINED" && final.RefundStatus == "NOT_CHARGED" && final.Tickets is null, "Order not FAILED cleanly.");
        var holdRow = await Row(holdsTable, K("holdId", hold.HoldId));
        var seatRow = await Row(seatsTable, SeatKey("S03"));
        var counter = await Row(seatsTable, SeatKey("COUNTER#" + hold.UserId));
        Assert(holdRow["status"].S == "RELEASED" && holdRow["releaseReason"].S == "ORDER_FAILED", "Hold not released for the order.");
        Assert(seatRow["status"].S == "AVAILABLE" && !seatRow.ContainsKey("holdId") && counter["reservedCount"].N == "0", "Seat or quota not restored.");
        var rehold = await Hold(Buyer("c"), "S03");
        await seat.Release(rehold.HoldId, rehold.UserId);
        Assert(await AuditContains("OrderFailed", order.OrderId, since), "OrderFailed not observed on the bus.");
        return new { order.OrderId, final.Status, final.FailureReason, seatAvailableAgain = true };
    });
    await Check("SEAT-12 registrar: Holds Stream -> Pipe -> one-time schedule at the hold deadline", async () =>
    {
        var hold = paidHold;
        for (var i = 0; i < 20; i++)
        {
            try
            {
                var schedule = await scheduler.GetScheduleAsync(new GetScheduleRequest { GroupName = scheduleGroup, Name = "expire-" + hold.HoldId });
                Assert(schedule.ActionAfterCompletion == ActionAfterCompletion.DELETE && schedule.Target.Input.Contains(hold.HoldId), "Schedule malformed.");
                return new { schedule = schedule.Name, schedule.ScheduleExpression };
            }
            catch (Amazon.Scheduler.Model.ResourceNotFoundException) { await Task.Delay(3000); }
        }
        throw new Exception("No schedule was created from the Holds stream.");
    });
    if (withExpiry)
        await Check("TC05/ORDER-15: scheduler expires the unpaid hold, HoldExpired expires the PENDING order; SOLD hold untouched", async () =>
        {
            var deadline = expiringHold!.ExpiresAt;
            Console.WriteLine($"Waiting for hold {expiringHold.HoldId} to expire at {deadline:O} via EventBridge Scheduler...");
            Dictionary<string, AttributeValue> row = [];
            while (DateTimeOffset.UtcNow < deadline.AddMinutes(4))
            {
                // Raw reads only: no Get/Release that would expire the hold on demand.
                row = await Row(holdsTable, K("holdId", expiringHold.HoldId));
                if (row["status"].S == "EXPIRED") break;
                await Task.Delay(10000);
            }
            Assert(row["status"].S == "EXPIRED", "Scheduler did not expire the hold within 4 minutes after the deadline.");
            var lateBy = DateTimeOffset.FromUnixTimeSeconds(long.Parse(row["finishedAt"].N)) - deadline;
            Assert(lateBy >= TimeSpan.Zero, "Hold expired before its deadline.");
            var seatRow = await Row(seatsTable, SeatKey("S05"));
            Assert(seatRow["status"].S == "AVAILABLE", "Expired seat not available.");
            OrderItem order = null!;
            for (var i = 0; i < 30; i++)
            {
                order = await orders.Get(expiringOrder!.OrderId, expiringHold.UserId);
                if (order.Status == "EXPIRED") break;
                await Task.Delay(3000);
            }
            Assert(order.Status == "EXPIRED", "HoldExpired did not expire the PENDING order.");
            var pay = await Expect("ORDER_EXPIRED", () => orders.Pay(order.OrderId, expiringHold.UserId, "e2e-" + runId + "-late", "sim_ok"));
            Assert(await AuditContains("HoldExpired", expiringHold.HoldId, deadline.AddMinutes(-2)), "HoldExpired not observed on the bus.");
            var sold = await Row(holdsTable, K("holdId", paidHold.HoldId));
            Assert(sold["status"].S == "SOLD", "Scheduler touched a sold hold.");
            return new { expiringHold.HoldId, releasedAfterDeadlineSeconds = (int)lateBy.TotalSeconds, orderStatus = order.Status, latePay = pay };
        });
}
finally
{
    var cleanup = keep ? "KEPT" : await Cleanup();
    var report = new
    {
        accountId = account, region = "ap-south-1", runId, eventId, startedAt = started, finishedAt = DateTimeOffset.UtcNow,
        realAws = true, mocks = false, lambdaDeployed = false, apiGatewayDeployed = false, cognitoTested = false,
        note = "API handler code ran in this process because the account blocks Lambda/ECS/EC2; every data store, workflow, schedule and event is real AWS.",
        withExpiry, cleanup, passed = checks.Count - failed, failed, checks, created
    };
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(evidencePath))!);
    await File.WriteAllTextAsync(evidencePath, JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    Console.WriteLine($"{checks.Count - failed}/{checks.Count} passed; cleanup={cleanup}; evidence={evidencePath}");
}
return failed == 0 ? 0 : 1;

async Task<string> Cleanup()
{
    try
    {
        foreach (var key in created.Objects) await s3.DeleteObjectAsync(bucket, key);
        foreach (var id in created.Tickets) await ddb.DeleteItemAsync(ticketsTable, K("ticketId", id));
        foreach (var id in created.Orders.Concat(created.Claims)) await ddb.DeleteItemAsync(ordersTable, K("orderId", id));
        foreach (var id in created.Holds)
        {
            await ddb.DeleteItemAsync(holdsTable, K("holdId", id));
            try { await scheduler.DeleteScheduleAsync(new DeleteScheduleRequest { GroupName = scheduleGroup, Name = "expire-" + id }); }
            catch (Amazon.Scheduler.Model.ResourceNotFoundException) { }
        }
        var seats = await ddb.QueryAsync(new QueryRequest { TableName = seatsTable, ConsistentRead = true, KeyConditionExpression = "eventId = :e",
            ExpressionAttributeValues = new() { [":e"] = new() { S = eventId } } });
        foreach (var item in seats.Items) await ddb.DeleteItemAsync(seatsTable, SeatKey(item["seatId"].S));
        if (created.Event) await ddb.DeleteItemAsync(eventsTable, K("eventId", eventId));
        return "DONE";
    }
    catch (AmazonServiceException ex) { return "FAILED: " + ex.ErrorCode; }
}

sealed class Created
{
    public bool Event { get; set; }
    public List<string> Holds { get; } = []; public List<string> Orders { get; } = []; public List<string> Claims { get; } = [];
    public List<string> Tickets { get; } = []; public List<string> Objects { get; } = [];
}
