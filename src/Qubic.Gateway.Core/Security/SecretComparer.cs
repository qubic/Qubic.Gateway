using System.Security.Cryptography;
using System.Text;

namespace Qubic.Gateway.Core;

/// <summary>
/// Constant-time comparison for bearer secrets (the API key and the signer key).
///
/// An ordinary string <c>==</c>/<c>!=</c> short-circuits on the first differing byte, so the
/// time it takes to reject a wrong key leaks, byte by byte, how much of a guess was correct —
/// a remote attacker can in principle recover the key over many timed probes. Both compared
/// values are hashed to a fixed 32-byte digest first, then compared with
/// <see cref="CryptographicOperations.FixedTimeEquals"/>, so neither the content nor the
/// LENGTH of the secret influences the comparison time. (Hashing both sides is the standard
/// way to avoid <c>FixedTimeEquals</c>'s own early-out on unequal input lengths.)
/// </summary>
public static class SecretComparer
{
    /// <summary>True iff <paramref name="provided"/> equals <paramref name="expected"/>, in time independent of their values.</summary>
    public static bool Equals(string? provided, string? expected)
    {
        Span<byte> a = stackalloc byte[32];
        Span<byte> b = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(provided ?? string.Empty), a);
        SHA256.HashData(Encoding.UTF8.GetBytes(expected ?? string.Empty), b);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
