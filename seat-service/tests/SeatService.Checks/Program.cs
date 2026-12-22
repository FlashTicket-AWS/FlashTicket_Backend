using SeatService.Core;

var failures = 0;
await Check("100 concurrent buyers: exactly one winner", async () =>
{
    var store = NewStore();
    var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
    {
        try { store.CreateHold("evt_01", $"buyer_{i}", ["A01"]); return true; }
        catch (SeatException ex) when (ex.Code == "SEAT_NOT_AVAILABLE") { return false; }
    })));
    Assert(results.Count(won => won) == 1, "Expected exactly one winner.");
});
await Check("multi-seat hold is all-or-nothing", () =>
{
    var store = NewStore();
    store.CreateHold("evt_01", "a", ["A02"]);
    Expect("SEAT_NOT_AVAILABLE", () => store.CreateHold("evt_01", "b", ["A01", "A02"]));
    Assert(store.GetSeats("evt_01").Single(s => s.SeatId == "A01").Status == "AVAILABLE", "Partial hold detected.");
    return Task.CompletedTask;
});
await Check("concurrent requests cannot exceed four seats per user", async () =>
{
    var store = NewStore();
    var results = await Task.WhenAll(Enumerable.Range(1, 20).Select(i => Task.Run(() =>
    {
        try { store.CreateHold("evt_01", "same-user", [$"A{i:00}"]); return true; }
        catch (SeatException ex) when (ex.Code == "SEAT_LIMIT_EXCEEDED") { return false; }
    })));
    Assert(results.Count(won => won) == 4, "User exceeded or failed to reach four seats.");
});
await Check("invalid selections do not mutate seats", () =>
{
    var store = NewStore();
    foreach (var selection in new string[]?[] { null, [], ["A01", "A01"], [""], ["A01", "A02", "A03", "A04", "A05"] })
        Expect("INVALID_SEATS", () => store.CreateHold("evt_01", "a", selection));
    Expect("SEAT_NOT_FOUND", () => store.CreateHold("evt_01", "a", ["A01", "missing"]));
    Assert(store.GetSeats("evt_01").All(s => s.Status == "AVAILABLE"), "Validation mutated inventory.");
    return Task.CompletedTask;
});
await Check("another buyer cannot inspect or release a hold", () =>
{
    var store = NewStore();
    var hold = store.CreateHold("evt_01", "owner", ["A01"]);
    Expect("HOLD_NOT_FOUND", () => store.GetHold(hold.HoldId, "other"));
    Expect("HOLD_NOT_FOUND", () => store.ReleaseHold(hold.HoldId, "other"));
    Expect("UNAUTHORIZED", () => store.CreateHold("evt_01", "", ["A02"]));
    Assert(store.GetSeats("evt_01")[0].Status == "HELD", "Unauthorized release succeeded.");
    return Task.CompletedTask;
});
await Check("expiry occurs at ten minutes; stale release cannot affect a new hold", () =>
{
    var clock = new TestClock();
    var store = new SeatStore(clock);
    var hold = store.CreateHold("evt_01", "a", ["A01", "A02", "A03", "A04"]);
    clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
    Assert(store.ExpireDueHolds() == 0, "Hold expired early.");
    clock.Advance(TimeSpan.FromTicks(1));
    Assert(store.ExpireDueHolds() == 1, "Hold failed to expire at boundary.");
    Assert(store.GetHold(hold.HoldId, "a").Status == "EXPIRED", "Missing expired status.");
    var newHold = store.CreateHold("evt_01", "a", ["A01"]);
    store.ReleaseHold(hold.HoldId, "a");
    Assert(store.GetSeats("evt_01")[0].Status == "HELD", "Stale release affected new hold.");
    Assert(store.GetHold(newHold.HoldId, "a").Status == "HELD", "New hold was changed.");
    return Task.CompletedTask;
});
await Check("release is idempotent and restores the user quota", () =>
{
    var store = NewStore();
    var hold = store.CreateHold("evt_01", "a", ["A01", "A02", "A03", "A04"]);
    Assert(hold.TotalPrice == 1_000_000, "Price must come from server inventory.");
    hold.SeatIds[0] = "mutated";
    Assert(store.GetHold(hold.HoldId, "a").SeatIds[0] == "A01", "Caller mutated store data.");
    store.ReleaseHold(hold.HoldId, "a");
    store.ReleaseHold(hold.HoldId, "a");
    Assert(store.GetSeats("evt_01")[0].Revision == 2, "Duplicate release changed revision.");
    store.CreateHold("evt_01", "a", ["A01", "A02", "A03", "A04"]);
    return Task.CompletedTask;
});
Console.WriteLine(failures == 0 ? "All 7 checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

async Task Check(string name, Func<Task> run)
{
    try { await run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {name}: {ex.Message}"); }
}
static SeatStore NewStore() => new(new TestClock());
static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
static void Expect(string code, Action run)
{
    try { run(); }
    catch (SeatException ex) when (ex.Code == code) { return; }
    throw new Exception($"Expected {code}.");
}
sealed class TestClock : TimeProvider
{
    private DateTimeOffset now = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan duration) => now += duration;
}
