using System.Security.Cryptography;
using System.Text;

namespace Qubic.Gateway.Host;

/// <summary>
/// Delivers a single, already-built-and-persisted gateway event to the
/// integrator's webhook URL. The body is signed (HMAC-SHA256 over the raw bytes,
/// in the <c>X-Qubic-Signature</c> header) so the receiver can verify
/// authenticity. This makes ONE attempt and reports success/failure — retries,
/// backoff and durability are owned by <see cref="WebhookOutboxPump"/>, which
/// reads from the transactional outbox. Webhooks carry a stable event id and
/// should be treated idempotently by the receiver.
/// </summary>
public sealed class WebhookDispatcher
{
    private readonly HttpClient _http;
    private readonly string? _url;
    private readonly byte[] _secret;
    private readonly ILogger<WebhookDispatcher> _log;

    public WebhookDispatcher(IHttpClientFactory httpFactory, IConfiguration cfg, ILogger<WebhookDispatcher> log)
    {
        _http = httpFactory.CreateClient("webhook");
        _url = cfg["QG_WEBHOOK_URL"];
        _secret = Encoding.UTF8.GetBytes(cfg["QG_WEBHOOK_SECRET"] ?? "");
        _log = log;
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_url);

    /// <summary>One delivery attempt of a pre-serialized event body. Returns true on a 2xx.</summary>
    public async Task<bool> TryDeliverAsync(string eventType, string eventId, string body, CancellationToken ct = default)
    {
        if (!Enabled) return false;
        var sig = Convert.ToHexString(new HMACSHA256(_secret).ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _url);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            req.Headers.Add("X-Qubic-Signature", sig);
            req.Headers.Add("X-Qubic-Event", eventType);
            req.Headers.Add("X-Qubic-Event-Id", eventId);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                _log.LogInformation("Webhook DELIVERED {Type} id={Id} status={Status}", eventType, eventId, (int)resp.StatusCode);
                return true;
            }
            _log.LogWarning("Webhook {Type} id={Id} rejected status={Status}", eventType, eventId, (int)resp.StatusCode);
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // An HttpClient REQUEST TIMEOUT surfaces as a TaskCanceledException whose
            // token is HttpClient's internal timeout, NOT our ct. That is a retryable
            // delivery failure, not shutdown — must NOT escape (the pump treats an
            // escaping OCE as shutdown and would stop delivering ALL future events).
            _log.LogWarning("Webhook {Type} id={Id} timed out; will retry next cycle", eventType, eventId);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Webhook {Type} id={Id} failed to send", eventType, eventId);
            return false;
        }
    }
}
