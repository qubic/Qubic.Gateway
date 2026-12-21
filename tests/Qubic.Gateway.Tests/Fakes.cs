using System.Collections.Concurrent;
using System.Text.Json;
using Qubic.Core;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.Tests;

/// <summary>Fully controllable chain source for deterministic tests.</summary>
public sealed class FakeSource : IChainSource
{
    public FakeSource(SourceKind kind, string? name = null) { Kind = kind; Name = name ?? $"{kind}(fake)"; }
    public SourceKind Kind { get; }
    public string Name { get; }

    public volatile bool Live = true;
    public volatile bool ThrowOnTransfers = false; // simulate a transfer-lookup outage
    private long _tick;
    public uint Tick { get => (uint)Interlocked.Read(ref _tick); set => Interlocked.Exchange(ref _tick, value); }
    /// <summary>Indexed/processed tick. Defaults to the sync tick; set lower to simulate the index lagging the sync head.</summary>
    public uint? IndexedTickOverride = null;
    public ushort Epoch = 1;
    public long Balance;

    private readonly ConcurrentDictionary<string, TxState> _tx = new();
    public readonly List<SignedTx> Broadcasts = new();
    public List<IncomingTransfer> Incoming = new();
    public Action<SignedTx>? OnBroadcast;
    public volatile bool ThrowOnBroadcast = false;   // simulate a node that times out / rejects the broadcast call
    public Action<SignedTx>? OnBroadcastAttempt;      // fires even when ThrowOnBroadcast (a node may accept before timing out)
    public TimeSpan BroadcastDelay = TimeSpan.Zero;   // simulate a slow/hung route (cancellable by the per-route timeout)

    public void SetTx(string hash, TxState state) => _tx[hash] = state;
    public void Advance(uint by) => Interlocked.Add(ref _tick, by);

    // --- test hooks for the robustness work (b1 coalescing / b2 cooldown) -----
    public int TickCalls;                       // underlying GetTickAsync invocations actually reached
    public volatile bool RateLimited = false;   // simulate HTTP 429: returns non-live with a "Too Many Requests" error
    public TimeSpan TickDelay = TimeSpan.Zero;  // slow the read, to exercise single-flight under concurrency

    public async Task<TickReading> GetTickAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref TickCalls);
        if (TickDelay > TimeSpan.Zero) await Task.Delay(TickDelay, ct).ConfigureAwait(false);
        if (RateLimited) return new TickReading(Kind, Name, 0, 0, false, "HTTP 429 (Too Many Requests)");
        return Live ? new TickReading(Kind, Name, Tick, Epoch, true) : new TickReading(Kind, Name, 0, 0, false, "down");
    }

    public Task<uint?> GetIndexedTickAsync(CancellationToken ct)
        => Task.FromResult(Live ? (IndexedTickOverride ?? Tick) : (uint?)null);

    public Task<BalanceReading> GetBalanceAsync(QubicIdentity id, CancellationToken ct)
        => Task.FromResult(Live ? new BalanceReading(Kind, Name, Balance, 0, 0, true) : new BalanceReading(Kind, Name, 0, 0, 0, false, "down"));

    public Task<TxStatusReading> GetTxStatusAsync(string hash, CancellationToken ct)
    {
        if (!Live) return Task.FromResult(new TxStatusReading(Kind, Name, TxState.NotFound, null, null, false, "down"));
        // Unknown tx => explicit absence (NotFound), like a real source that looked and found nothing.
        var s = _tx.TryGetValue(hash, out var v) ? v : TxState.NotFound;
        bool? flew = s == TxState.Confirmed ? true : s == TxState.Failed ? false : null;
        uint? atTick = s is TxState.Confirmed or TxState.Failed ? Tick : null;
        return Task.FromResult(new TxStatusReading(Kind, Name, s, flew, atTick, true));
    }

    public Action? OnGetIncoming;   // fires at the START of every transfer lookup (to inject a concurrent credit in a race test)
    public Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity id, uint from, uint to, CancellationToken ct)
    {
        OnGetIncoming?.Invoke();
        if (ThrowOnTransfers || !Live) throw new InvalidOperationException("transfer lookup down");
        return Task.FromResult<IReadOnlyList<IncomingTransfer>>(
            Incoming.Where(t => t.ToIdentity == id.Identity && t.Tick >= from && t.Tick <= to).ToList());
    }

    public async Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct)
    {
        OnBroadcastAttempt?.Invoke(signed);
        if (BroadcastDelay > TimeSpan.Zero) await Task.Delay(BroadcastDelay, ct).ConfigureAwait(false); // cancellable by the per-route timeout
        if (ThrowOnBroadcast) throw new InvalidOperationException("broadcast timeout");
        lock (Broadcasts) Broadcasts.Add(signed);
        OnBroadcast?.Invoke(signed);
        return signed.Hash;
    }
}

/// <summary>Signer that emits a unique hash per call (so resends get distinct hashes).</summary>
public sealed class FakeSigner : ISigner
{
    private int _n;
    public QubicIdentity SourceIdentity { get; }
    public FakeSigner(QubicIdentity source) => SourceIdentity = source;

    /// <summary>Every (destination, amount, tick) this signer was asked to sign, in order.</summary>
    public readonly List<(string Dest, long Amount, uint Tick)> Signed = new();
    /// <summary>Optional gate: block each sign call until released (to hold reservations in flight for a race test).</summary>
    public Func<Task>? BeforeSign;

