using System.Net;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using OrderService.Lambda;

var passed = 0;
var now = DateTimeOffset.Parse("2026-12-24T01:00:00Z");
var hold = new HoldSnapshot("hold_live", "evt_live", "buyer", ["A02", "A01"], 500000, now.AddMinutes(5), "HELD");
var store = new MemoryStore(); var seat = new SeatStub(hold); var service = new Orders(store, seat, new FixedClock(now));
var result = await service.Create("hold_live", "buyer", "Bearer token");
Assert(result.Created && result.Order.TotalPrice == 500000 && result.Order.Currency == "VND" && result.Order.Status == "PENDING" && result.Order.SeatIds.SequenceEqual(["A01", "A02"]), "Order must use canonical Seat data.");
Pass("create uses Seat owner, seats, deadline and server price");
var repeated = await service.Create("hold_live", "buyer", "Bearer token");
Assert(!repeated.Created && repeated.Order.OrderId == result.Order.OrderId && seat.Calls == 1, "Retry must reuse the claim.");
await Reject(() => service.Create("hold_live", "other", "Bearer token"), 404);
await Reject(() => service.Get(result.Order.OrderId, "other"), 404);
Pass("same hold retries reuse one order and ownership cannot be bypassed");
foreach (var bad in new[] { hold with { UserId = "other" }, hold with { Status = "RELEASED" }, hold with { ExpiresAt = now }, hold with { SeatIds = ["A01", "A01"] } })
{
    var isolated = new MemoryStore();
    await Reject(() => new Orders(isolated, new SeatStub(bad), new FixedClock(now)).Create("hold_live", "buyer", "Bearer token"), bad.UserId != "buyer" ? 404 : bad.SeatIds.Distinct().Count() == 1 && bad.SeatIds.Length == 2 ? 502 : 409);
    Assert(isolated.Writes == 0, "Rejected hold must not write.");
}
Pass("foreign, released, expired and malformed holds never write an order");
var function = new Function(service, "https://site.cloudfront.net", "client");
var unauthorized = Request("POST", "/orders", "{\"holdId\":\"hold_live\"}"); unauthorized.RequestContext.Authorizer = null;
Assert((await function.Handle(unauthorized, new Context())).StatusCode == 401, "Missing authorizer accepted.");
var wrongClient = Request("GET", "/orders"); wrongClient.RequestContext.Authorizer.Claims["aud"] = "other";
Assert((await function.Handle(wrongClient, new Context())).StatusCode == 401, "Wrong client accepted.");
foreach (var body in new[] { "{\"holdId\":\"hold_live\",\"totalPrice\":1}", "null", "{}", "not-json" })
    Assert((await function.Handle(Request("POST", "/orders", body), new Context())).StatusCode == 400, "Untrusted payload accepted.");
Pass("handler rejects missing/wrong authorizer and client-supplied pricing");
var response = await function.Handle(Request("POST", "/orders", "{\"holdId\":\"hold_live\"}"), new Context());
Assert(response.StatusCode == 200 && response.Headers["Location"].EndsWith(result.Order.OrderId) && response.Headers["Access-Control-Allow-Origin"] == "https://site.cloudfront.net", "Invalid replay response.");
Assert((await function.Handle(Request("POST", "/orders/{orderId}/pay"), new Context())).StatusCode == 404, "Unimplemented payment must not claim success.");
Pass("handler returns stable replay, Location, exact CORS and no payment success fallback");
var transport = new Transport(); var httpSeat = new SeatClient(new HttpClient(transport), "https://seat.execute-api.ap-south-1.amazonaws.com/dev");
transport.Body = JsonSerializer.Serialize(hold, new JsonSerializerOptions(JsonSerializerDefaults.Web));
var fetched = await httpSeat.GetHold("hold_live", "Bearer private-token");
Assert(fetched.TotalPrice == 500000 && transport.Uri!.AbsolutePath == "/dev/holds/hold_live" && transport.Authorization == "Bearer private-token", "Wrong Seat delegation.");
foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.InternalServerError, HttpStatusCode.Forbidden })
{ transport.Status = status; await Reject(() => httpSeat.GetHold("hold_live", "Bearer private-token"), 503); }
transport.Status = HttpStatusCode.OK; transport.Body = new string('x', 17000);
await Reject(() => httpSeat.GetHold("hold_live", "Bearer private-token"), 502);
transport.Body = "{}"; // structurally invalid data is rejected by the service, before persistence.
await Reject(() => new Orders(new MemoryStore(), httpSeat, new FixedClock(now)).Create("hold_live", "buyer", "Bearer private-token"), 404);
Pass("real HTTP adapter delegates only to the fixed URL and fails closed on redirects/errors/oversized data");
var db = new CaptureDatabase(); var dbStore = new DynamoDbOrders(db, "orders");
await dbStore.Create(result.Order);
Assert(db.LastWrite!.TransactItems.Count == 2 && db.LastWrite.TransactItems.All(t => t.Put.ConditionExpression == "attribute_not_exists(orderId)") && db.LastWrite.TransactItems[1].Put.Item["orderId"].S == "HOLD#hold_live", "Missing atomic uniqueness guard.");
db.Winner = result.Order;
db.Conflict = true;
var race = await dbStore.Create(result.Order with { OrderId = "ord_competitor" });
Assert(!race.Created && race.Order.OrderId == result.Order.OrderId, "Race did not resolve to existing order.");
Pass("DynamoDB adapter atomically writes order plus hold claim and resolves a concurrent winner");
var cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string,string> { ["userId"]="other", ["orderId"]="ord_x", ["createdOrderKey"]="key" })));
await Reject(() => dbStore.List("buyer", 10, cursor), 400);
Assert(db.Queries == 0, "Foreign cursor reached DynamoDB.");
await dbStore.List("buyer", 10, null);
Assert(db.LastQuery!.IndexName == "ByOwner" && db.LastQuery.ExpressionAttributeValues[":user"].S == "buyer" && db.LastQuery.ScanIndexForward == false, "Order listing is not owner scoped.");
Pass("pagination rejects foreign cursors and queries the authenticated owner's index");
Console.WriteLine($"All {passed} Order checks passed.");

