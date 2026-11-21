using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.WebSim;

/// <summary>
/// Wraps a real <see cref="IChainSource"/> so the simulator can inject faults:
/// take it offline, or make it lag the head by N ticks. This is how the UI
/// demonstrates the multi-source safety property — lag one Bob and watch the
/// 2-of-3 policy degrade and refuse credits.
/// </summary>
public sealed class ControllableSource : IChainSource
{
    private readonly IChainSource _inner;
    public bool Offline { get; set; }
    public int TickLag { get; set; }

    public ControllableSource(IChainSource inner) { _inner = inner; Name = inner.Name; }

    public SourceKind Kind => _inner.Kind;
    public string Name { get; }

    public async Task<TickReading> GetTickAsync(CancellationToken ct)
    {
        if (Offline) return new TickReading(Kind, Name, 0, 0, Live: false, "simulated offline");
        var r = await _inner.GetTickAsync(ct);
        if (r.Live && TickLag > 0 && r.Tick > (uint)TickLag) return r with { Tick = r.Tick - (uint)TickLag };
        return r;
    }

    public async Task<uint?> GetIndexedTickAsync(CancellationToken ct)
    {
        if (Offline) return null;
        var ix = await _inner.GetIndexedTickAsync(ct);
        if (ix is uint v && TickLag > 0 && v > (uint)TickLag) return v - (uint)TickLag; // index lags with the simulated tick lag
        return ix;
    }

    public async Task<BalanceReading> GetBalanceAsync(QubicIdentity id, CancellationToken ct)
        => Offline ? new BalanceReading(Kind, Name, 0, 0, 0, Live: false, "simulated offline")
                   : await _inner.GetBalanceAsync(id, ct);

    public async Task<TxStatusReading> GetTxStatusAsync(string hash, CancellationToken ct)
        => Offline ? new TxStatusReading(Kind, Name, TxState.Pending, null, null, Live: false, "simulated offline")
                   : await _inner.GetTxStatusAsync(hash, ct);

    public async Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity id, uint from, uint to, CancellationToken ct)
        => Offline ? Array.Empty<IncomingTransfer>() : await _inner.GetIncomingTransfersAsync(id, from, to, ct);

    public Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct)
        => Offline ? throw new InvalidOperationException($"{Name} is simulated offline") : _inner.BroadcastAsync(signed, ct);
}