    public async Task<SignedTx> SignTransferAsync(QubicIdentity d, long a, uint tick, CancellationToken ct)
    {
        if (BeforeSign is not null) await BeforeSign().ConfigureAwait(false);
        lock (Signed) Signed.Add((d.Identity, a, tick));
        return new SignedTx($"faketx{Interlocked.Increment(ref _n)}", new byte[] { 1 }, null);
    }
}

/// <summary>In-memory store for fast service tests (real stores tested separately).</summary>
public sealed class InMemoryStateStore : IStateStore
{
    private readonly ConcurrentDictionary<string, WatchRecord> _watches = new();
    private readonly ConcurrentDictionary<string, uint> _cursors = new();
    private readonly ConcurrentDictionary<string, DepositRecord> _deposits = new();
    private readonly ConcurrentDictionary<string, WithdrawalRecord> _withdrawals = new();
    private readonly ConcurrentDictionary<string, OutboxEvent> _outbox = new();
    private readonly ConcurrentDictionary<string, long> _logCursors = new();

    public Task AddWatchAsync(WatchRecord w, CancellationToken ct) { _watches[w.Identity] = w; return Task.CompletedTask; }
    public Task<IReadOnlyList<WatchRecord>> GetWatchesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WatchRecord>>(_watches.Values.ToList());
    public Task<uint?> GetCursorAsync(string id, CancellationToken ct) => Task.FromResult(_cursors.TryGetValue(id, out var t) ? t : (uint?)null);
    public Task SetCursorAsync(string id, uint tick, CancellationToken ct) { _cursors[id] = tick; return Task.CompletedTask; }
    public Task<DepositRecord?> GetDepositAsync(string h, CancellationToken ct) => Task.FromResult(_deposits.TryGetValue(h, out var d) ? d : _deposits.Values.FirstOrDefault(x => x.TxHash == h));
    public Task UpsertDepositAsync(DepositRecord r, CancellationToken ct) { _deposits[r.Key] = r; return Task.CompletedTask; }
    public Task<bool> TryInsertDepositAsync(DepositRecord r, CancellationToken ct) => Task.FromResult(_deposits.TryAdd(r.Key, r));
    public Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DepositRecord>>(_deposits.Values.ToList());
    public Task<long?> GetDepositLogCursorAsync(string node, CancellationToken ct) => Task.FromResult(_logCursors.TryGetValue(node, out var v) ? (long?)v : null);
    public Task SetDepositLogCursorAsync(string node, long logId, CancellationToken ct) { _logCursors[node] = logId; return Task.CompletedTask; }
    public Task<WithdrawalRecord?> GetWithdrawalAsync(string k, CancellationToken ct) => Task.FromResult(_withdrawals.TryGetValue(k, out var w) ? w : null);
    public Task<bool> TryInsertWithdrawalAsync(WithdrawalRecord r, CancellationToken ct) => Task.FromResult(_withdrawals.TryAdd(r.IdempotencyKey, r));
    public Task UpsertWithdrawalAsync(WithdrawalRecord r, CancellationToken ct) { _withdrawals[r.IdempotencyKey] = r; return Task.CompletedTask; }
    public Task<IReadOnlyList<WithdrawalRecord>> GetWithdrawalsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WithdrawalRecord>>(_withdrawals.Values.ToList());

    private readonly ConcurrentDictionary<string, SweepRecord> _sweeps = new();
    public Task<SweepRecord?> GetSweepAsync(string id, CancellationToken ct) => Task.FromResult(_sweeps.TryGetValue(id, out var s) ? s.Clone() : null);
    public Task UpsertSweepAsync(SweepRecord r, CancellationToken ct) { _sweeps[r.Id] = r.Clone(); return Task.CompletedTask; }
    public Task<IReadOnlyList<SweepRecord>> GetSweepsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SweepRecord>>(_sweeps.Values.Select(s => s.Clone()).ToList());

    public Task EnqueueOutboxAsync(OutboxEvent e, CancellationToken ct) { _outbox.TryAdd(e.Id, e); return Task.CompletedTask; }
    public Task<bool> CommitDepositCreditAsync(DepositRecord deposit, OutboxEvent e, CancellationToken ct)
    {
        lock (_outbox)
        {
            if (!_deposits.TryGetValue(deposit.Key, out var stored) || stored.State != DepositState.Seen)
                return Task.FromResult(false);               // already credited by a racing pass
            deposit.State = DepositState.Credited;           // the store performs the transition
            _deposits[deposit.Key] = deposit;
            _outbox.TryAdd(e.Id, e);
            return Task.FromResult(true);
        }
    }
    public Task CommitWithdrawalResolutionAsync(WithdrawalRecord withdrawal, OutboxEvent e, CancellationToken ct)
    {
        lock (_outbox) { _withdrawals[withdrawal.IdempotencyKey] = withdrawal; _outbox.TryAdd(e.Id, e); }
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<OutboxEvent>> GetUndeliveredOutboxAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<OutboxEvent>>(_outbox.Values.Where(e => !e.Delivered).OrderBy(e => e.CreatedUtc).ToList());
    public Task MarkOutboxDeliveredAsync(string id, CancellationToken ct)
    {
        if (_outbox.TryGetValue(id, out var e)) { e.Delivered = true; e.DeliveredUtc = DateTime.UtcNow; }
        return Task.CompletedTask;
    }
    public Task IncrementOutboxAttemptsAsync(string id, CancellationToken ct)
    {
        if (_outbox.TryGetValue(id, out var e) && !e.Delivered) e.Attempts++;
        return Task.CompletedTask;
    }
}

public static class TestIds
{
    public static QubicIdentity New() => QubicIdentity.FromSeed(QubicSeed.Generate());
}
