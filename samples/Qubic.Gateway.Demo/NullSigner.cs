using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.Demo;

/// <summary>Used for read-only commands when no hot-wallet seed is configured.</summary>
public sealed class NullSigner : ISigner
{
    public QubicIdentity SourceIdentity => default;
    public Task<SignedTx> SignTransferAsync(QubicIdentity destination, long amount, uint tick, CancellationToken ct)
        => throw new InvalidOperationException("No hot-wallet seed configured (set QG_HOT_SEED) — signing/withdrawals are unavailable.");
}
