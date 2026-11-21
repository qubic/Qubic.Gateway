using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.WebSim;

/// <summary>Used when no hot-wallet seed is configured: reads work, sends are disabled.</summary>
public sealed class DisabledSigner : ISigner
{
    public QubicIdentity SourceIdentity => default;
    public Task<SignedTx> SignTransferAsync(QubicIdentity d, long a, uint t, CancellationToken ct)
        => throw new InvalidOperationException("No hot-wallet seed configured (set QG_HOT_SEED).");
}
