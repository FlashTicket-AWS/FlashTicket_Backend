using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.StepFunctions;
using Amazon.StepFunctions.Model;

namespace OrderService.Lambda;

// Internal Seat contract: Order calls Seat's get-hold Express workflow with its own IAM role.
// No buyer token is forwarded and Order never reads Seat tables. Seat checks hold ownership.
public sealed class SeatClient(IAmazonStepFunctions stepFunctions, string getHoldStateMachineArn)
    : ISeatClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<HoldSnapshot> GetHold(
        string holdId,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        Orders.ValidateId(holdId, "hold");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        StartSyncExecutionResponse response;
        try
        {
            response = await stepFunctions.StartSyncExecutionAsync(
                new StartSyncExecutionRequest
                {
                    StateMachineArn = getHoldStateMachineArn,
                    Input = JsonSerializer.Serialize(new { holdId, userId }, Json),
                },
                timeout.Token
            );
        }
        catch (Exception ex)
            when (ex
                    is AmazonStepFunctionsException
                        or OperationCanceledException
                        or HttpRequestException
            )
        {
            throw new OrderException(503, "SEAT_UNAVAILABLE", "Seat is unavailable. Retry later.");
        }
        if (
            response.Status != SyncExecutionStatus.SUCCEEDED
            || string.IsNullOrEmpty(response.Output)
            || response.Output.Length > 16384
        )
            throw new OrderException(503, "SEAT_UNAVAILABLE", "Seat is unavailable. Retry later.");
        SeatHoldResult? result;
        try
        {
            result = JsonSerializer.Deserialize<SeatHoldResult>(response.Output, Json);
        }
        catch (JsonException)
        {
            throw new OrderException(
                502,
                "INVALID_SEAT_RESPONSE",
                "Seat returned an invalid hold."
            );
        }
        if (result is not { Found: true })
            throw new OrderException(404, "HOLD_NOT_FOUND", "Hold not found.");
        var hold =
            result.Hold
            ?? throw new OrderException(
                502,
                "INVALID_SEAT_RESPONSE",
                "Seat returned an invalid hold."
            );
        return new(
            hold.HoldId ?? "",
            hold.EventId ?? "",
            hold.UserId ?? "",
            hold.SeatIds ?? [],
            hold.TotalPrice,
            DateTimeOffset.FromUnixTimeSeconds(hold.ExpiresAt),
            hold.Status ?? "",
            hold.BoundOrderId
        );
    }

    private sealed record SeatHoldResult(bool Found, SeatHold? Hold);

    private sealed record SeatHold(
        string? HoldId,
        string? EventId,
        string? UserId,
        string[]? SeatIds,
        int TotalPrice,
        long ExpiresAt,
        string? Status,
        [property: JsonPropertyName("boundOrderId")] string? BoundOrderId
    );
}

public sealed class PaymentWorkflow(
    IAmazonStepFunctions stepFunctions,
    string paymentStateMachineArn
) : IPaymentWorkflow
{
    public async Task Start(string orderId)
    {
        Orders.ValidateId(orderId, "ord");
        try
        {
            // Same name + same input returns success for a running execution;
            // a finished execution with this name means payment was already processed.
            await stepFunctions.StartExecutionAsync(
                new StartExecutionRequest
                {
                    StateMachineArn = paymentStateMachineArn,
                    Name = orderId,
                    Input = JsonSerializer.Serialize(new { orderId }),
                }
            );
        }
        catch (ExecutionAlreadyExistsException) { }
        catch (AmazonStepFunctionsException)
        {
            throw new OrderException(
                503,
                "PAYMENT_UNAVAILABLE",
                "Payment could not be started. Retry with the same Idempotency-Key."
            );
        }
    }
}
