namespace Qubic.Gateway.Core;

/// <summary>
/// Bounds on caller-supplied request fields, kept as PURE logic so both the gateway and the
/// signer enforce the SAME limits and so they are unit-tested independently of the host.
///
/// Without these, one authenticated request can carry a multi-megabyte <c>userId</c> (K12-hashed
/// and written into a SQLite row) or an absurd <c>amount</c> (<c>long.MaxValue</c>, far beyond the
/// Qubic supply) that the signer would still sign and the gateway broadcast. The caps turn a
/// leaked key into a bounded nuisance instead of a cheap resource-exhaustion / junk-tx amplifier.
/// </summary>
public static class InputLimits
{
    /// <summary>Max length of a caller <c>userId</c> (deposit-address / sweep key).</summary>
    public const int MaxUserIdLength = 128;
    /// <summary>Max length of a withdrawal idempotency key (also its SQLite primary key).</summary>
    public const int MaxIdempotencyKeyLength = 256;
    /// <summary>
    /// Hard sanity ceiling on any single transfer amount. Qubic's total supply is on the order
    /// of 10^15 QU, so nothing legitimate approaches this; it exists to reject obviously-absurd
    /// amounts (integration bugs, <c>long.MaxValue</c>) before they are signed/broadcast. This is
    /// distinct from the operator-tunable per-signature ceiling (QG_SIGN_MAX_AMOUNT).
    /// </summary>
    public const long MaxAmount = 1_000_000_000_000_000L;

    /// <summary>Null if valid; otherwise a 400-worthy reason.</summary>
    public static string? ValidateUserId(string? userId) => CheckString(userId, "userId", MaxUserIdLength);

    /// <summary>
    /// Null if valid; otherwise a 400-worthy reason. Beyond length, the key's CHARSET is
    /// restricted to ASCII letters/digits and <c>. _ : -</c> so it is safe to place verbatim in
    /// the <c>Location</c> header and as a single <c>GET /v1/withdrawals/{key}</c> path segment:
    /// a non-ASCII/control character otherwise made Kestrel throw on the response header AFTER the
    /// withdrawal had already been claimed and started (so the client saw 500 and retried while
    /// the payout proceeded), and a <c>/</c> made the GET lookup 404. Rejecting here means the
    /// 400 happens BEFORE the claim. The allowed set still covers UUIDs and typical invoice refs.
    /// </summary>
    public static string? ValidateIdempotencyKey(string? key)
    {
        if (CheckString(key, "idempotencyKey", MaxIdempotencyKeyLength) is { } err) return err;
        foreach (var ch in key!)
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or ':' or '-'))
                return "idempotencyKey may contain only ASCII letters, digits, and . _ : -";
        return null;
    }

    /// <summary>Null if valid; otherwise a 400-worthy reason. Enforces positivity and the absurd-amount ceiling.</summary>
    public static string? ValidateAmount(long amount) =>
        amount <= 0 ? "amount must be positive"
        : amount > MaxAmount ? $"amount {amount} exceeds the maximum allowed ({MaxAmount})"
        : null;

    private static string? CheckString(string? value, string name, int max) =>
        string.IsNullOrWhiteSpace(value) ? $"{name} required"
        : value.Length > max ? $"{name} must be at most {max} characters"
        : null;
}
