namespace SeatService.Core;

public sealed record EventInfo(string EventId, string Name, DateTimeOffset StartsAt, string Venue);
public sealed record SeatView(string SeatId, int Price, string Status, long Revision);
public sealed record HoldView(string HoldId, string EventId, string UserId, string[] SeatIds,
    int TotalPrice, DateTimeOffset ExpiresAt, string Status);
public sealed class SeatException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

// Local adapter only. The gate protects all seats and holds in one process.
// AWS deployment must replace this with DynamoDB transactions/conditions.
public sealed class SeatStore(TimeProvider clock)
{
    private readonly object gate = new();
    private readonly Dictionary<string, EventInfo> events = new()
    {
        ["evt_01"] = new("evt_01", "FlashTicket Demo Concert",
            new DateTimeOffset(2027, 1, 19, 12, 0, 0, TimeSpan.Zero), "Ho Chi Minh City")
    };
    private readonly Dictionary<string, Dictionary<string, SeatView>> seats = new()
    {
        ["evt_01"] = Enumerable.Range(1, 20).ToDictionary(
            i => $"A{i:00}", i => new SeatView($"A{i:00}", 250_000, "AVAILABLE", 0))
    };
    private readonly Dictionary<string, HoldView> holds = new();

    public EventInfo[] ListEvents() => events.Values.OrderBy(e => e.EventId).ToArray();

    public EventInfo GetEvent(string eventId) => events.TryGetValue(eventId, out var item)
        ? item : throw new SeatException(404, "EVENT_NOT_FOUND", "Event not found.");

    public SeatView[] GetSeats(string eventId)
    {
        lock (gate)
        {
            GetEvent(eventId);
            ExpireDueHoldsLocked();
            return seats[eventId].Values.OrderBy(s => s.SeatId).ToArray();
        }
    }

    public HoldView CreateHold(string eventId, string userId, string[]? seatIds)
    {
        ValidateUser(userId);
        if (seatIds is null || seatIds.Length is < 1 or > 4 ||
            seatIds.Any(string.IsNullOrWhiteSpace) || seatIds.Distinct().Count() != seatIds.Length)
            throw new SeatException(400, "INVALID_SEATS", "Choose 1–4 distinct seat IDs.");

        lock (gate)
        {
            GetEvent(eventId);
            ExpireDueHoldsLocked();
            var map = seats[eventId];
            if (seatIds.Any(id => !map.ContainsKey(id)))
                throw new SeatException(404, "SEAT_NOT_FOUND", "Seat not found.");
            var reserved = holds.Values.Where(h => h.EventId == eventId && h.UserId == userId &&
                h.Status == "HELD").Sum(h => h.SeatIds.Length);
            if (reserved + seatIds.Length > 4)
                throw new SeatException(409, "SEAT_LIMIT_EXCEEDED", "Maximum 4 seats per user per event.");
            if (seatIds.Any(id => map[id].Status != "AVAILABLE"))
                throw new SeatException(409, "SEAT_NOT_AVAILABLE", "One or more seats are unavailable.");

            var hold = new HoldView($"hold_{Guid.NewGuid():N}", eventId, userId,
                seatIds.ToArray(), seatIds.Sum(id => map[id].Price),
                clock.GetUtcNow().AddMinutes(10), "HELD");
            holds.Add(hold.HoldId, hold);
            foreach (var id in seatIds)
                map[id] = map[id] with { Status = "HELD", Revision = map[id].Revision + 1 };
            return Copy(hold);
        }
    }

    public HoldView GetHold(string holdId, string userId)
    {
        ValidateUser(userId);
        lock (gate)
        {
            ExpireDueHoldsLocked();
            return Copy(FindOwnedHold(holdId, userId));
        }
    }

    public void ReleaseHold(string holdId, string userId)
    {
        ValidateUser(userId);
        lock (gate)
        {
            ExpireDueHoldsLocked();
            var hold = FindOwnedHold(holdId, userId);
            if (hold.Status == "HELD") ReleaseLocked(hold, "RELEASED");
        }
    }

    public int ExpireDueHolds()
    {
        lock (gate) return ExpireDueHoldsLocked();
    }

    private int ExpireDueHoldsLocked()
    {
        var now = clock.GetUtcNow();
        var expired = holds.Values.Where(h => h.Status == "HELD" && h.ExpiresAt <= now).ToArray();
        foreach (var hold in expired) ReleaseLocked(hold, "EXPIRED");
        return expired.Length;
    }

    private void ReleaseLocked(HoldView hold, string status)
    {
        holds[hold.HoldId] = hold with { Status = status };
        var map = seats[hold.EventId];
        foreach (var id in hold.SeatIds)
            map[id] = map[id] with { Status = "AVAILABLE", Revision = map[id].Revision + 1 };
    }

    private HoldView FindOwnedHold(string holdId, string userId) =>
        holds.TryGetValue(holdId, out var hold) && hold.UserId == userId
            ? hold : throw new SeatException(404, "HOLD_NOT_FOUND", "Hold not found.");

    private static HoldView Copy(HoldView hold) => hold with { SeatIds = hold.SeatIds.ToArray() };
    private static void ValidateUser(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new SeatException(401, "UNAUTHORIZED", "A local test user is required.");
    }
}
