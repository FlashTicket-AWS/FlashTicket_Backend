using System.Text.Json;
using System.Text;
using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace SeatService.Lambda;

public sealed class Function
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ISeatCatalog catalog;
    private readonly string allowedOrigin;
    private readonly string appClientId;
    private readonly IHoldService? holds;

    public Function()
    {
        var client = new AmazonDynamoDBClient();
        catalog = new DynamoDbCatalog(client, Required("EVENTS_TABLE"), Required("SEATS_TABLE"));
        holds = new DynamoDbHolds(client, Required("EVENTS_TABLE"), Required("SEATS_TABLE"), Required("HOLDS_TABLE"), TimeProvider.System);
        allowedOrigin = Required("ALLOWED_ORIGIN");
        appClientId = Required("COGNITO_APP_CLIENT_ID");
    }

    public Function(ISeatCatalog catalog, string allowedOrigin, string appClientId, IHoldService? holds = null)
    {
        this.catalog = catalog;
        this.allowedOrigin = allowedOrigin;
        this.appClientId = appClientId;
        this.holds = holds;
    }

    public async Task<APIGatewayProxyResponse> Handle(APIGatewayProxyRequest request, ILambdaContext context)
    {
        // Only trust claims supplied by the API Gateway Cognito authorizer.
        // Never parse a raw Bearer token or accept X-User-Id in the deployed function.
        var claims = request.RequestContext?.Authorizer?.Claims;
        if (claims is null || !claims.TryGetValue("sub", out var sub) || string.IsNullOrWhiteSpace(sub) ||
            !claims.TryGetValue("token_use", out var tokenUse) || tokenUse != "id" ||
            !claims.TryGetValue("aud", out var audience) || audience != appClientId)
            return Error(401, "UNAUTHORIZED", "A Cognito ID token for the configured app client is required.");

        try
        {
            if (holds is not null && request.Resource == "/events/{eventId}/holds" && request.HttpMethod == "POST")
            {
                var payload = ParseHold(request);
                var hold = await holds.Create(Value(request.PathParameters, "eventId") ?? "", sub, payload.SeatIds);
                var response = Reply(201, hold);
                var stage = request.RequestContext?.Stage;
                var stagePath = string.IsNullOrEmpty(stage) || stage == "$default" ? "" : "/" + stage;
                response.Headers["Location"] = stagePath + "/holds/" + hold.HoldId;
                return response;
            }
            if (holds is not null && request.Resource == "/holds/{holdId}")
            {
                var holdId = Value(request.PathParameters, "holdId") ?? "";
                if (request.HttpMethod == "GET") return Reply(200, await holds.Get(holdId, sub));
                if (request.HttpMethod == "DELETE")
                {
                    await holds.Release(holdId, sub);
                    return Reply(204, null);
                }
            }
            if (request.HttpMethod != "GET") return Error(404, "ROUTE_NOT_FOUND", "Route not found.");
            var query = request.QueryStringParameters;
            var limit = 20;
            if (query is not null && query.TryGetValue("limit", out var rawLimit) &&
                (!int.TryParse(rawLimit, out limit) || limit is < 1 or > 100))
                return Error(400, "INVALID_REQUEST", "limit must be between 1 and 100.");
            var nextToken = Value(query, "nextToken");
            if (nextToken is not null && (nextToken.Length is 0 or > 128 || nextToken.Any(char.IsControl)))
                return Error(400, "INVALID_REQUEST", "Invalid pagination token.");
            if (request.Resource == "/events")
            {
                var page = await catalog.ListEvents(limit, nextToken);
                return Reply(200, new { events = page.Items, nextToken = page.NextToken });
            }
            if (request.Resource is not ("/events/{eventId}" or "/events/{eventId}/seats"))
                return Error(404, "ROUTE_NOT_FOUND", "Route not found.");
            var eventId = Value(request.PathParameters, "eventId");
            if (string.IsNullOrWhiteSpace(eventId) || eventId.Length > 128 || !eventId.StartsWith("evt_", StringComparison.Ordinal))
                return Error(400, "INVALID_REQUEST", "A valid eventId is required.");
            var item = await catalog.GetEvent(eventId);
            if (item is null) return Error(404, "EVENT_NOT_FOUND", "Event not found.");
            if (request.Resource == "/events/{eventId}") return Reply(200, item);
            var seats = await catalog.ListSeats(eventId, limit, nextToken);
            return Reply(200, new { eventId, seats = seats.Items, nextToken = seats.NextToken });
        }
        catch (SeatRequestException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        catch (ProvisionedThroughputExceededException)
        {
            return Error(503, "SERVICE_BUSY", "Please retry later.");
        }
        catch (Exception ex)
        {
            // Log the error type and correlation ID only; no tokens, request body or claims.
            context.Logger.LogLine($"SeatError type={ex.GetType().Name} requestId={context.AwsRequestId}");
            return Error(500, "INTERNAL_ERROR", "Unable to process the request.");
        }
    }

    private APIGatewayProxyResponse Error(int status, string code, string message) =>
        Reply(status, new { error = new { code, message } });
    private APIGatewayProxyResponse Reply(int status, object? value) => new()
    {
        StatusCode = status, Body = status == 204 ? "" : JsonSerializer.Serialize(value, Json),
        Headers = new Dictionary<string, string>()
        {
            ["Content-Type"] = "application/json", ["Cache-Control"] = "no-store",
            ["Access-Control-Allow-Origin"] = allowedOrigin, ["Vary"] = "Origin"
        }
    };
    private static string? Value(IDictionary<string, string>? values, string key) =>
        values is not null && values.TryGetValue(key, out var value) ? value : null;
    private static HoldPayload ParseHold(APIGatewayProxyRequest request)
    {
        try
        {
            var body = request.Body ?? "";
            if (body.Length > 8192) throw new JsonException();
            if (request.IsBase64Encoded) body = Encoding.UTF8.GetString(Convert.FromBase64String(body));
            return JsonSerializer.Deserialize<HoldPayload>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new SeatRequestException(400, "INVALID_REQUEST", "Supply a JSON object containing only seatIds.");
        }
    }
    private static string Required(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Missing configuration: {name}.");
}

public sealed record HoldPayload(string[]? SeatIds);
