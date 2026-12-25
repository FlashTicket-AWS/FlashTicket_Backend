using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.StepFunctions;
using Amazon.StepFunctions.Model;
using OrderService.Lambda;

var passed = 0;
var now = DateTimeOffset.Parse("2026-12-24T01:00:00Z");
var hold = new HoldSnapshot("hold_live", "evt_live", "buyer", ["A02", "A01"], 500000, now.AddMinutes(5), "HELD");
var store = new MemoryStore(); var seat = new SeatStub(hold); var workflow = new WorkflowStub(); var service = new Orders(store, seat, new FixedClock(now), workflow);
var result = await service.Create("hold_live", "buyer");
Assert(result.Created && result.Order.TotalPrice == 500000 && result.Order.Currency == "VND" && result.Order.Status == "PENDING" && result.Order.SeatIds.SequenceEqual(["A01", "A02"]), "Order must use canonical Seat data.");
Pass("create uses Seat owner, seats, deadline and server price");
var repeated = await service.Create("hold_live", "buyer");
Assert(!repeated.Created && repeated.Order.OrderId == result.Order.OrderId && seat.Calls == 1, "Retry must reuse the claim.");
await Reject(() => service.Create("hold_live", "other"), 404);
await Reject(() => service.Get(result.Order.OrderId, "other"), 404);
Pass("same hold retries reuse one order and ownership cannot be bypassed");
foreach (var bad in new[] { hold with { UserId = "other" }, hold with { Status = "RELEASED" }, hold with { ExpiresAt = now }, hold with { BoundOrderId = "ord_other" }, hold with { SeatIds = ["A01", "A01"] } })
{
    var isolated = new MemoryStore();
    await Reject(() => new Orders(isolated, new SeatStub(bad), new FixedClock(now)).Create("hold_live", "buyer"), bad.UserId != "buyer" ? 404 : bad.SeatIds.Distinct().Count() == 1 && bad.SeatIds.Length == 2 ? 502 : 409);
    Assert(isolated.Writes == 0, "Rejected hold must not write.");
}
Pass("foreign, released, expired, bound and malformed holds never write an order");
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
Pass("handler returns stable replay, Location and exact CORS");
await Reject(() => service.Pay(result.Order.OrderId, "buyer", null, "sim_ok"), 400);
await Reject(() => service.Pay(result.Order.OrderId, "buyer", "key-00000001", "card_4242"), 400);
await Reject(() => service.Pay(result.Order.OrderId, "other", "key-00000001", "sim_ok"), 404);
Assert(store.Payments == 0 && workflow.Starts.Count == 0, "Rejected payment changed state.");
var paid = await service.Pay(result.Order.OrderId, "buyer", "key-00000001", "sim_ok");
var replay = await service.Pay(result.Order.OrderId, "buyer", "key-00000001", "sim_ok");
Assert(paid.Accepted && paid.Order.Status == "PROCESSING" && replay.Accepted && store.Payments == 1, "Payment was not started exactly once.");
Assert(workflow.Starts.All(id => id == result.Order.OrderId), "Workflow must be keyed by orderId.");
await Reject(() => service.Pay(result.Order.OrderId, "buyer", "key-00000002", "sim_ok"), 409);
await Reject(() => service.Pay(result.Order.OrderId, "buyer", "key-00000001", "sim_decline"), 422);
Pass("payment needs Idempotency-Key, starts once per order and rejects key reuse with another payload");
var late = new MemoryStore(); var lateService = new Orders(late, new SeatStub(hold), new FixedClock(now), workflow);
var lateOrder = (await lateService.Create("hold_live", "buyer")).Order;
await Reject(() => new Orders(late, new SeatStub(hold), new FixedClock(hold.ExpiresAt.AddSeconds(-10)), workflow).Pay(lateOrder.OrderId, "buyer", "key-00000003", "sim_ok"), 409);
Assert(late.Payments == 0, "Payment started too close to the hold deadline.");
var payRequest = Request("POST", "/orders/{orderId}/pay", "{\"paymentMethod\":\"sim_ok\"}");
payRequest.PathParameters = new Dictionary<string, string> { ["orderId"] = result.Order.OrderId };
payRequest.Headers["Idempotency-Key"] = "key-00000001";
var payResponse = await function.Handle(payRequest, new Context());
Assert(payResponse.StatusCode == 202 && !payResponse.Body.Contains("key-00000001") && !payResponse.Body.Contains("paymentKey"), "Pay response leaked the key or was not 202.");
payRequest.Body = "{\"paymentMethod\":\"sim_ok\",\"totalPrice\":1}";
Assert((await function.Handle(payRequest, new Context())).StatusCode == 400, "Client pricing accepted on pay.");
Pass("payment near the deadline is refused; handler returns 202 without exposing the key");
var sfn = new CaptureStepFunctions();
sfn.Output = "{\"found\":true,\"hold\":{\"holdId\":\"hold_live\",\"eventId\":\"evt_live\",\"userId\":\"buyer\",\"seatIds\":[\"A01\"],\"totalPrice\":250000,\"expiresAt\":1798000000,\"status\":\"HELD\"}}";
var internalSeat = new SeatClient(sfn, "arn:seat-get-hold");
var fetched = await internalSeat.GetHold("hold_live", "buyer");
Assert(fetched.TotalPrice == 250000 && fetched.ExpiresAt.ToUnixTimeSeconds() == 1798000000 && sfn.LastInput!.Contains("\"userId\":\"buyer\"") && !sfn.LastInput.Contains("Bearer"), "Wrong internal Seat request.");
sfn.Output = "{\"found\":false}"; await Reject(() => internalSeat.GetHold("hold_live", "buyer"), 404);
sfn.Status = SyncExecutionStatus.FAILED; await Reject(() => internalSeat.GetHold("hold_live", "buyer"), 503);
sfn.Status = SyncExecutionStatus.SUCCEEDED; sfn.Output = "not-json"; await Reject(() => internalSeat.GetHold("hold_live", "buyer"), 502);
Pass("internal Seat client sends only holdId/userId over IAM and fails closed");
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
    HttpMethod = method, Resource = resource, Body = body, Headers = new Dictionary<string,string>(),
    RequestContext = new() { Stage="dev", Authorizer = new() { Claims = new Dictionary<string,string> { ["sub"]="buyer", ["aud"]="client", ["token_use"]="id" } } }
};
sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
sealed class SeatStub(HoldSnapshot snapshot) : ISeatClient
{
    public int Calls { get; private set; }
    public Task<HoldSnapshot> GetHold(string holdId, string userId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(snapshot); }
}
sealed class MemoryStore : IOrderStore
{
    private OrderItem? item;
    public int Writes { get; private set; }
    public Task<OrderItem?> FindByHold(string id) => Task.FromResult(item?.HoldId == id ? item : null);
    public Task<OrderItem?> Get(string id) => Task.FromResult(item?.OrderId == id ? item : null);
    public Task<CreateResult> Create(OrderItem order) { Writes++; item ??= order; return Task.FromResult(new CreateResult(item, true)); }
    public Task<OrderPage> List(string owner, int limit, string? token) => Task.FromResult(new OrderPage(item?.UserId == owner ? [item] : [], null));
    public int Payments { get; private set; }
    public Task<bool> BeginPayment(string id, string owner, string key, string method, DateTimeOffset at)
    {
        if (item is null || item.OrderId != id || item.UserId != owner || item.Status != "PENDING") return Task.FromResult(false);
        Payments++; item = item with { Status = "PROCESSING", PaymentKey = key, PaymentMethod = method }; return Task.FromResult(true);
    }
}
sealed class WorkflowStub : IPaymentWorkflow { public List<string> Starts { get; } = []; public Task Start(string orderId) { Starts.Add(orderId); return Task.CompletedTask; } }
sealed class CaptureStepFunctions() : AmazonStepFunctionsClient(new BasicAWSCredentials("local", "local"), RegionEndpoint.APSouth1)
{
    public string Output { get; set; } = "{}"; public SyncExecutionStatus Status { get; set; } = SyncExecutionStatus.SUCCEEDED; public string? LastInput { get; private set; }
    public override Task<StartSyncExecutionResponse> StartSyncExecutionAsync(StartSyncExecutionRequest request, CancellationToken cancellationToken = default)
    { LastInput = request.Input; return Task.FromResult(new StartSyncExecutionResponse { Status = Status, Output = Output }); }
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
