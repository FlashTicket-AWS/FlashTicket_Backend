using System.Globalization;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace OrderService.Lambda;

public sealed class DynamoDbOrders(IAmazonDynamoDB client, string table) : IOrderStore
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public async Task<OrderItem?> Get(string orderId)
    {
        var row = await Read(orderId);
        return row.Count == 0 ? null : Map(row);
    }

    public async Task<OrderItem?> FindByHold(string holdId)
    {
        var claim = await Read("HOLD#" + holdId);
        if (claim.Count == 0)
            return null;
        var order = await Get(claim["targetOrderId"].S);
        return order
            ?? throw new InvalidOperationException("An order claim has no corresponding order.");
    }

    public async Task<CreateResult> Create(OrderItem order)
    {
        var request = new TransactWriteItemsRequest
        {
            ClientRequestToken = order.OrderId,
            TransactItems =
            [
                new()
                {
                    Put = new()
                    {
                        TableName = table,
                        Item = Row(order),
                        ConditionExpression = "attribute_not_exists(orderId)",
                    },
                },
                new()
                {
                    Put = new()
                    {
                        TableName = table,
                        ConditionExpression = "attribute_not_exists(orderId)",
                        Item = new()
                        {
                            ["orderId"] = S("HOLD#" + order.HoldId),
                            ["itemType"] = S("HOLD_CLAIM"),
                            ["targetOrderId"] = S(order.OrderId),
                        },
                    },
                },
            ],
        };
        // Reuse the same token/payload for ambiguous SDK outcomes. Competing requests resolve to the retained claim.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await client.TransactWriteItemsAsync(request);
                return new(order, true);
            }
            catch (TransactionCanceledException ex)
            {
                var existing = await FindByHold(order.HoldId);
                if (existing is not null)
                    return new(existing, false);
                var reasons = ex.CancellationReasons;
                if (
                    attempt == 3
                    || reasons?.Any(r =>
                        r.Code is not ("None" or "TransactionConflict" or "ConditionalCheckFailed")
                    ) == true
                )
                    throw new OrderException(
                        503,
                        "ORDER_BUSY",
                        "Unable to create the order. Retry the same hold."
                    );
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)));
            }
        }
        throw new InvalidOperationException("Unreachable transaction state.");
    }

    public async Task<OrderPage> List(string userId, int limit, string? nextToken)
    {
        var start = Decode(nextToken, userId);
        var response = await client.QueryAsync(
            new QueryRequest
            {
                TableName = table,
                IndexName = "ByOwner",
                Limit = limit,
                ScanIndexForward = false,
                KeyConditionExpression = "userId = :user",
                ExpressionAttributeValues = new() { [":user"] = S(userId) },
                ExclusiveStartKey = start,
            }
        );
        var rows = response.Items ?? [];
        if (rows.Any(row => row["userId"].S != userId))
            throw new InvalidOperationException("Order query returned an unexpected owner.");
        var key = response.LastEvaluatedKey;
        return new(rows.Select(Map).ToArray(), key is { Count: > 0 } ? Encode(key) : null);
    }

    private async Task<Dictionary<string, AttributeValue>> Read(string id) =>
        (
            await client.GetItemAsync(
                new GetItemRequest
                {
                    TableName = table,
                    ConsistentRead = true,
                    Key = new() { ["orderId"] = S(id) },
                }
            )
        ).Item ?? [];

    private static Dictionary<string, AttributeValue> Row(OrderItem o)
    {
        var row = new Dictionary<string, AttributeValue>
        {
            ["orderId"] = S(o.OrderId),
            ["itemType"] = S("ORDER"),
            ["holdId"] = S(o.HoldId),
            ["eventId"] = S(o.EventId),
            ["userId"] = S(o.UserId),
            ["seatIds"] = new() { L = o.SeatIds.Select(S).ToList() },
            ["totalPrice"] = new() { N = o.TotalPrice.ToString(Invariant) },
            ["currency"] = S(o.Currency),
            ["status"] = S(o.Status),
            ["createdAt"] = S(o.CreatedAt.ToUniversalTime().ToString("O", Invariant)),
            ["expiresAt"] = S(o.ExpiresAt.ToUniversalTime().ToString("O", Invariant)),
            ["createdOrderKey"] = S(
                o.CreatedAt.ToUniversalTime().ToString("O", Invariant) + "#" + o.OrderId
            ),
        };
        if (o.Email is not null)
            row["email"] = S(o.Email);
        return row;
    }

    private static OrderItem Map(Dictionary<string, AttributeValue> r) =>
        new(
            r["orderId"].S,
            r["holdId"].S,
            r["eventId"].S,
            r["userId"].S,
            r["seatIds"].L.Select(v => v.S).ToArray(),
            int.Parse(r["totalPrice"].N, Invariant),
            r["currency"].S,
            r["status"].S,
            DateTimeOffset.Parse(r["createdAt"].S, Invariant),
            DateTimeOffset.Parse(r["expiresAt"].S, Invariant)
        )
        {
            Email = Opt(r, "email"),
            PaymentKey = Opt(r, "paymentKey"),
            PaymentMethod = Opt(r, "paymentMethod"),
            PaymentResult = Opt(r, "paymentResult"),
            FailureReason = Opt(r, "failureReason"),
            RefundStatus = Opt(r, "refundStatus"),
            EmailStatus = Opt(r, "emailStatus"),
            PaidAt = Opt(r, "paidAt") is { } paid ? DateTimeOffset.Parse(paid, Invariant) : null,
            Tickets =
                r.TryGetValue("tickets", out var t) && t.L is { Count: > 0 }
                    ? t
                        .L.Select(v => new TicketView(
                            v.M["ticketId"].S,
                            v.M["seatId"].S,
                            v.M["qrContent"].S
                        ))
                        .ToArray()
                    : null,
        };

    private static string? Opt(Dictionary<string, AttributeValue> r, string key) =>
        r.TryGetValue(key, out var v) && v.S is { Length: > 0 } ? v.S : null;

    public async Task<bool> BeginPayment(
        string orderId,
        string userId,
        string idempotencyKey,
        string method,
        DateTimeOffset now
    )
    {
        try
        {
            await client.UpdateItemAsync(
                new UpdateItemRequest
                {
                    TableName = table,
                    Key = new() { ["orderId"] = S(orderId) },
                    ConditionExpression = "#type = :order AND #state = :pending AND userId = :user",
                    UpdateExpression =
                        "SET #state = :processing, paymentKey = :key, paymentMethod = :method, paymentStartedAt = :now",
                    ExpressionAttributeNames = new()
                    {
                        ["#type"] = "itemType",
                        ["#state"] = "status",
                    },
                    ExpressionAttributeValues = new()
                    {
                        [":order"] = S("ORDER"),
                        [":pending"] = S("PENDING"),
                        [":processing"] = S("PROCESSING"),
                        [":user"] = S(userId),
                        [":key"] = S(idempotencyKey),
                        [":method"] = S(method),
                        [":now"] = S(now.ToUniversalTime().ToString("O", Invariant)),
                    },
                }
            );
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    private static string Encode(Dictionary<string, AttributeValue> key) =>
        Convert.ToBase64String(
            Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(key.ToDictionary(k => k.Key, v => v.Value.S))
            )
        );

    private static Dictionary<string, AttributeValue>? Decode(string? token, string userId)
    {
        if (token is null)
            return null;
        try
        {
            if (token.Length is 0 or > 2048)
                throw new FormatException();
            var key = JsonSerializer.Deserialize<Dictionary<string, string>>(
                Convert.FromBase64String(token)
            );
            if (
                key is null
                || key.Count != 3
                || !key.TryGetValue("userId", out var owner)
                || owner != userId
                || !key.TryGetValue("orderId", out var orderId)
                || !key.TryGetValue("createdOrderKey", out var sort)
                || string.IsNullOrWhiteSpace(sort)
                || sort.Length > 160
            )
                throw new FormatException();
            Orders.ValidateId(orderId, "ord");
            return key.ToDictionary(k => k.Key, v => S(v.Value));
        }
        catch (Exception ex)
            when (ex is FormatException or JsonException or OrderException or ArgumentException)
        {
            throw Orders.Invalid("Invalid pagination token for this user.");
        }
    }

    private static AttributeValue S(string value) => new() { S = value };
}
