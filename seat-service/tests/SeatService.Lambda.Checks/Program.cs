using System.Text.Json;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Runtime;
using SeatService.Lambda;

var failures = 0;
await Check("no authorizer, spoofed local header or wrong app client cannot read data", async () =>
{
    var catalog = new FakeCatalog();
    var function = new Function(catalog, "https://demo.cloudfront.net", "client123");
    var request = Request("/events");
    request.RequestContext.Authorizer = null;
    request.Headers = new Dictionary<string, string> { ["X-User-Id"] = "admin", ["Authorization"] = "Bearer fake" };
    Assert((await function.Handle(request, new TestContext())).StatusCode == 401);
    foreach (var pair in new[] { ("aud", "other"), ("token_use", "access"), ("sub", "") })
    {
        request = Request("/events");
        request.RequestContext.Authorizer.Claims[pair.Item1] = pair.Item2;
        Assert((await function.Handle(request, new TestContext())).StatusCode == 401);
    }
    Assert(catalog.Calls == 0);
});
await Check("event list forwards bounded pagination and exact CORS origin", async () =>
{
    var catalog = new FakeCatalog();
    var function = new Function(catalog, "https://demo.cloudfront.net", "client123");
    var request = Request("/events");
    request.QueryStringParameters = new Dictionary<string, string> { ["limit"] = "7", ["nextToken"] = "evt_01" };
    var response = await function.Handle(request, new TestContext());
    Assert(response.StatusCode == 200 && catalog.LastLimit == 7 && catalog.LastToken == "evt_01");
    Assert(response.Headers["Access-Control-Allow-Origin"] == "https://demo.cloudfront.net");
    using var body = JsonDocument.Parse(response.Body);
    Assert(body.RootElement.GetProperty("events")[0].GetProperty("eventId").GetString() == "evt_01");
    Assert(body.RootElement.GetProperty("nextToken").GetString() == "evt_02");
});
await Check("bad limits and cursors return 400 before reading DynamoDB", async () =>
{
    var catalog = new FakeCatalog();
    var function = new Function(catalog, "https://demo.cloudfront.net", "client123");
    foreach (var limit in new[] { "0", "101", "no", "2147483648" })
    {
        var request = Request("/events");
        request.QueryStringParameters = new Dictionary<string, string> { ["limit"] = limit };
        Assert((await function.Handle(request, new TestContext())).StatusCode == 400);
    }
    var badCursor = Request("/events");
    badCursor.QueryStringParameters = new Dictionary<string, string> { ["nextToken"] = new string('x', 129) };
    Assert((await function.Handle(badCursor, new TestContext())).StatusCode == 400);
    Assert(catalog.Calls == 0);
});
await Check("unknown event and invalid path return contract errors", async () =>
{
    var function = new Function(new FakeCatalog(), "https://demo.cloudfront.net", "client123");
    var request = Request("/events/{eventId}", "evt_missing");
    var response = await function.Handle(request, new TestContext());
    Assert(response.StatusCode == 404 && response.Body.Contains("EVENT_NOT_FOUND"));
    request = Request("/events/{eventId}", "wrong");
    Assert((await function.Handle(request, new TestContext())).StatusCode == 400);
});
await Check("read-only test configuration paginates seats and has no hold adapter", async () =>
{
    var function = new Function(new FakeCatalog(), "https://demo.cloudfront.net", "client123");
    var response = await function.Handle(Request("/events/{eventId}/seats", "evt_01"), new TestContext());
    Assert(response.StatusCode == 200 && response.Body.Contains("250000"));
    var mutation = Request("/events/{eventId}/holds", "evt_01");
    mutation.HttpMethod = "POST";
    Assert((await function.Handle(mutation, new TestContext())).StatusCode == 404);
});
await Check("DynamoDB adapter uses consistent reads and correct exclusive start keys", async () =>
{
    using var client = new CapturingDynamoClient();
    var catalog = new DynamoDbCatalog(client, "events", "seats");
    var events = await catalog.ListEvents(9, "evt_01");
    Assert(events.Items.Count == 1 && events.NextToken == "evt_02");
    Assert(client.Scan!.ConsistentRead == true && client.Scan.Limit == 9);
    Assert(client.Scan.ExclusiveStartKey["eventId"].S == "evt_01");
    Assert(await catalog.GetEvent("evt_01") is not null);
    Assert(client.Get!.ConsistentRead == true && client.Get.Key["eventId"].S == "evt_01");
    var seats = await catalog.ListSeats("evt_01", 5, "A03");
    Assert(seats.Items.Count == 0 && seats.NextToken == "COUNTER#user");
    Assert(client.Query!.ExclusiveStartKey["eventId"].S == "evt_01");
    Assert(client.Query.ExclusiveStartKey["seatId"].S == "A03" && client.Query.ConsistentRead == true);
    Assert(client.Query.FilterExpression == "entityType = :seat");
});
await Check("unexpected database errors return 500 without exposing details", async () =>
{
    var function = new Function(new FakeCatalog { Fail = true }, "https://demo.cloudfront.net", "client123");
    var response = await function.Handle(Request("/events"), new TestContext());
    Assert(response.StatusCode == 500 && !response.Body.Contains("private database details"));
});
await Check("S4-S6 use Cognito sub, return Location and empty 204", async () =>
{
    var holds = new FakeHolds();
    var function = new Function(new FakeCatalog(), "https://demo.cloudfront.net", "client123", holds);
    var request = Request("/events/{eventId}/holds", "evt_01");
    request.HttpMethod = "POST";
    request.RequestContext.Stage = "dev";
    request.Headers = new Dictionary<string, string> { ["X-User-Id"] = "other" };
    request.IsBase64Encoded = true;
    request.Body = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"seatIds\":[\"A01\"]}"));
    var created = await function.Handle(request, new TestContext());
    Assert(created.StatusCode == 201 && holds.LastUser == "buyer1" && created.Headers["Location"] == "/dev/holds/hold_fake");
    request = Request("/holds/{holdId}");
    request.PathParameters = new Dictionary<string, string> { ["holdId"] = "hold_fake" };
    Assert((await function.Handle(request, new TestContext())).StatusCode == 200);
    request.RequestContext.Authorizer.Claims["sub"] = "other";
    Assert((await function.Handle(request, new TestContext())).StatusCode == 404);
    request.RequestContext.Authorizer.Claims["sub"] = "buyer1";
    request.HttpMethod = "DELETE";
    var released = await function.Handle(request, new TestContext());
    Assert(released.StatusCode == 204 && released.Body == "" && holds.LastUser == "buyer1");
});
await Check("invalid JSON, extra fields and missing authorizer cannot create a hold", async () =>
{
    var holds = new FakeHolds();
    var function = new Function(new FakeCatalog(), "https://demo.cloudfront.net", "client123", holds);
    foreach (var body in new[] { "{broken", "null", "[]", "{\"seatIds\":[\"A01\"],\"userId\":\"other\"}" })
    {
        var request = Request("/events/{eventId}/holds", "evt_01");
        request.HttpMethod = "POST"; request.Body = body;
        Assert((await function.Handle(request, new TestContext())).StatusCode == 400);
    }
    var unauthorized = Request("/events/{eventId}/holds", "evt_01");
    unauthorized.HttpMethod = "POST"; unauthorized.Body = "{\"seatIds\":[\"A01\"]}";
    unauthorized.RequestContext.Authorizer = null;
    Assert((await function.Handle(unauthorized, new TestContext())).StatusCode == 401);
    Assert(holds.Creates == 0);
});
await Check("hold rejection maps to the shared error envelope", async () =>
{
    var function = new Function(new FakeCatalog(), "https://demo.cloudfront.net", "client123", new FakeHolds { Reject = true });
    var request = Request("/events/{eventId}/holds", "evt_01");
    request.HttpMethod = "POST"; request.Body = "{\"seatIds\":[\"A01\"]}";
    var response = await function.Handle(request, new TestContext());
    using var body = JsonDocument.Parse(response.Body);
    Assert(response.StatusCode == 409 && body.RootElement.GetProperty("error").GetProperty("code").GetString() == "SEAT_LIMIT_EXCEEDED");
});
Console.WriteLine(failures == 0 ? "All 10 Lambda checks passed." : $"{failures} failure(s).");
return failures == 0 ? 0 : 1;

