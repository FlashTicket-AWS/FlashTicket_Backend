using System.Text.Json;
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

    public Function() : this(
        new DynamoDbCatalog(new AmazonDynamoDBClient(), Required("EVENTS_TABLE"), Required("SEATS_TABLE")),
        Required("ALLOWED_ORIGIN"), Required("COGNITO_APP_CLIENT_ID")) { }

    public Function(ISeatCatalog catalog, string allowedOrigin, string appClientId)
    {
        this.catalog = catalog;
        this.allowedOrigin = allowedOrigin;
        this.appClientId = appClientId;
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

        if (request.HttpMethod != "GET") return Error(404, "ROUTE_NOT_FOUND", "Route not found.");
        var query = request.QueryStringParameters;
        var limit = 20;
        if (query is not null && query.TryGetValue("limit", out var rawLimit) &&
            (!int.TryParse(rawLimit, out limit) || limit is < 1 or > 100))
            return Error(400, "INVALID_REQUEST", "limit must be between 1 and 100.");
        var nextToken = Value(query, "nextToken");
        if (nextToken is not null && (nextToken.Length is 0 or > 128 || nextToken.Any(char.IsControl)))
            return Error(400, "INVALID_REQUEST", "Invalid pagination token.");

        try
        {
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
        catch (ProvisionedThroughputExceededException)
        {
            return Error(503, "SERVICE_BUSY", "Please retry later.");
        }
        catch (Exception ex)
        {
            // Log the error type and correlation ID only; no tokens, request body or claims.
            context.Logger.LogLine($"CatalogError type={ex.GetType().Name} requestId={context.AwsRequestId}");
            return Error(500, "INTERNAL_ERROR", "Unable to read the catalog.");
        }
    }

    private APIGatewayProxyResponse Error(int status, string code, string message) =>
        Reply(status, new { error = new { code, message } });
    private APIGatewayProxyResponse Reply(int status, object value) => new()
    {
        StatusCode = status, Body = JsonSerializer.Serialize(value, Json),
        Headers = new Dictionary<string, string>()
        {
            ["Content-Type"] = "application/json", ["Cache-Control"] = "no-store",
            ["Access-Control-Allow-Origin"] = allowedOrigin, ["Vary"] = "Origin"
        }
    };
    private static string? Value(IDictionary<string, string>? values, string key) =>
        values is not null && values.TryGetValue(key, out var value) ? value : null;
    private static string Required(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Missing configuration: {name}.");
}