void Pass(string name) { passed++; Console.WriteLine("PASS " + name); }
static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
static async Task Reject(Func<Task> action, int status)
{
    try { await action(); } catch (OrderException ex) when (ex.StatusCode == status) { return; }
    throw new Exception("Expected rejection " + status);
}
static APIGatewayProxyRequest Request(string method, string resource, string? body = null) => new()
{
    HttpMethod = method, Resource = resource, Body = body, Headers = new Dictionary<string,string> { ["Authorization"]="Bearer token" },
    RequestContext = new() { Stage="dev", Authorizer = new() { Claims = new Dictionary<string,string> { ["sub"]="buyer", ["aud"]="client", ["token_use"]="id" } } }
};
sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
sealed class SeatStub(HoldSnapshot snapshot) : ISeatClient
{
    public int Calls { get; private set; }
    public Task<HoldSnapshot> GetHold(string holdId, string authorization, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(snapshot); }
}
sealed class MemoryStore : IOrderStore
{
    private OrderItem? item;
    public int Writes { get; private set; }
    public Task<OrderItem?> FindByHold(string id) => Task.FromResult(item?.HoldId == id ? item : null);
    public Task<OrderItem?> Get(string id) => Task.FromResult(item?.OrderId == id ? item : null);
    public Task<CreateResult> Create(OrderItem order) { Writes++; item ??= order; return Task.FromResult(new CreateResult(item, true)); }
    public Task<OrderPage> List(string owner, int limit, string? token) => Task.FromResult(new OrderPage(item?.UserId == owner ? [item] : [], null));
}
sealed class Transport : HttpMessageHandler
{
    public string Body { get; set; } = "{}"; public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public Uri? Uri { get; private set; } public string? Authorization { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    { Uri=request.RequestUri; Authorization=request.Headers.Authorization?.ToString(); return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) }); }
}
sealed class CaptureDatabase() : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"), RegionEndpoint.APSouth1)
{
    private Dictionary<string, AttributeValue>? persisted;
    public TransactWriteItemsRequest? LastWrite { get; private set; } public QueryRequest? LastQuery { get; private set; }
    public bool Conflict { get; set; } public OrderItem? Winner { get; set; } public int Queries { get; private set; }
    public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(TransactWriteItemsRequest request, CancellationToken cancellationToken = default)
    { LastWrite=request; if(Conflict) throw new TransactionCanceledException("Contending request"); persisted=request.TransactItems[0].Put.Item; return Task.FromResult(new TransactWriteItemsResponse()); }
    public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken cancellationToken = default)
    {
        var key = request.Key["orderId"].S;
        if(Winner is null) return Task.FromResult(new GetItemResponse { Item=[] });
        if(key.StartsWith("HOLD#")) return Task.FromResult(new GetItemResponse { Item=new() { ["targetOrderId"]=new() { S=Winner.OrderId } } });
        return Task.FromResult(new GetItemResponse { Item=persisted! });
    }
    public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    { Queries++; LastQuery=request; return Task.FromResult(new QueryResponse { Items=[] }); }
}
sealed class Context : ILambdaContext
{
    public string AwsRequestId => "test"; public IClientContext ClientContext => null!; public string FunctionName => "order-test";
    public string FunctionVersion => "1"; public ICognitoIdentity Identity => null!; public string InvokedFunctionArn => "test";
    public ILambdaLogger Logger { get; } = new Logger(); public string LogGroupName => "test"; public string LogStreamName => "test";
    public int MemoryLimitInMB => 256; public TimeSpan RemainingTime => TimeSpan.FromSeconds(30);
}
sealed class Logger : ILambdaLogger { public void Log(string message) { } public void LogLine(string message) { } }
