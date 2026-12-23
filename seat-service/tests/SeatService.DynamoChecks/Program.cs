using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime.CredentialManagement;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using SeatService.Lambda;

var options = Options.Parse(args);
var profiles = new CredentialProfileStoreChain();
if (!profiles.TryGetAWSCredentials(options.Profile, out var credentials))
    throw new InvalidOperationException("Run aws login for the specified profile first.");
using var sts = new AmazonSecurityTokenServiceClient(credentials, RegionEndpoint.APSouth1);
var identity = await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest());
if (identity.Account != options.Account) throw new InvalidOperationException("Wrong AWS account; no data written.");
using var client = new AmazonDynamoDBClient(credentials, new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.APSouth1 });
foreach (var table in new[] { options.Events, options.Seats, options.Holds })
{
    var description = await client.DescribeTableAsync(table);
    if (!description.Table.TableArn.StartsWith($"arn:aws:dynamodb:ap-south-1:{options.Account}:table/", StringComparison.Ordinal))
        throw new InvalidOperationException("Wrong table account/region; no data written.");
}
if (options.WorkerEvent is not null)
{
    var service = new DynamoDbHolds(client, options.Events, options.Seats, options.Holds, TimeProvider.System);
    var delay = options.StartAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay));
    var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(async i =>
    {
        try { await service.Create(options.WorkerEvent, $"it-{options.Worker}-{i}", ["A01"]); return "WON"; }
        catch (SeatRequestException ex) when (ex.StatusCode is 409 or 503) { return ex.Code; }
        catch (Exception ex) { return "UNEXPECTED:" + ex.GetType().Name; }
    }));
    Console.WriteLine(JsonSerializer.Serialize(new RaceResult(results.Count(r => r == "WON"),
        results.Count(r => r == "SEAT_NOT_AVAILABLE"), results.Count(r => r == "SERVICE_BUSY"),
        results.Where(r => r != "WON" && r != "SEAT_NOT_AVAILABLE" && r != "SERVICE_BUSY").ToArray())));
    return 0;
}

