using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// A signed transaction ready to broadcast. <see cref="Raw"/> is always present and is what
/// every broadcast path sends — Bob and RPC alike broadcast the raw wire bytes. <see cref="Tx"/>
/// is the typed transaction when it was signed locally, or null for a remote/HSM signer that
/// returns only the wire bytes. It is retained so a caller can inspect the typed form (e.g. to
/// verify <see cref="Raw"/> equals the signed transaction's wire bytes), NOT for broadcasting.
/// </summary>
public sealed record SignedTx(string Hash, byte[] Raw, QubicTransaction? Tx);

/// <summary>
/// Abstracts custody of a signing key. The demo ships <see cref="SeedSigner"/>
/// (holds a seed in-process); a seedless gateway implements this against a
/// remote/HSM signer so the gateway never sees the private seed.
/// </summary>
public interface ISigner
{
    /// <summary>The identity transactions are sent from.</summary>
    QubicIdentity SourceIdentity { get; }

    /// <summary>Build and sign a QU transfer targeting <paramref name="tick"/>.</summary>
    Task<SignedTx> SignTransferAsync(QubicIdentity destination, long amount, uint tick, CancellationToken ct);
}
