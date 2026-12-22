using System.Text;
using Qubic.Core;
using Qubic.Core.Entities;
using Qubic.Crypto;

namespace Qubic.Gateway.Core;

/// <summary>
/// A user's deposit identity. <see cref="Seed"/> is the controlling seed when
/// derivation happens locally (used for sweeping); it is empty when the address
/// came from a remote signer (seedless gateway), in which case sweeps are signed
/// remotely.
/// </summary>
public sealed record DepositAddress(string UserId, string Seed, QubicIdentity Identity)
{
    /// <summary>True when this address carries its controlling seed (local derivation). False for a
    /// remote/seedless provider — part of the provider contract, so an integrator building against
    /// the library can branch signing on it even though the reference host uses the signer factory.</summary>
    public bool HasSeed => !string.IsNullOrEmpty(Seed);
}

/// <summary>Supplies per-user deposit addresses — locally from a master secret, or from a remote signer.</summary>
public interface IDepositAddressProvider
{
    /// <summary>True if addresses carry their controlling seed (local); false for remote (seedless).</summary>
    bool HasSeeds { get; }
    Task<DepositAddress> DeriveAsync(string userId, CancellationToken ct);
}

/// <summary>
/// Qubic has no BIP32/HD derivation: an identity is controlled by a 55-letter
/// seed. So per-user deposit addresses are generated DETERMINISTICALLY from a
/// single master secret: seed = map(K12(master || userId)) into the seed
/// alphabet. This means the full set of deposit seeds can always be
/// reconstructed from the master secret alone — nothing extra to back up — yet
/// each is independent. Keep the master secret in a vault/KMS in production.
/// </summary>
public sealed class DepositAddressManager : IDepositAddressProvider
{
    private static readonly string Alphabet = QubicSeed.Alphabet; // 26 lowercase letters
    private readonly byte[] _master;
    private readonly IQubicCrypt _crypt = new QubicCrypt();

    public bool HasSeeds => true;

    public DepositAddressManager(string masterSecret)
    {
        if (string.IsNullOrWhiteSpace(masterSecret) || masterSecret.Length < 16)
            throw new ArgumentException("Master deposit secret must be at least 16 characters of high entropy.");
        _master = Encoding.UTF8.GetBytes(masterSecret);
    }

    public Task<DepositAddress> DeriveAsync(string userId, CancellationToken ct) => Task.FromResult(Derive(userId));

    public DepositAddress Derive(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("userId required.");
        var material = new byte[_master.Length + 1 + Encoding.UTF8.GetByteCount(userId)];
        Buffer.BlockCopy(_master, 0, material, 0, _master.Length);
        material[_master.Length] = 0x1f; // domain separator
        Encoding.UTF8.GetBytes(userId, 0, userId.Length, material, _master.Length + 1);

        // 55 bytes of K12 output → one seed letter each (uniform enough for key material).
        var digest = _crypt.KangarooTwelve(material, 55, null);
        var sb = new StringBuilder(55);
        for (int i = 0; i < 55; i++) sb.Append(Alphabet[digest[i] % Alphabet.Length]);
        var seed = sb.ToString();

        if (!QubicSeed.IsValid(seed)) throw new InvalidOperationException("Derived seed failed validation.");
        return new DepositAddress(userId, seed, QubicIdentity.FromSeed(seed));
    }
}
