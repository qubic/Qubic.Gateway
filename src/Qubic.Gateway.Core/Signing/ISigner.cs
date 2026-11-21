using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// A signed transaction ready to broadcast. <see cref="Raw"/> is always present
/// (the signed wire bytes); <see cref="Tx"/> is the typed transaction when it
/// was signed locally (lets the RPC client broadcast it). A remote/HSM signer
/// returns only <see cref="Raw"/> — such a tx broadcasts via Bob, not RPC.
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