var checks = new List<CheckResult>();
var fixture = new Fixture(client, options);
var cleanupSucceeded = false;
try
{
    await Check("TC01: 100 requests from 4 OS processes, one winner", async () =>
    {
        var eventId = await fixture.NewEvent();
        var startAt = DateTimeOffset.UtcNow.AddSeconds(8).ToUnixTimeMilliseconds();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => RaceProcess(options, eventId, worker, startAt)));
        Assert(results.Sum(r => r.Winners) == 1, "Expected one successful hold.");
        Assert(results.All(r => r.Unexpected.Length == 0), "Unexpected worker failure.");
        var rows = await fixture.HoldsFor(eventId);
        Assert(rows.Count == 1 && rows[0]["status"].S == "HELD", "Exactly one hold should exist.");
        var counters = (await fixture.SeatRows(eventId)).Where(row => row["entityType"].S == "USER_EVENT_COUNTER").ToArray();
        Assert(counters.Length == 1 && counters[0]["reservedCount"].N == "1", "Losers must not leave counters behind.");
        return new { requests = 100, processes = 4, winners = results.Sum(r => r.Winners), conflicts = results.Sum(r => r.Conflicts), busy = results.Sum(r => r.Busy) };
    });
    await Check("TC02: occupied and overlapping bundles remain all-or-nothing", async () =>
    {
        var eventId = await fixture.NewEvent();
        var service = fixture.Service();
        await service.Create(eventId, "bundle-owner", ["A02"]);
        await Expect("SEAT_NOT_AVAILABLE", () => service.Create(eventId, "bundle-other", ["A01", "A02"]));
        Assert((await fixture.Seat(eventId, "A01"))["status"].S == "AVAILABLE", "Partial preflight booking.");
        var concurrent = await fixture.NewEvent();
        var outcomes = await Task.WhenAll(new[] { ("bundle-a", new[] { "A01", "A02" }), ("bundle-b", new[] { "A02", "A03" }) }.Select(async request =>
        {
            try { await service.Create(concurrent, request.Item1, request.Item2); return true; }
            catch (SeatRequestException ex) when (ex.StatusCode is 409 or 503) { return false; }
        }));
        Assert(outcomes.Count(won => won) == 1, "Overlapping bundles require one winner.");
        var inventory = (await fixture.SeatRows(concurrent)).Where(row => row["entityType"].S == "SEAT").ToArray();
        Assert(inventory.Count(row => row["status"].S == "HELD") == 2, "Partial transaction detected.");
        Assert((await fixture.HoldsFor(concurrent)).Count == 1, "Loser created a hold.");
        return new { bundleWinners = 1, heldSeats = 2 };
    });
    await Check("TC03-TC04: input validation and concurrent user quota", async () =>
    {
        var eventId = await fixture.NewEvent();
        var service = fixture.Service();
        await Expect("INVALID_SEATS", () => service.Create(eventId, "quota", ["A01", "A01"]));
        await Expect("INVALID_SEATS", () => service.Create(eventId, "quota", ["A01", "A02", "A03", "A04", "A05"]));
        await Expect("INVALID_SEATS", () => service.Create(eventId, "quota", ["COUNTER#quota"]));
        await Expect("SEAT_NOT_FOUND", () => service.Create(eventId, "quota", ["missing"]));
        var outcomes = await Task.WhenAll(Enumerable.Range(1, 20).Select(async i =>
        {
            try { await service.Create(eventId, "quota", [$"A{i:00}"]); return true; }
            catch (SeatRequestException ex) when (ex.StatusCode is 409 or 503) { return false; }
        }));
        var inventory = await fixture.SeatRows(eventId);
        var count = inventory.Single(row => row["seatId"].S == "COUNTER#quota");
        Assert(outcomes.Count(won => won) == 4 && count["reservedCount"].N == "4", "Quota must be exactly four.");
        Assert(inventory.Count(row => row.TryGetValue("status", out var status) && status.S == "HELD") == 4, "Inventory exceeds quota.");
        return new { concurrentRequests = 20, heldSeats = 4, counter = 4 };
    });
    await Check("S5-S6: ownership, concurrent release retries and restored quota", async () =>
    {
        var eventId = await fixture.NewEvent();
        var service = fixture.Service();
        var hold = await service.Create(eventId, "owner", ["A01", "A02", "A03", "A04"]);
        Assert(hold.TotalPrice == 1000000, "Price must come from server inventory.");
        await Expect("HOLD_NOT_FOUND", () => service.Get(hold.HoldId, "other"));
        await Expect("HOLD_NOT_FOUND", () => service.Release(hold.HoldId, "other"));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.Release(hold.HoldId, "owner")));
        var rows = await fixture.SeatRows(eventId);
        Assert(rows.Single(row => row["seatId"].S == "COUNTER#owner")["reservedCount"].N == "0", "Counter was decremented more than once.");
        Assert(rows.Where(row => row["entityType"].S == "SEAT").All(row => row["status"].S == "AVAILABLE"), "Release left held seats.");
        Assert((await fixture.Seat(eventId, "A01"))["revision"].N == "2", "Duplicate release changed revision.");
        await service.Create(eventId, "owner", ["A01", "A02", "A03", "A04"]);
        return new { retries = 5, revisionAfterRelease = 2, restoredQuota = true };
    });
    await Check("Expiry primitive: deadline, stale release and expired-quota recovery", async () =>
    {
        var eventId = await fixture.NewEvent();
        var clock = new ManualClock();
        var service = fixture.Service(clock);
        var hold = await service.Create(eventId, "expiry", ["A01", "A02", "A03", "A04"]);
        clock.Set(hold.ExpiresAt.AddSeconds(-1));
        Assert(!await service.ExpireIfDue(hold.HoldId, eventId, "expiry"), "Expired early.");
        clock.Set(hold.ExpiresAt);
        Assert((await service.Get(hold.HoldId, "expiry")).Status == "EXPIRED", "Did not expire at deadline.");
        var newHold = await service.Create(eventId, "expiry", ["A01"]);
        await service.Release(hold.HoldId, "expiry");
        Assert((await fixture.Seat(eventId, "A01"))["holdId"].S == newHold.HoldId, "Stale release affected new hold.");
        var quotaEvent = await fixture.NewEvent();
        var old = await service.Create(quotaEvent, "recover", ["A01", "A02", "A03", "A04"]);
        clock.Set(old.ExpiresAt);
        await service.Create(quotaEvent, "recover", ["A05", "A06", "A07", "A08"]);
        Assert((await service.Get(old.HoldId, "recover")).Status == "EXPIRED", "Expired quota not recovered.");
        return new { injectedClock = true, schedulerTested = false, staleReleaseSafe = true };
    });
    await Check("Bound order holds cannot be released or expired through buyer operations", async () =>
    {
        var eventId = await fixture.NewEvent();
        var clock = new ManualClock();
        var service = fixture.Service(clock);
        var hold = await service.Create(eventId, "bound", ["A01"]);
        await client.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = options.Holds, Key = new() { ["holdId"] = Fixture.S(hold.HoldId) },
            UpdateExpression = "SET boundOrderId = :order", ExpressionAttributeValues = new() { [":order"] = Fixture.S("ord_test") }
        });
        await Expect("HOLD_BOUND_TO_ORDER", () => service.Release(hold.HoldId, "bound"));
        clock.Set(hold.ExpiresAt.AddSeconds(1));
        Assert(!await service.ExpireIfDue(hold.HoldId, eventId, "bound"), "Expired an order-bound hold.");
        Assert((await fixture.Seat(eventId, "A01"))["status"].S == "HELD", "Bound hold was released.");
        return new { orderIntegrationImplemented = false, guardVerified = true };
    });
}
finally
{
    try { await fixture.Cleanup(); cleanupSucceeded = true; }
    catch (Exception ex) { Console.Error.WriteLine("Cleanup failed: " + ex.GetType().Name + "; runId=" + fixture.RunId); }
}
var report = new { accountId = options.Account, region = "ap-south-1", testRunId = fixture.RunId,
    database = "AWS DynamoDB", apiDeployed = false, cleanupSucceeded,
    passed = checks.Count(c => c.Passed), failed = checks.Count(c => !c.Passed), checks };
