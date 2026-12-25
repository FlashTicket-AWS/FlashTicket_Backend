using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OrderService.Lambda;

// No in-memory fallback. The buyer's token is delegated only to the configured Seat HTTPS endpoint.
public sealed class SeatClient : ISeatClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http;
    private readonly Uri baseUri;
    public SeatClient(HttpClient http, string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Seat API must be a fixed HTTPS base URL.");
        this.http = http; baseUri = uri;
    }
    public async Task<HoldSnapshot> GetHold(string holdId, string authorization, CancellationToken cancellationToken = default)
    {
        Orders.ValidateId(holdId, "hold");
        if (!AuthenticationHeaderValue.TryParse(authorization, out var auth) ||
            !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
            throw new OrderException(401, "UNAUTHORIZED", "A bearer token is required.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "holds/" + Uri.EscapeDataString(holdId)));
        request.Headers.Authorization = auth;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new OrderException(404, "HOLD_NOT_FOUND", "Hold not found.");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new OrderException(503, "SEAT_AUTH_UNAVAILABLE", "Seat authentication could not be completed.");
            if (!response.IsSuccessStatusCode)
                throw new OrderException(503, "SEAT_UNAVAILABLE", "Seat is unavailable. Retry later.");
            // Bound a streamed response as well as Content-Length; never echo the upstream body/token.
            if (response.Content.Headers.ContentLength > 16384) throw new JsonException();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[2048];
            int count;
            while ((count = await stream.ReadAsync(chunk, timeout.Token)) != 0)
            {
                if (buffer.Length + count > 16384) throw new JsonException();
                buffer.Write(chunk, 0, count);
            }
            return JsonSerializer.Deserialize<HoldSnapshot>(buffer.ToArray(), Json) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new OrderException(503, "SEAT_UNAVAILABLE", "Seat is unavailable. Retry later.");
        }
        catch (JsonException)
        {
            throw new OrderException(502, "INVALID_SEAT_RESPONSE", "Seat returned an invalid hold.");
        }
    }
}
