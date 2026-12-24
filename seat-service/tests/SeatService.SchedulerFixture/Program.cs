using System.Text.Json;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime.CredentialManagement;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using SeatService.Lambda;

if (!args.Contains("--allow-test-writes")) throw new ArgumentException("Explicit --allow-test-writes required.");
var options = new Dictionary<string, string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--allow-test-writes") continue;
    var key = args[i];
    if (++i >= args.Length) throw new ArgumentException("Missing argument value.");
    options.Add(key, args[i]);
}
string Required(string name) => options.GetValueOrDefault(name) ?? throw new ArgumentException("Missing " + name);
var mode = Required("--mode");
var statePath = Required("--state");
var profile = Required("--profile");
var account = Required("--account");
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
var profiles = new CredentialProfileStoreChain();
if (!profiles.TryGetAWSCredentials(profile, out var credentials)) throw new InvalidOperationException("Run aws login first.");
using var sts = new AmazonSecurityTokenServiceClient(credentials, RegionEndpoint.APSouth1);
if ((await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest())).Account != account) throw new InvalidOperationException("Wrong AWS account.");
using var db = new AmazonDynamoDBClient(credentials, RegionEndpoint.APSouth1);
var runId = Guid.NewGuid().ToString("N");
var state = mode == "create"
    ? new FixtureState(runId, "evt_sched_" + runId, account, Required("--events"), Required("--seats"), Required("--holds"), [])
    : JsonSerializer.Deserialize<FixtureState>(await File.ReadAllTextAsync(statePath), json) ?? throw new InvalidOperationException("Invalid fixture state.");
if (state.Account != account || state.EventId != "evt_sched_" + state.RunId) throw new InvalidOperationException("Fixture scope mismatch.");
foreach (var table in new[] { state.EventsTable, state.SeatsTable, state.HoldsTable })
{
    var description = (await db.DescribeTableAsync(table)).Table;
    if (!description.TableArn.StartsWith($"arn:aws:dynamodb:ap-south-1:{account}:table/", StringComparison.Ordinal))
        throw new InvalidOperationException("Wrong table region/account.");
}
async Task Save() => await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(state, json));
async Task<Dictionary<string, AttributeValue>> Read(string table, Dictionary<string, AttributeValue> key) =>
    (await db.GetItemAsync(new GetItemRequest { TableName = table, Key = key, ConsistentRead = true })).Item ?? new();
DynamoDbHolds Service(TimeProvider? clock = null) => new(db, state.EventsTable, state.SeatsTable, state.HoldsTable, clock ?? TimeProvider.System);
async Task Add(string name, string[] seats, TimeProvider? clock = null)
{
    var hold = await Service(clock).Create(state.EventId, "sched-" + state.RunId + "-" + name, seats);
    state.Holds.Add(new(name, hold));
    await Save();
}
if (mode == "create")
{
    await Save();
    await db.PutItemAsync(new PutItemRequest
    {
        TableName = state.EventsTable, ConditionExpression = "attribute_not_exists(eventId)",
        Item = new() { ["eventId"] = S(state.EventId), ["testRunId"] = S(state.RunId), ["name"] = S("Temporary Scheduler test"),
            ["startsAt"] = S("2027-01-19T12:00:00Z"), ["venue"] = S("TEST") }
    });
    await Task.WhenAll(Enumerable.Range(1, 20).Select(i => db.PutItemAsync(new PutItemRequest
    {
        TableName = state.SeatsTable, ConditionExpression = "attribute_not_exists(eventId)",
        Item = new() { ["eventId"] = S(state.EventId), ["seatId"] = S($"A{i:00}"), ["entityType"] = S("SEAT"),
            ["status"] = S("AVAILABLE"), ["price"] = new() { N = "250000" }, ["revision"] = new() { N = "0" } }
    })));
    await Add("normal", ["A01", "A02"]);
    // Only synthetic fixtures use this clock. Production Create still holds for 600 seconds.
    await Add("fast", ["A03"], new OffsetClock(TimeSpan.FromSeconds(-480)));
    await Add("bound", ["A04"], new OffsetClock(TimeSpan.FromSeconds(-480)));
    await Add("released", ["A05"], new OffsetClock(TimeSpan.FromSeconds(-480)));
    Console.WriteLine(JsonSerializer.Serialize(state, json));
    return 0;
}
var marker = await Read(state.EventsTable, new() { ["eventId"] = S(state.EventId) });
if (marker.Count == 0 && mode == "cleanup") { Console.WriteLine("{\"alreadyRemoved\":true}"); return 0; }
if (marker.Count == 0 || !marker.TryGetValue("testRunId", out var markerId) || markerId.S != state.RunId)
    throw new InvalidOperationException("Fixture ownership marker mismatch.");
