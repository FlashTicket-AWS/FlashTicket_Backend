using System.Text.RegularExpressions;

namespace OrderService.Lambda;

public sealed record HoldSnapshot(string HoldId, string EventId, string UserId, string[] SeatIds,
    int TotalPrice, DateTimeOffset ExpiresAt, string Status);
public sealed record OrderItem(string OrderId, string HoldId, string EventId, string UserId, string[] SeatIds,
    int TotalPrice, string Currency, string Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);
public sealed record OrderPage(IReadOnlyList<OrderItem> Orders, string? NextToken);
public sealed record CreateResult(OrderItem Order, bool Created);
public sealed class OrderException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}
public interface ISeatClient
{
    Task<HoldSnapshot> GetHold(string holdId, string authorization, CancellationToken cancellationToken = default);
}
public interface IOrderStore
{
    Task<OrderItem?> FindByHold(string holdId);
    Task<OrderItem?> Get(string orderId);
    Task<CreateResult> Create(OrderItem order);
    Task<OrderPage> List(string userId, int limit, string? nextToken);
}

public sealed class Orders(IOrderStore store, ISeatClient seats, TimeProvider clock)
{
    public async Task<CreateResult> Create(string holdId, string userId, string authorization)
    {
        ValidateId(holdId, "hold");
        // A retained, transactionally written claim makes retries stable even if the hold has ended.
        var existing = await store.FindByHold(holdId);
        if (existing is not null) return new(Own(existing, userId), false);
        var hold = await seats.GetHold(holdId, authorization);
        if (hold.UserId != userId || hold.HoldId != holdId)
            throw new OrderException(404, "HOLD_NOT_FOUND", "Hold not found.");
        if (hold.Status != "HELD" || hold.ExpiresAt <= clock.GetUtcNow())
            throw new OrderException(409, "HOLD_NOT_ACTIVE", "The hold is no longer active.");
        ValidateSnapshot(hold);
        var order = new OrderItem("ord_" + Guid.NewGuid().ToString("N"), hold.HoldId, hold.EventId, userId,
            hold.SeatIds.Order(StringComparer.Ordinal).ToArray(), hold.TotalPrice, "VND", "PENDING",
            clock.GetUtcNow(), hold.ExpiresAt);
        var result = await store.Create(order);
        return result with { Order = Own(result.Order, userId) };
    }
    public async Task<OrderItem> Get(string orderId, string userId)
    {
        ValidateId(orderId, "ord");
        return Own(await store.Get(orderId), userId);
    }
    public Task<OrderPage> List(string userId, int limit, string? nextToken)
    {
        if (limit is < 1 or > 100) throw Invalid("limit must be between 1 and 100.");
        return store.List(userId, limit, nextToken);
    }
    private static OrderItem Own(OrderItem? order, string userId) =>
        order is null || order.UserId != userId
            ? throw new OrderException(404, "ORDER_NOT_FOUND", "Order not found.") : order;
    public static void ValidateId(string? value, string prefix)
    {
        if (value is null || !Regex.IsMatch(value, "^" + prefix + "_[A-Za-z0-9_-]{1,100}\\z", RegexOptions.CultureInvariant))
            throw Invalid("A valid " + prefix + " identifier is required.");
    }
    private static void ValidateSnapshot(HoldSnapshot hold)
    {
        if (hold.EventId is null || !Regex.IsMatch(hold.EventId, "^evt_[A-Za-z0-9_-]{1,100}\\z") ||
            hold.TotalPrice < 0 || hold.SeatIds is not { Length: >= 1 and <= 4 } ||
            hold.SeatIds.Any(s => s is null || !Regex.IsMatch(s, "^[A-Za-z0-9_-]{1,64}\\z")) ||
            hold.SeatIds.Distinct(StringComparer.Ordinal).Count() != hold.SeatIds.Length)
            throw new OrderException(502, "INVALID_SEAT_RESPONSE", "Seat returned an invalid hold.");
    }
    public static OrderException Invalid(string message) => new(400, "INVALID_REQUEST", message);
}
