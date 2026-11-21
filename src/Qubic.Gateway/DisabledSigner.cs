using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.Host;

/// <summary>Registered when no hot-wallet seed is configured: reads work, withdrawals 503.</summary>
public sealed class DisabledSigner : ISigner
{
    public QubicIdentity SourceIdentity => default;
    public Task<SignedTx> SignTransferAsync(QubicIdentity d, long a, uint t, CancellationToken ct)
        => throw new InvalidOperationException("No signer configured (set QG_HOT_SEED) — withdrawals are disabled.");
}
