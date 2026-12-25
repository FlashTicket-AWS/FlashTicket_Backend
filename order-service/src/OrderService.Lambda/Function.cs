using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
namespace OrderService.Lambda;

public sealed class Function
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly Orders orders;
    private readonly string origin;
    private readonly string appClient;
    public Function() : this(new Orders(new DynamoDbOrders(new AmazonDynamoDBClient(), Required("ORDERS_TABLE")),
        new SeatClient(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }), Required("SEAT_API_BASE_URL")),
        TimeProvider.System), Required("ALLOWED_ORIGIN"), Required("COGNITO_APP_CLIENT_ID")) { }
    public Function(Orders orders, string origin, string appClient) { this.orders = orders; this.origin = origin; this.appClient = appClient; }
    public async Task<APIGatewayProxyResponse> Handle(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var claims = request.RequestContext?.Authorizer?.Claims;
        if (claims is null || !claims.TryGetValue("sub", out var user) || string.IsNullOrWhiteSpace(user) || user.Length > 128 ||
            !claims.TryGetValue("aud", out var aud) || aud != appClient || !claims.TryGetValue("token_use", out var use) || use != "id")
            return Error(401, "UNAUTHORIZED", "A Cognito ID token for the configured app client is required.");
        try
        {
            if (request.Resource == "/orders" && request.HttpMethod == "POST")
            {
                var body = Parse(request);
                var authorization = request.Headers?.FirstOrDefault(h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).Value;
                if (string.IsNullOrWhiteSpace(authorization) || authorization.Length > 16384)
                    return Error(401, "UNAUTHORIZED", "An Authorization bearer token is required.");
                var result = await orders.Create(body.HoldId ?? "", user, authorization);
                var response = Reply(result.Created ? 201 : 200, result.Order);
                var stage = request.RequestContext?.Stage;
                response.Headers["Location"] = (string.IsNullOrEmpty(stage) || stage == "$default" ? "" : "/" + stage) + "/orders/" + result.Order.OrderId;
                return response;
            }
            if (request.Resource == "/orders/{orderId}" && request.HttpMethod == "GET")
                return Reply(200, await orders.Get(Value(request.PathParameters, "orderId") ?? "", user));
            if (request.Resource == "/orders" && request.HttpMethod == "GET")
            {
                var rawLimit = Value(request.QueryStringParameters, "limit");
                var limit = 20;
                if (rawLimit is not null && !int.TryParse(rawLimit, out limit)) throw Orders.Invalid("Invalid limit.");
                return Reply(200, await orders.List(user, limit, Value(request.QueryStringParameters, "nextToken")));
            }
            return Error(404, "ROUTE_NOT_FOUND", "Route not found.");
        }
        catch (OrderException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        catch (Exception ex)
        {
            context.Logger.LogLine($"OrderError type={ex.GetType().Name} requestId={context.AwsRequestId}");
            return Error(503, "ORDER_UNAVAILABLE", "Unable to process the order. Retry later.");
        }
    }
    private static CreatePayload Parse(APIGatewayProxyRequest request)
    {
        try
        {
            var body = request.Body ?? "";
            if (body.Length > 8192) throw new JsonException();
            if (request.IsBase64Encoded) body = Encoding.UTF8.GetString(Convert.FromBase64String(body));
            return JsonSerializer.Deserialize<CreatePayload>(body, Json) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        { throw Orders.Invalid("Supply a JSON object containing only holdId."); }
    }
    private APIGatewayProxyResponse Error(int code, string name, string message) => Reply(code, new { error = new { code = name, message } });
    private APIGatewayProxyResponse Reply(int code, object body) => new()
    {
        StatusCode = code, Body = JsonSerializer.Serialize(body, Json), Headers = new Dictionary<string, string>
        { ["Content-Type"] = "application/json", ["Cache-Control"] = "no-store", ["Access-Control-Allow-Origin"] = origin, ["Vary"] = "Origin" }
    };
    private static string? Value(IDictionary<string, string>? values, string key) => values?.TryGetValue(key, out var value) == true ? value : null;
    private static string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Missing " + name);
}
public sealed record CreatePayload(string? HoldId);
