namespace Qubic.Gateway.Core;

/// <summary>The two signing roles the seedless signer exposes.</summary>
public enum SignRole { Hot, Deposit }

/// <summary>Result of the signer's authorization policy: allow, or deny with a reason.</summary>
public sealed record SignAuthorization(bool Allowed, string? Denial)
{
    public static readonly SignAuthorization Allow = new(true, null);
    public static SignAuthorization Deny(string reason) => new(false, reason);
}

/// <summary>
/// Authorization policy for the seedless signer, kept as PURE logic so its invariants are
/// unit-tested independently of the minimal-API host. The signer holds every seed, so a
/// leaked signer key (or a compromised gateway, which must know that key) has to be bounded
/// by WHAT can be signed, not only by WHO may call:
///   * a deposit-address sweep may ONLY move funds to the hot wallet — that is the sole
///     legitimate shape of a sweep, so a stolen key cannot redirect any user's deposit to an
///     attacker-controlled identity;
///   * an optional per-signature amount ceiling caps the drain a single request can cause.
/// These shrink the blast radius; they do not remove the intrinsic "key-holder can sign"
/// property of a hot signer — see the security notes for the operational controls (minimise
/// hot balance, monitor outflows, HSM/threshold for larger operations).
/// </summary>
public static class SignAuthorizationPolicy
{
    /// <param name="role">The signing role being exercised.</param>
    /// <param name="hotIdentity">The hot-wallet identity (the only legal sweep destination).</param>
    /// <param name="destination">The requested transfer destination.</param>
    /// <param name="amount">The requested transfer amount.</param>
    /// <param name="maxAmount">Per-signature ceiling; <c>0</c> (or less) disables the ceiling.</param>
    public static SignAuthorization Authorize(SignRole role, string hotIdentity, string destination, long amount, long maxAmount)
    {
        if (amount <= 0) return SignAuthorization.Deny("amount must be positive");

        // Hard absurd-amount ceiling (independent of the operator's optional per-signature cap):
        // nothing legitimate exceeds the Qubic supply, so reject e.g. long.MaxValue before signing —
        // an integration bug or a misused key cannot produce a nonsensical transfer. See SEC-017.
        if (amount > InputLimits.MaxAmount)
            return SignAuthorization.Deny($"amount {amount} exceeds the maximum allowed ({InputLimits.MaxAmount})");

        // A sweep (deposit role) only ever consolidates a user's deposit address INTO the hot
        // wallet. Refuse any other destination, so a compromised signer key cannot sweep user
        // deposits anywhere else.
        if (role == SignRole.Deposit && !string.Equals(destination, hotIdentity, StringComparison.Ordinal))
            return SignAuthorization.Deny("deposit-role transfers may only target the hot-wallet identity");

        if (maxAmount > 0 && amount > maxAmount)
            return SignAuthorization.Deny($"amount {amount} exceeds the per-signature ceiling of {maxAmount}");

        return SignAuthorization.Allow;
    }
}
