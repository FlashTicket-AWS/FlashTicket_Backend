using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace SeatService.Lambda;

public sealed record EventItem(string EventId, string Name, DateTimeOffset StartsAt, string Venue);
public sealed record SeatItem(string SeatId, int Price, string Status, long Revision);
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextToken);

public interface ISeatCatalog
{
    Task<Page<EventItem>> ListEvents(int limit, string? nextToken);
    Task<EventItem?> GetEvent(string eventId);
    Task<Page<SeatItem>> ListSeats(string eventId, int limit, string? nextToken);
}

public sealed class DynamoDbCatalog(IAmazonDynamoDB client, string eventsTable, string seatsTable) : ISeatCatalog
{
    // Scan is deliberately limited/paginated for the initial PK-only Events schema.
    // A date/status GSI needs agreed access patterns before replacing this scan.
    public async Task<Page<EventItem>> ListEvents(int limit, string? nextToken)
    {
        var result = await client.ScanAsync(new ScanRequest
        {
            TableName = eventsTable, Limit = limit, ConsistentRead = true,
            ExclusiveStartKey = nextToken is null ? null : new() { ["eventId"] = S(nextToken) }
        });
        return new((result.Items ?? []).Select(MapEvent).ToArray(), Cursor(result.LastEvaluatedKey, "eventId"));
    }

    public async Task<EventItem?> GetEvent(string eventId)
    {
        var result = await client.GetItemAsync(new GetItemRequest
        {
            TableName = eventsTable, ConsistentRead = true,
            Key = new() { ["eventId"] = S(eventId) }
        });
        return result.Item is null || result.Item.Count == 0 ? null : MapEvent(result.Item);
    }

    public async Task<Page<SeatItem>> ListSeats(string eventId, int limit, string? nextToken)
    {
        var result = await client.QueryAsync(new QueryRequest
        {
            TableName = seatsTable, Limit = limit, ConsistentRead = true,
            KeyConditionExpression = "eventId = :eventId",
            FilterExpression = "entityType = :seat",
            ExpressionAttributeValues = new() { [":eventId"] = S(eventId), [":seat"] = S("SEAT") },
            ExclusiveStartKey = nextToken is null ? null : new()
            {
                ["eventId"] = S(eventId), ["seatId"] = S(nextToken)
            }
        });
        // DynamoDB Limit counts evaluated items, so a page may be empty but have a cursor.
        return new((result.Items ?? []).Select(MapSeat).ToArray(), Cursor(result.LastEvaluatedKey, "seatId"));
    }

    private static string? Cursor(Dictionary<string, AttributeValue>? key, string name) =>
        key is not null && key.TryGetValue(name, out var value) ? value.S : null;
    private static AttributeValue S(string value) => new() { S = value };
    private static EventItem MapEvent(Dictionary<string, AttributeValue> item) => new(
        Text(item, "eventId"), Text(item, "name"),
        DateTimeOffset.Parse(Text(item, "startsAt"), CultureInfo.InvariantCulture), Text(item, "venue"));
    private static SeatItem MapSeat(Dictionary<string, AttributeValue> item) => new(
        Text(item, "seatId"), int.Parse(item["price"].N, CultureInfo.InvariantCulture),
        Text(item, "status"), long.Parse(item["revision"].N, CultureInfo.InvariantCulture));
    private static string Text(Dictionary<string, AttributeValue> item, string key) => item[key].S;
}
