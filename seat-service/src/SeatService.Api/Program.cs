using System.Net;
using SeatService.Core;

var builder = WebApplication.CreateBuilder(args);
if (!builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Local prototype: set ASPNETCORE_ENVIRONMENT=Development. Do not deploy this adapter.");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SeatStore>();
builder.Services.AddHostedService<HoldExpiryWorker>();
var app = builder.Build();

app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    if (remote is null || !IPAddress.IsLoopback(remote))
    {
        context.Response.StatusCode = 403;
        await context.Response.WriteAsJsonAsync(new { error = new { code = "LOCAL_ONLY", message = "Loopback clients only." } });
        return;
    }
    try { await next(context); }
    catch (SeatException ex)
    {
        context.Response.StatusCode = ex.StatusCode;
        await context.Response.WriteAsJsonAsync(new { error = new { code = ex.Code, message = ex.Message } });
    }
    catch (BadHttpRequestException)
    {
        context.Response.StatusCode = 400;
        await context.Response.WriteAsJsonAsync(new { error = new { code = "INVALID_REQUEST", message = "Invalid JSON request." } });
    }
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", storage = "in-memory", auth = "local-test-header" }));
app.MapGet("/events", (SeatStore store) => Results.Ok(new { events = store.ListEvents() }));
app.MapGet("/events/{eventId}", (string eventId, SeatStore store) => Results.Ok(store.GetEvent(eventId)));
app.MapGet("/events/{eventId}/seats", (string eventId, SeatStore store) => Results.Ok(new { eventId, seats = store.GetSeats(eventId) }));
app.MapPost("/events/{eventId}/holds", (string eventId, CreateHoldRequest request, HttpContext context, SeatStore store) =>
{
    var hold = store.CreateHold(eventId, LocalUser(context), request.SeatIds);
    return Results.Created($"/holds/{hold.HoldId}", hold);
});
app.MapGet("/holds/{holdId}", (string holdId, HttpContext context, SeatStore store) =>
    Results.Ok(store.GetHold(holdId, LocalUser(context))));
app.MapDelete("/holds/{holdId}", (string holdId, HttpContext context, SeatStore store) =>
{
    store.ReleaseHold(holdId, LocalUser(context));
    return Results.NoContent();
});
app.Run();

static string LocalUser(HttpContext context)
{
    var user = context.Request.Headers["X-User-Id"];
    if (user.Count != 1 || string.IsNullOrWhiteSpace(user[0]) || user[0]!.Length > 128)
        throw new SeatException(401, "UNAUTHORIZED", "Supply one X-User-Id header for local testing.");
    return user[0]!;
}

public sealed record CreateHoldRequest(string[]? SeatIds);

public sealed class HoldExpiryWorker(SeatStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken)) store.ExpireDueHolds();
    }
}