if (mode == "release")
{
    var hold = state.Holds.Single(h => h.Name == "released").Hold;
    var row = await Read(state.HoldsTable, new() { ["holdId"] = S(hold.HoldId) });
    if (row["eventId"].S != state.EventId) throw new InvalidOperationException("Hold scope mismatch.");
    await Service().Release(hold.HoldId, hold.UserId);
    Console.WriteLine("{\"released\":true}");
    return 0;
}
if (mode == "rehold")
{
    var old = state.Holds.Single(h => h.Name == "fast").Hold;
    var row = await Read(state.HoldsTable, new() { ["holdId"] = S(old.HoldId) });
    if (row["status"].S != "EXPIRED" || row["eventId"].S != state.EventId) throw new InvalidOperationException("Fast hold has not automatically expired.");
    await Add("reheld", ["A03"]);
    Console.WriteLine(JsonSerializer.Serialize(state, json));
    return 0;
}
if (mode != "cleanup") throw new ArgumentException("Unknown fixture mode.");
var holds = new List<Dictionary<string, AttributeValue>>();
Dictionary<string, AttributeValue>? cursor = null;
do
{
    var page = await db.ScanAsync(new ScanRequest { TableName = state.HoldsTable, ConsistentRead = true, ExclusiveStartKey = cursor,
        FilterExpression = "eventId = :event", ExpressionAttributeValues = new() { [":event"] = S(state.EventId) } });
    holds.AddRange(page.Items ?? []); cursor = page.LastEvaluatedKey;
} while (cursor is { Count: > 0 });
foreach (var row in holds)
    await db.DeleteItemAsync(new DeleteItemRequest { TableName = state.HoldsTable, Key = new() { ["holdId"] = row["holdId"] },
        ConditionExpression = "eventId = :event", ExpressionAttributeValues = new() { [":event"] = S(state.EventId) } });
var seats = new List<Dictionary<string, AttributeValue>>();
cursor = null;
do
{
    var page = await db.QueryAsync(new QueryRequest { TableName = state.SeatsTable, ConsistentRead = true, ExclusiveStartKey = cursor,
        KeyConditionExpression = "eventId = :event", ExpressionAttributeValues = new() { [":event"] = S(state.EventId) } });
    seats.AddRange(page.Items ?? []); cursor = page.LastEvaluatedKey;
} while (cursor is { Count: > 0 });
foreach (var row in seats)
    await db.DeleteItemAsync(new DeleteItemRequest { TableName = state.SeatsTable,
        Key = new() { ["eventId"] = S(state.EventId), ["seatId"] = row["seatId"] } });
await db.DeleteItemAsync(new DeleteItemRequest { TableName = state.EventsTable, Key = new() { ["eventId"] = S(state.EventId) },
    ConditionExpression = "testRunId = :run", ExpressionAttributeValues = new() { [":run"] = S(state.RunId) } });
Console.WriteLine(JsonSerializer.Serialize(new { removedHolds = holds.Count, removedSeatsAndCounters = seats.Count, removedEvent = state.EventId }));
return 0;

static AttributeValue S(string value) => new() { S = value };
sealed record FixtureHold(string Name, HoldItem Hold);
sealed record FixtureState(string RunId, string EventId, string Account, string EventsTable, string SeatsTable, string HoldsTable, List<FixtureHold> Holds);
sealed class OffsetClock(TimeSpan offset) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.Add(offset);
}
