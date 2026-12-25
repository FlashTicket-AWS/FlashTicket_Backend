using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
namespace OrderService.Lambda;
public sealed record HoldSnapshot(string HoldId, string EventId, string UserId, string[] SeatIds,
    int TotalPrice, DateTimeOffset ExpiresAt, string Status, string? BoundOrderId = null);
public sealed record TicketView(string TicketId, string SeatId, string QrContent);
public sealed record OrderItem(string OrderId, string HoldId, string EventId, string UserId, string[] SeatIds,
    int TotalPrice, string Currency, string Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    // Verified Cognito email claim, used only as the ticket email recipient.
    [JsonIgnore] public string? Email { get; init; }
    // The Idempotency-Key that started payment; never returned to clients.
    [JsonIgnore] public string? PaymentKey { get; init; }
    public string? PaymentMethod { get; init; }
    public string? PaymentResult { get; init; }
    public string? FailureReason { get; init; }
    public string? RefundStatus { get; init; }
    public string? EmailStatus { get; init; }
    public DateTimeOffset? PaidAt { get; init; }
    public IReadOnlyList<TicketView>? Tickets { get; init; }
}
public sealed record OrderPage(IReadOnlyList<OrderItem> Orders, string? NextToken);
public sealed record CreateResult(OrderItem Order, bool Created);
public sealed record PayResult(OrderItem Order, bool Accepted);
public sealed class OrderException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}
public interface ISeatClient
{
    // Internal IAM-authorized Seat read; Seat itself enforces that userId owns the hold.
    Task<HoldSnapshot> GetHold(string holdId, string userId, CancellationToken cancellationToken = default);
}
public interface IPaymentWorkflow
{
    // Must be idempotent per orderId (Step Functions execution name = orderId).
    Task Start(string orderId);
}
public interface IOrderStore
{
    Task<OrderItem?> FindByHold(string holdId);
    Task<OrderItem?> Get(string orderId);
    Task<CreateResult> Create(OrderItem order);
    Task<OrderPage> List(string userId, int limit, string? nextToken);
    // Conditional PENDING -> PROCESSING; false when another request already changed the state.
    Task<bool> BeginPayment(string orderId, string userId, string idempotencyKey, string method, DateTimeOffset now);
}
public sealed class Orders(IOrderStore store, ISeatClient seats, TimeProvider clock, IPaymentWorkflow? payments = null)
{
    // Simulated payment provider tokens (project requirement: no real gateway).
    public static readonly string[] PaymentMethods = ["sim_ok", "sim_decline"];
    // Payment must finish binding before the hold deadline; keep a safety margin.
    private static readonly TimeSpan PaymentMargin = TimeSpan.FromSeconds(30);

    public async Task<CreateResult> Create(string holdId, string userId, string? email = null)
    {
        ValidateId(holdId, "hold");
        // A retained, transactionally written claim makes retries stable even if the hold has ended.
        var existing = await store.FindByHold(holdId);
        if (existing is not null) return new(Own(existing, userId), false);
        var hold = await seats.GetHold(holdId, userId);
        if (hold.UserId != userId || hold.HoldId != holdId)
            throw new OrderException(404, "HOLD_NOT_FOUND", "Hold not found.");
        if (hold.Status != "HELD" || hold.ExpiresAt <= clock.GetUtcNow() || hold.BoundOrderId is not null)
            throw new OrderException(409, "HOLD_NOT_ACTIVE", "The hold is no longer active.");
        ValidateSnapshot(hold);
        var order = new OrderItem("ord_" + Guid.NewGuid().ToString("N"), hold.HoldId, hold.EventId, userId,
            hold.SeatIds.Order(StringComparer.Ordinal).ToArray(), hold.TotalPrice, "VND", "PENDING",
            clock.GetUtcNow(), hold.ExpiresAt) { Email = ValidEmail(email) };
        var result = await store.Create(order);
        return result with { Order = Own(result.Order, userId) };
    }

    public async Task<PayResult> Pay(string orderId, string userId, string? idempotencyKey, string? method)
    {
        ValidateId(orderId, "ord");
        if (idempotencyKey is null || !Regex.IsMatch(idempotencyKey, "^[A-Za-z0-9_-]{8,128}\\z", RegexOptions.CultureInvariant))
            throw new OrderException(400, "IDEMPOTENCY_KEY_REQUIRED", "Send an Idempotency-Key header of 8-128 letters, digits, '-' or '_'.");
        if (method is null || !PaymentMethods.Contains(method, StringComparer.Ordinal))
            throw new OrderException(400, "INVALID_PAYMENT_METHOD", "paymentMethod must be sim_ok or sim_decline.");
        if (payments is null) throw new OrderException(503, "PAYMENT_UNAVAILABLE", "Payment workflow is not configured.");
        var order = Own(await store.Get(orderId), userId);
        if (order.Status == "PENDING")
        {
            if (order.ExpiresAt <= clock.GetUtcNow() + PaymentMargin)
                throw new OrderException(409, "HOLD_NOT_ACTIVE", "The hold expires too soon to pay. Hold the seats again.");
            await store.BeginPayment(orderId, userId, idempotencyKey, method, clock.GetUtcNow());
            order = Own(await store.Get(orderId), userId);
        }
        if (order.Status == "PENDING") throw new OrderException(503, "ORDER_BUSY", "Retry with the same Idempotency-Key.");
        if (order.Status == "EXPIRED") throw new OrderException(409, "ORDER_EXPIRED", "The hold for this order has expired.");
        if (order.PaymentKey != idempotencyKey)
            throw new OrderException(409, "PAYMENT_ALREADY_SUBMITTED", "A different payment request already exists for this order.");
        if (order.PaymentMethod != method)
            throw new OrderException(422, "IDEMPOTENCY_KEY_REUSED", "This Idempotency-Key was used with a different payload.");
        // Re-issuing Start is safe: a crash between the state change and Start is recovered by the client retry.
        if (order.Status == "PROCESSING") await payments.Start(orderId);
        return new(order, order.Status == "PROCESSING");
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
    private static string? ValidEmail(string? email) =>
        email is { Length: > 3 and <= 254 } && Regex.IsMatch(email, "^[^@\\s]+@[^@\\s]+\\.[^@\\s]+\\z", RegexOptions.CultureInvariant) ? email : null;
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