async Task Check(string name, Func<Task> run)
{
    try { await run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {name}: {ex.Message}"); }
}
static void Assert(bool condition) { if (!condition) throw new Exception("Assertion failed."); }
static APIGatewayProxyRequest Request(string resource, string? eventId = null) => new()
{
    HttpMethod = "GET", Resource = resource,
    PathParameters = eventId is null ? null : new Dictionary<string, string> { ["eventId"] = eventId },
    RequestContext = new APIGatewayProxyRequest.ProxyRequestContext
    {
        Authorizer = new APIGatewayCustomAuthorizerContext
        {
            Claims = new Dictionary<string, string> { ["sub"] = "buyer1", ["token_use"] = "id", ["aud"] = "client123" }
        }
    }
};

sealed class FakeCatalog : ISeatCatalog
{
    public int Calls { get; private set; }
    public int LastLimit { get; private set; }
    public string? LastToken { get; private set; }
    public bool Fail { get; init; }
    public Task<Page<EventItem>> ListEvents(int limit, string? nextToken)
    {
        Calls++; LastLimit = limit; LastToken = nextToken;
        if (Fail) throw new InvalidOperationException("private database details");
        return Task.FromResult(new Page<EventItem>([new("evt_01", "Demo", DateTimeOffset.UnixEpoch, "HCM")], "evt_02"));
    }
    public Task<EventItem?> GetEvent(string eventId)
    {
        Calls++;
        return Task.FromResult<EventItem?>(eventId == "evt_01" ? new("evt_01", "Demo", DateTimeOffset.UnixEpoch, "HCM") : null);
    }
    public Task<Page<SeatItem>> ListSeats(string eventId, int limit, string? nextToken)
    {
        Calls++;
        return Task.FromResult(new Page<SeatItem>([new("A01", 250000, "AVAILABLE", 0)], null));
    }
}

sealed class FakeHolds : IHoldService
{
    public int Creates { get; private set; }
    public string? LastUser { get; private set; }
    public bool Reject { get; init; }
    public Task<HoldItem> Create(string eventId, string userId, string[]? seatIds)
    {
        Creates++; LastUser = userId;
        if (Reject) throw new SeatRequestException(409, "SEAT_LIMIT_EXCEEDED", "Maximum four seats.");
        return Task.FromResult(new HoldItem("hold_fake", eventId, userId, seatIds!, 250000, DateTimeOffset.UnixEpoch.AddMinutes(10), "HELD"));
    }
    public Task<HoldItem> Get(string holdId, string userId)
    {
        LastUser = userId;
        if (userId != "buyer1") throw new SeatRequestException(404, "HOLD_NOT_FOUND", "Hold not found.");
        return Task.FromResult(new HoldItem(holdId, "evt_01", userId, ["A01"], 250000, DateTimeOffset.UnixEpoch.AddMinutes(10), "HELD"));
    }
    public Task Release(string holdId, string userId) { LastUser = userId; return Task.CompletedTask; }
}

sealed class CapturingDynamoClient() : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"), RegionEndpoint.APSouth1)
{
    public ScanRequest? Scan { get; private set; }
    public GetItemRequest? Get { get; private set; }
    public QueryRequest? Query { get; private set; }
    public override Task<ScanResponse> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        Scan = request;
        return Task.FromResult(new ScanResponse
        {
            Items = [EventRow()], LastEvaluatedKey = new() { ["eventId"] = new() { S = "evt_02" } }
        });
    }
    public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken cancellationToken = default)
    {
        Get = request;
        return Task.FromResult(new GetItemResponse { Item = EventRow() });
    }
    public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        Query = request;
        return Task.FromResult(new QueryResponse
        {
            Items = [], LastEvaluatedKey = new()
            {
                ["eventId"] = new() { S = "evt_01" }, ["seatId"] = new() { S = "COUNTER#user" }
            }
        });
    }
    private static Dictionary<string, AttributeValue> EventRow() => new()
    {
        ["eventId"] = new() { S = "evt_01" }, ["name"] = new() { S = "Demo" },
        ["startsAt"] = new() { S = "2027-01-19T12:00:00Z" }, ["venue"] = new() { S = "HCM" }
    };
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
    public TimeSpan RemainingTime => TimeSpan.FromSeconds(10);
}
sealed class TestLogger : ILambdaLogger
{
    public void Log(string message) { }
    public void LogLine(string message) { }
}
