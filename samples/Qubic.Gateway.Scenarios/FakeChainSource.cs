using System.Collections.Concurrent;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.Scenarios;

/// <summary>
/// A fully controllable <see cref="IChainSource"/> used to demonstrate the
/// verifier and resend logic deterministically (lag it, skew its balance, or
/// script when a broadcast tx becomes visible). Stands in for a second real
/// source; a real Bob node behaves identically through the same interface.
/// </summary>
public sealed class FakeChainSource : IChainSource
{
    public FakeChainSource(SourceKind kind, string? name = null) { Kind = kind; Name = name ?? $"{kind}(sim)"; }
    public SourceKind Kind { get; }
    public string Name { get; }

    public volatile bool Live = true;
    private long _tick;
    public uint Tick { get => (uint)Interlocked.Read(ref _tick); set => Interlocked.Exchange(ref _tick, value); }
    public ushort Epoch = 240;
    public long Balance;

    private readonly ConcurrentDictionary<string, TxState> _tx = new();
    public readonly List<SignedTx> Broadcasts = new();

    public void SetTx(string hash, TxState state) => _tx[hash] = state;

    public Task<TickReading> GetTickAsync(CancellationToken ct)
        => Task.FromResult(new TickReading(Kind, Name, Tick, Epoch, Live, Live ? null : "offline"));

    public Task<uint?> GetIndexedTickAsync(CancellationToken ct)
        => Task.FromResult(Live ? (uint?)Tick : null);

    public Task<BalanceReading> GetBalanceAsync(QubicIdentity id, CancellationToken ct)
        => Task.FromResult(new BalanceReading(Kind, Name, Balance, 0, 0, Live, Live ? null : "offline"));

    public Task<TxStatusReading> GetTxStatusAsync(string hash, CancellationToken ct)
    {
        if (!Live) return Task.FromResult(new TxStatusReading(Kind, Name, TxState.Pending, null, null, false, "offline"));
        var state = _tx.TryGetValue(hash, out var s) ? s : TxState.Pending; // Pending = not seen
        bool? flew = state == TxState.Confirmed ? true : state == TxState.Failed ? false : null;
        return Task.FromResult(new TxStatusReading(Kind, Name, state, flew, state == TxState.Pending ? null : Tick, true));
    }

    public Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity id, uint from, uint to, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<IncomingTransfer>>(Array.Empty<IncomingTransfer>());

    public Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct)
    {
        lock (Broadcasts) Broadcasts.Add(signed);
        return Task.FromResult(signed.Hash);
    }
}