if (options.Evidence is not null) await File.WriteAllTextAsync(options.Evidence, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + "\n");
Console.WriteLine($"DynamoDB checks: {report.passed} passed, {report.failed} failed; cleanup={cleanupSucceeded}.");
return report.failed == 0 && cleanupSucceeded ? 0 : 1;

async Task Check(string name, Func<Task<object>> run)
{
    var timer = Stopwatch.StartNew();
    try { var detail = await run(); checks.Add(new(name, true, timer.ElapsedMilliseconds, detail)); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { checks.Add(new(name, false, timer.ElapsedMilliseconds, new { errorType = ex.GetType().Name, message = ex.Message })); Console.Error.WriteLine("FAIL " + name + ": " + ex.Message); }
}
static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
static async Task Expect(string code, Func<Task> run)
{
    try { await run(); }
    catch (SeatRequestException ex) when (ex.Code == code) { return; }
    throw new Exception("Expected " + code);
}
static async Task<RaceResult> RaceProcess(Options options, string eventId, int worker, long startAt)
{
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var argument in new[] { typeof(Options).Assembly.Location, "--allow-test-writes", "--profile", options.Profile,
        "--account", options.Account, "--events", options.Events, "--seats", options.Seats, "--holds", options.Holds,
        "--worker-event", eventId, "--worker", worker.ToString(CultureInfo.InvariantCulture), "--start-at", startAt.ToString(CultureInfo.InvariantCulture) })
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new Exception("Could not start race worker.");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    try { await process.WaitForExitAsync(timeout.Token); }
    catch { if (!process.HasExited) process.Kill(true); throw; }
    if (process.ExitCode != 0) throw new Exception("Race worker failed: " + (await stderr)[..Math.Min((await stderr).Length, 500)]);
    return JsonSerializer.Deserialize<RaceResult>(await stdout) ?? throw new Exception("Invalid worker output.");
}

sealed record CheckResult(string Name, bool Passed, long DurationMs, object Detail);
sealed record RaceResult(int Winners, int Conflicts, int Busy, string[] Unexpected);
sealed record Options(string Profile, string Account, string Events, string Seats, string Holds, string? Evidence,
    string? WorkerEvent, int Worker, long StartAtMs)
{
    public static Options Parse(string[] args)
    {
        if (!args.Contains("--allow-test-writes")) throw new ArgumentException("Explicit --allow-test-writes is required.");
        var values = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--allow-test-writes") continue;
            if (i + 1 >= args.Length) throw new ArgumentException("Missing argument value.");
            values.Add(args[i], args[++i]);
        }
        string Required(string key) => values.GetValueOrDefault(key) ?? throw new ArgumentException("Missing " + key);
        return new(Required("--profile"), Required("--account"), Required("--events"), Required("--seats"), Required("--holds"),
            values.GetValueOrDefault("--evidence"), values.GetValueOrDefault("--worker-event"),
            int.Parse(values.GetValueOrDefault("--worker", "0"), CultureInfo.InvariantCulture),
            long.Parse(values.GetValueOrDefault("--start-at", "0"), CultureInfo.InvariantCulture));
    }
}

