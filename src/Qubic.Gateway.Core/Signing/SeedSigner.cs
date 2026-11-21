using Qubic.Core;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Simplest signer: holds the hot-wallet seed in process and signs locally via
/// Qubic.Core's <see cref="TransactionBuilder"/>. Fine for the demo and small
/// operators; swap for a remote/HSM <see cref="ISigner"/> in production.
/// </summary>
public sealed class SeedSigner : ISigner
{
    private readonly string _seed;
    private readonly TransactionBuilder _builder = new();

    public QubicIdentity SourceIdentity { get; }

    public SeedSigner(string seed)
    {
        if (!QubicSeed.IsValid(seed)) throw new ArgumentException("Invalid Qubic seed (expected 55 lowercase letters).");
        _seed = seed;
        SourceIdentity = QubicIdentity.FromSeed(seed);
    }

    public Task<SignedTx> SignTransferAsync(QubicIdentity destination, long amount, uint tick, CancellationToken ct)
    {
        var tx = _builder.CreateTransfer(SourceIdentity, destination, amount, tick);
        _builder.Sign(tx, _seed);   // sets Signature + TransactionHash in place
        return Task.FromResult(new SignedTx(tx.TransactionHash!, tx.GetRawBytes(), tx));
    }
}
