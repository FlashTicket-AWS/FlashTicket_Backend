using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace SeatService.Lambda;

public sealed record HoldItem(string HoldId, string EventId, string UserId, string[] SeatIds,
    int TotalPrice, DateTimeOffset ExpiresAt, string Status);
public sealed class SeatRequestException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}
public interface IHoldService
{
    Task<HoldItem> Create(string eventId, string userId, string[]? seatIds);
    Task<HoldItem> Get(string holdId, string userId);
    Task Release(string holdId, string userId);
}

// Stateless: correctness is enforced in DynamoDB, not an in-process lock.
public sealed class DynamoDbHolds(IAmazonDynamoDB client, string eventsTable, string seatsTable,
    string holdsTable, TimeProvider clock) : IHoldService
{
    public async Task<HoldItem> Create(string eventId, string userId, string[]? seatIds)
    {
        ValidateIdentity(userId);
        ValidateEvent(eventId);
        if (seatIds is null || seatIds.Length is < 1 or > 4 || seatIds.Any(id =>
            string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.StartsWith("COUNTER#", StringComparison.Ordinal) || id.Any(char.IsControl)) ||
            seatIds.Distinct(StringComparer.Ordinal).Count() != seatIds.Length)
            throw Error(400, "INVALID_SEATS", "Choose 1–4 distinct seat IDs.");
        seatIds = seatIds.ToArray();
        if ((await Read(eventsTable, new() { ["eventId"] = S(eventId) })).Count == 0)
            throw Error(404, "EVENT_NOT_FOUND", "Event not found.");

        // Recover only known, expired holds. The bounded set never replaces the atomic quota condition.
        var counter = await Read(seatsTable, SeatKey(eventId, "COUNTER#" + userId));
        if (counter.TryGetValue("activeHoldIds", out var ids) && Number(counter, "reservedCount") + seatIds.Length > 4)
            foreach (var oldId in (ids.SS ?? []).Take(4)) await ExpireIfDue(oldId, eventId, userId);
        var selected = await ReadSeats(eventId, seatIds);
        var expiredIds = selected.Where(row => Text(row, "status") == "HELD" &&
            Number(row, "expiresAt") <= Now()).Select(row => Text(row, "holdId")).Distinct().ToArray();
        foreach (var oldId in expiredIds)
            await ExpireIfDue(oldId, eventId, null);
        if (expiredIds.Length > 0) selected = await ReadSeats(eventId, seatIds);
        if (selected.Any(row => Text(row, "status") != "AVAILABLE"))
            throw Error(409, "SEAT_NOT_AVAILABLE", "One or more seats are unavailable.");

        var token = Guid.NewGuid().ToString("N"); // DynamoDB ClientRequestToken max length is 36.
        var deadline = Now() + 600;
        var total = checked(selected.Sum(row => int.Parse(row["price"].N, CultureInfo.InvariantCulture)));
        var hold = new HoldItem("hold_" + token, eventId, userId, seatIds, total,
            DateTimeOffset.FromUnixTimeSeconds(deadline), "HELD");
        var actions = new List<TransactWriteItem>
        {
            new() { ConditionCheck = new ConditionCheck
            {
                TableName = eventsTable, Key = new() { ["eventId"] = S(eventId) },
                ConditionExpression = "attribute_exists(eventId)"
            } }
        };
        foreach (var row in selected)
            actions.Add(new() { Update = new Update
            {
                TableName = seatsTable, Key = SeatKey(eventId, Text(row, "seatId")),
                ConditionExpression = "#state = :available AND #type = :seat AND price = :price AND #rev = :rev",
                UpdateExpression = "SET #state = :held, holdId = :hold, userId = :user, expiresAt = :deadline ADD #rev :one",
                ExpressionAttributeNames = new() { ["#state"] = "status", ["#type"] = "entityType", ["#rev"] = "revision" },
                ExpressionAttributeValues = new()
                {
                    [":available"] = S("AVAILABLE"), [":seat"] = S("SEAT"), [":held"] = S("HELD"),
                    [":price"] = N(Number(row, "price")), [":rev"] = N(Number(row, "revision")),
                    [":hold"] = S(hold.HoldId), [":user"] = S(userId), [":deadline"] = N(deadline), [":one"] = N(1)
                }
            } });
        actions.Add(new() { Put = new Put
        {
            TableName = holdsTable, ConditionExpression = "attribute_not_exists(holdId)",
            Item = new()
            {
                ["holdId"] = S(hold.HoldId), ["eventId"] = S(eventId), ["userId"] = S(userId),
                ["seatIds"] = new() { L = seatIds.Select(S).ToList() }, ["totalPrice"] = N(total),
                ["expiresAt"] = N(deadline), ["status"] = S("HELD"), ["createdAt"] = N(Now())
            }
        } });
        actions.Add(new() { Update = new Update
        {
            TableName = seatsTable, Key = SeatKey(eventId, "COUNTER#" + userId),
            ConditionExpression = "(attribute_not_exists(#type) OR #type = :counter) AND (attribute_not_exists(#count) OR #count <= :remaining)",
            UpdateExpression = "SET #type = :counter, userId = :user ADD #count :qty, #holds :holdSet",
            ExpressionAttributeNames = new() { ["#type"] = "entityType", ["#count"] = "reservedCount", ["#holds"] = "activeHoldIds" },
            ExpressionAttributeValues = new()
            {
                [":counter"] = S("USER_EVENT_COUNTER"), [":remaining"] = N(4 - seatIds.Length),
                [":qty"] = N(seatIds.Length), [":user"] = S(userId), [":holdSet"] = new() { SS = [hold.HoldId] }
            }
        } });
        try
        {
            await Write(new() { ClientRequestToken = token, TransactItems = actions });
            return hold;
        }
        catch (TransactionCanceledException ex)
        {
            if (Failed(ex, actions.Count - 1)) throw Error(409, "SEAT_LIMIT_EXCEEDED", "Maximum 4 seats per user per event.");
            if (Failed(ex, 0)) throw Error(404, "EVENT_NOT_FOUND", "Event not found.");
            if (Enumerable.Range(1, seatIds.Length).Any(i => Failed(ex, i)))
                throw Error(409, "SEAT_NOT_AVAILABLE", "One or more seats changed or are unavailable.");
            // A conflict may have become a definite seat/quota rejection while the transaction retried.
            if ((await ReadSeats(eventId, seatIds)).Any(row => Text(row, "status") != "AVAILABLE"))
                throw Error(409, "SEAT_NOT_AVAILABLE", "One or more seats are unavailable.");
            var latest = await Read(seatsTable, SeatKey(eventId, "COUNTER#" + userId));
            if (latest.Count > 0 && Number(latest, "reservedCount") + seatIds.Length > 4)
                throw Error(409, "SEAT_LIMIT_EXCEEDED", "Maximum 4 seats per user per event.");
            throw Error(503, "SERVICE_BUSY", "Please retry later.");
        }
    }

    public async Task<HoldItem> Get(string holdId, string userId)
    {
        var snapshot = await OwnHold(holdId, userId);
        if (snapshot.Status == "HELD" && snapshot.ExpiresAt <= clock.GetUtcNow())
        {
            await ExpireIfDue(holdId, snapshot.EventId, userId);
            snapshot = await OwnHold(holdId, userId);
        }
        return snapshot;
    }

    public async Task Release(string holdId, string userId)
    {
        var hold = await OwnHold(holdId, userId);
        await Finish(hold, hold.ExpiresAt <= clock.GetUtcNow());
    }

    // The optional deadline prevents an old scheduled event from applying to a changed hold.
    public async Task<bool> ExpireIfDue(string holdId, string eventId, string? userId, long? expectedExpiresAt = null)
    {
        var row = await Read(holdsTable, new() { ["holdId"] = S(holdId) });
        if (row.Count == 0) return false;
        var hold = Map(row);
        if (expectedExpiresAt is not null && hold.ExpiresAt.ToUnixTimeSeconds() != expectedExpiresAt) return false;
        if (hold.EventId != eventId || (userId is not null && hold.UserId != userId) ||
            hold.Status != "HELD" || hold.ExpiresAt > clock.GetUtcNow() || row.ContainsKey("boundOrderId")) return false;
        await Finish(hold, true);
        return true;
    }

    private async Task Finish(HoldItem hold, bool expired)
    {
        if (hold.Status is "RELEASED" or "EXPIRED") return;
        if (hold.Status != "HELD") throw Error(409, "HOLD_NOT_RELEASABLE", "Hold cannot be released.");
        var deadline = hold.ExpiresAt.ToUnixTimeSeconds();
        var target = expired ? "EXPIRED" : "RELEASED";
        var holdValues = new Dictionary<string, AttributeValue>
        {
            [":held"] = S("HELD"), [":target"] = S(target), [":user"] = S(hold.UserId),
            [":deadline"] = N(deadline), [":finished"] = N(Now())
        };
        if (expired) holdValues[":now"] = N(Now());
        var actions = new List<TransactWriteItem>
        {
            new() { Update = new Update
            {
                TableName = holdsTable, Key = new() { ["holdId"] = S(hold.HoldId) },
                ConditionExpression = "#state = :held AND userId = :user AND expiresAt = :deadline AND attribute_not_exists(boundOrderId)" +
                    (expired ? " AND expiresAt <= :now" : ""),
                UpdateExpression = "SET #state = :target, finishedAt = :finished",
                ExpressionAttributeNames = new() { ["#state"] = "status" }, ExpressionAttributeValues = holdValues
            } }
        };
        foreach (var seatId in hold.SeatIds)
            actions.Add(new() { Update = new Update
            {
                TableName = seatsTable, Key = SeatKey(hold.EventId, seatId),
                ConditionExpression = "#state = :held AND holdId = :hold AND userId = :user AND expiresAt = :deadline",
                UpdateExpression = "SET #state = :available REMOVE holdId, userId, expiresAt ADD #rev :one",
                ExpressionAttributeNames = new() { ["#state"] = "status", ["#rev"] = "revision" },
                ExpressionAttributeValues = new()
                {
                    [":held"] = S("HELD"), [":hold"] = S(hold.HoldId), [":user"] = S(hold.UserId),
                    [":deadline"] = N(deadline), [":available"] = S("AVAILABLE"), [":one"] = N(1)
                }
            } });
        actions.Add(new() { Update = new Update
        {
            TableName = seatsTable, Key = SeatKey(hold.EventId, "COUNTER#" + hold.UserId),
            ConditionExpression = "#type = :counter AND #count >= :qty AND contains(#holds, :hold)",
            UpdateExpression = "ADD #count :negative DELETE #holds :holdSet",
            ExpressionAttributeNames = new() { ["#type"] = "entityType", ["#count"] = "reservedCount", ["#holds"] = "activeHoldIds" },
            ExpressionAttributeValues = new()
            {
                [":counter"] = S("USER_EVENT_COUNTER"), [":qty"] = N(hold.SeatIds.Length),
                [":negative"] = N(-hold.SeatIds.Length), [":hold"] = S(hold.HoldId), [":holdSet"] = new() { SS = [hold.HoldId] }
            }
        } });
        try { await Write(new() { ClientRequestToken = Guid.NewGuid().ToString("N"), TransactItems = actions }); }
        catch (TransactionCanceledException)
        {
            var current = await Read(holdsTable, new() { ["holdId"] = S(hold.HoldId) });
            if (current.Count > 0 && Text(current, "status") is "RELEASED" or "EXPIRED") return;
            if (current.ContainsKey("boundOrderId"))
                throw Error(409, "HOLD_BOUND_TO_ORDER", "This hold must be handled through its order.");
            throw Error(503, "HOLD_STATE_CONFLICT", "Unable to release the hold safely. Please retry.");
        }
    }

    private async Task<HoldItem> OwnHold(string holdId, string userId)
    {
        ValidateIdentity(userId);
        if (string.IsNullOrWhiteSpace(holdId) || !holdId.StartsWith("hold_", StringComparison.Ordinal) || holdId.Length > 128)
            throw Error(400, "INVALID_REQUEST", "A valid holdId is required.");
        var row = await Read(holdsTable, new() { ["holdId"] = S(holdId) });
        if (row.Count == 0 || Text(row, "userId") != userId)
            throw Error(404, "HOLD_NOT_FOUND", "Hold not found.");
        return Map(row);
    }

    private async Task<Dictionary<string, AttributeValue>[]> ReadSeats(string eventId, string[] seatIds)
    {
        var rows = await Task.WhenAll(seatIds.Select(id => Read(seatsTable, SeatKey(eventId, id))));
        if (rows.Any(row => row.Count == 0 || Text(row, "entityType") != "SEAT"))
            throw Error(404, "SEAT_NOT_FOUND", "Seat not found.");
        return rows;
    }
    private async Task<Dictionary<string, AttributeValue>> Read(string table, Dictionary<string, AttributeValue> key) =>
        (await client.GetItemAsync(new GetItemRequest { TableName = table, Key = key, ConsistentRead = true })).Item ?? new();
    private async Task Write(TransactWriteItemsRequest request)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await client.TransactWriteItemsAsync(request); return; }
            catch (TransactionCanceledException ex) when (attempt < 4 && ex.CancellationReasons is { Count: > 0 } reasons &&
                reasons.All(reason => reason.Code is "None" or "TransactionConflict") && reasons.Any(reason => reason.Code == "TransactionConflict"))
            {
                // Preserve the exact request/token across retries, including timestamps.
                await Task.Delay(Random.Shared.Next(15, 45) * (attempt + 1));
            }
        }
    }
    private static bool Failed(TransactionCanceledException ex, int index) =>
        ex.CancellationReasons is { } reasons && reasons.Count > index && reasons[index].Code == "ConditionalCheckFailed";
    private static HoldItem Map(Dictionary<string, AttributeValue> row) => new(Text(row, "holdId"), Text(row, "eventId"),
        Text(row, "userId"), row["seatIds"].L.Select(item => item.S).ToArray(),
        checked((int)Number(row, "totalPrice")), DateTimeOffset.FromUnixTimeSeconds(Number(row, "expiresAt")), Text(row, "status"));
    private long Now() => clock.GetUtcNow().ToUnixTimeSeconds();
    private static Dictionary<string, AttributeValue> SeatKey(string eventId, string seatId) =>
        new() { ["eventId"] = S(eventId), ["seatId"] = S(seatId) };
    private static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
    private static string Text(Dictionary<string, AttributeValue> row, string key) => row[key].S;
    private static long Number(Dictionary<string, AttributeValue> row, string key) => long.Parse(row[key].N, CultureInfo.InvariantCulture);
    private static SeatRequestException Error(int status, string code, string message) => new(status, code, message);
    public static void ValidateEvent(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId) || !eventId.StartsWith("evt_", StringComparison.Ordinal) || eventId.Length > 128 || eventId.Any(char.IsControl))
            throw Error(400, "INVALID_REQUEST", "A valid eventId is required.");
    }
    private static void ValidateIdentity(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > 128 || userId.Any(char.IsControl))
            throw Error(401, "UNAUTHORIZED", "A verified user identity is required.");
    }
}