sealed class ManualClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Set(DateTimeOffset value) => now = value;
}

sealed class Fixture(IAmazonDynamoDB client, Options options)
{
    public string RunId { get; } = Guid.NewGuid().ToString("N");
    private readonly List<string> events = [];
    public DynamoDbHolds Service(TimeProvider? clock = null) => new(client, options.Events, options.Seats, options.Holds, clock ?? TimeProvider.System);
    public async Task<string> NewEvent()
    {
        var eventId = $"evt_it_{RunId}_{events.Count}";
        await client.PutItemAsync(new PutItemRequest
        {
            TableName = options.Events, ConditionExpression = "attribute_not_exists(eventId)",
            Item = new() { ["eventId"] = S(eventId), ["name"] = S("Temporary transaction test"),
                ["startsAt"] = S("2027-01-19T12:00:00Z"), ["venue"] = S("TEST"), ["testRunId"] = S(RunId) }
        });
        events.Add(eventId);
        await Task.WhenAll(Enumerable.Range(1, 20).Select(i => client.PutItemAsync(new PutItemRequest
        {
            TableName = options.Seats, ConditionExpression = "attribute_not_exists(eventId)",
            Item = new() { ["eventId"] = S(eventId), ["seatId"] = S($"A{i:00}"), ["entityType"] = S("SEAT"),
                ["price"] = N(250000), ["revision"] = N(0), ["status"] = S("AVAILABLE") }
        })));
        return eventId;
    }
    public async Task<Dictionary<string, AttributeValue>> Seat(string eventId, string seatId) =>
        (await client.GetItemAsync(new GetItemRequest { TableName = options.Seats, ConsistentRead = true,
            Key = new() { ["eventId"] = S(eventId), ["seatId"] = S(seatId) } })).Item;
    public async Task<List<Dictionary<string, AttributeValue>>> SeatRows(string eventId)
    {
        var rows = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? cursor = null;
        do
        {
            var page = await client.QueryAsync(new QueryRequest { TableName = options.Seats, ConsistentRead = true,
                KeyConditionExpression = "eventId = :event", ExpressionAttributeValues = new() { [":event"] = S(eventId) }, ExclusiveStartKey = cursor });
            rows.AddRange(page.Items ?? []); cursor = page.LastEvaluatedKey;
        } while (cursor is { Count: > 0 });
        return rows;
    }
    public async Task<List<Dictionary<string, AttributeValue>>> HoldsFor(string eventId)
    {
        var rows = new List<Dictionary<string, AttributeValue>>();
        Dictionary<string, AttributeValue>? cursor = null;
        do
        {
            var page = await client.ScanAsync(new ScanRequest { TableName = options.Holds, ConsistentRead = true,
                FilterExpression = "eventId = :event", ExpressionAttributeValues = new() { [":event"] = S(eventId) }, ExclusiveStartKey = cursor });
            rows.AddRange(page.Items ?? []); cursor = page.LastEvaluatedKey;
        } while (cursor is { Count: > 0 });
        return rows;
    }
    public async Task Cleanup()
    {
        foreach (var eventId in events)
        {
            if (!eventId.StartsWith("evt_it_" + RunId + "_", StringComparison.Ordinal)) throw new Exception("Cleanup scope mismatch.");
            foreach (var hold in await HoldsFor(eventId))
                await client.DeleteItemAsync(new DeleteItemRequest { TableName = options.Holds,
                    Key = new() { ["holdId"] = hold["holdId"] }, ConditionExpression = "eventId = :event", ExpressionAttributeValues = new() { [":event"] = S(eventId) } });
            foreach (var seat in await SeatRows(eventId))
                await client.DeleteItemAsync(new DeleteItemRequest { TableName = options.Seats,
                    Key = new() { ["eventId"] = S(eventId), ["seatId"] = seat["seatId"] } });
            await client.DeleteItemAsync(new DeleteItemRequest { TableName = options.Events,
                Key = new() { ["eventId"] = S(eventId) }, ConditionExpression = "testRunId = :run", ExpressionAttributeValues = new() { [":run"] = S(RunId) } });
        }
    }
    public static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
}
