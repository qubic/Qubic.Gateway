using System.Text;

namespace Qubic.Gateway.Core;

/// <summary>
/// Startup guard tying the webhook signing secret to the webhook URL.
///
/// Webhook events are signed with <c>HMAC-SHA256(body, QG_WEBHOOK_SECRET)</c> so the receiver
/// can verify authenticity. If a URL is configured but the secret is empty, the HMAC is keyed
/// with <c>""</c> — a value ANYONE can compute, so the signature proves nothing and a third
/// party can forge <c>deposit.credited</c> events the receiver will accept. Mirroring the
/// mandatory-<c>QG_API_KEY</c> guard, the gateway refuses to start in that state rather than
/// silently emitting forgeable-but-authentic-looking events.
/// </summary>
public static class WebhookSecretPolicy
{
    /// <summary>Minimum acceptable secret length in bytes.</summary>
    public const int MinSecretBytes = 16;

    /// <summary>
    /// Returns a refuse-to-start reason, or null when the configuration is safe (webhooks off,
    /// or a URL paired with an adequately long secret).
    /// </summary>
    public static string? Validate(string? webhookUrl, string? webhookSecret)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl)) return null; // webhooks disabled — nothing to sign

        var bytes = string.IsNullOrEmpty(webhookSecret) ? 0 : Encoding.UTF8.GetByteCount(webhookSecret);
        if (bytes == 0)
            return "QG_WEBHOOK_URL is set but QG_WEBHOOK_SECRET is empty: events would be signed with an " +
                   "empty, publicly-computable key, so receivers could not distinguish genuine events from forged ones. " +
                   $"Set QG_WEBHOOK_SECRET to at least {MinSecretBytes} bytes of high-entropy secret.";
        if (bytes < MinSecretBytes)
            return $"QG_WEBHOOK_SECRET is too short ({bytes} bytes); use at least {MinSecretBytes} bytes of high-entropy secret.";
        return null;
    }
}
