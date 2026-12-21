using System.Text.Json;

namespace Qubic.Gateway.Core;

/// <summary>
/// Minimal file-backed <see cref="IStateStore"/> for the demo: the whole state
/// is a small JSON document loaded into memory, mutated under a lock, and
/// written atomically (temp file + move). Not for high concurrency — the hosted
/// gateway swaps in a SQLite-backed store — but it makes the demo fully
/// crash-safe with zero external dependencies.
/// </summary>
public sealed class JsonFileStateStore : IStateStore
{
    private sealed class Root
    {
        public Dictionary<string, WatchRecord> Watches { get; set; } = new();
        public Dictionary<string, uint> Cursors { get; set; } = new();
        public Dictionary<string, DepositRecord> Deposits { get; set; } = new();
        public Dictionary<string, WithdrawalRecord> Withdrawals { get; set; } = new();
        public Dictionary<string, SweepRecord> Sweeps { get; set; } = new();
        public Dictionary<string, OutboxEvent> Outbox { get; set; } = new();
        public Dictionary<string, long> DepositLogCursors { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Root _root;

    public JsonFileStateStore(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _root = File.Exists(path)
            ? JsonSerializer.Deserialize<Root>(File.ReadAllText(path)) ?? new Root()
            : new Root();
    }

    private async Task PersistAsync()
    {
        var tmp = _path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(_root, JsonOpts)).ConfigureAwait(false);
        File.Move(tmp, _path, overwrite: true); // atomic replace
    }

    private async Task<T> WithLock<T>(Func<T> f)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return f(); } finally { _gate.Release(); }
    }

    private async Task Mutate(Action m)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { m(); await PersistAsync().ConfigureAwait(false); } finally { _gate.Release(); }
    }

    public Task AddWatchAsync(WatchRecord w, CancellationToken ct) => Mutate(() => _root.Watches[w.Identity] = w);
    public Task<IReadOnlyList<WatchRecord>> GetWatchesAsync(CancellationToken ct)
        => WithLock<IReadOnlyList<WatchRecord>>(() => _root.Watches.Values.ToList());

    public Task<uint?> GetCursorAsync(string id, CancellationToken ct)
        => WithLock(() => _root.Cursors.TryGetValue(id, out var t) ? (uint?)t : null);
    public Task SetCursorAsync(string id, uint tick, CancellationToken ct) => Mutate(() => _root.Cursors[id] = tick);

    // Deposits (and withdrawals below) are DETACHED on the store boundary — cloned on
    // read AND on write. Unlike the SQLite store (which round-trips through the DB and is
    // inherently detached), this in-memory dictionary would otherwise hand out the very
    // objects it holds. The promote loop mutates a deposit's verified amount/tick (and
    // credit timestamp) BEFORE its conditional commit; without detaching, those edits sit
    // in _root and the next unrelated PersistAsync() flushes them to disk even when the
    // pass defers or loses the commit. Cloning makes the store the single writer of its state.
    // Deposits keyed by the composite (tx hash, recipient) — DepositRecord.Key (issue #7).
    // GetDepositAsync accepts a bare tx hash and resolves it to the matching record.
    public Task<DepositRecord?> GetDepositAsync(string h, CancellationToken ct)
        => WithLock(() => (_root.Deposits.TryGetValue(h, out var d) ? d : _root.Deposits.Values.FirstOrDefault(x => x.TxHash == h))?.Clone());
    public Task UpsertDepositAsync(DepositRecord r, CancellationToken ct) => Mutate(() => _root.Deposits[r.Key] = r.Clone());
    public Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(CancellationToken ct)
        => WithLock<IReadOnlyList<DepositRecord>>(() => _root.Deposits.Values.Select(d => d.Clone()).ToList());

    public async Task<bool> TryInsertDepositAsync(DepositRecord r, CancellationToken ct)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_root.Deposits.ContainsKey(r.Key)) return false; // already known
            _root.Deposits[r.Key] = r.Clone();
            await PersistAsync().ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public Task<long?> GetDepositLogCursorAsync(string node, CancellationToken ct)
        => WithLock(() => _root.DepositLogCursors.TryGetValue(node, out var v) ? (long?)v : null);
    public Task SetDepositLogCursorAsync(string node, long logId, CancellationToken ct)
        => Mutate(() => _root.DepositLogCursors[node] = logId);

    public Task<WithdrawalRecord?> GetWithdrawalAsync(string k, CancellationToken ct)
        => WithLock(() => _root.Withdrawals.TryGetValue(k, out var w) ? w.Clone() : null);

    public async Task<bool> TryInsertWithdrawalAsync(WithdrawalRecord r, CancellationToken ct)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_root.Withdrawals.ContainsKey(r.IdempotencyKey)) return false; // key already taken
            _root.Withdrawals[r.IdempotencyKey] = r.Clone();
            await PersistAsync().ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public Task UpsertWithdrawalAsync(WithdrawalRecord r, CancellationToken ct) => Mutate(() => _root.Withdrawals[r.IdempotencyKey] = r.Clone());
    public Task<IReadOnlyList<WithdrawalRecord>> GetWithdrawalsAsync(CancellationToken ct)
        => WithLock<IReadOnlyList<WithdrawalRecord>>(() => _root.Withdrawals.Values.Select(w => w.Clone()).ToList());

    // Sweeps — detached on the store boundary (cloned on read and write), like deposits/withdrawals.
    public Task<SweepRecord?> GetSweepAsync(string id, CancellationToken ct)
        => WithLock(() => _root.Sweeps.TryGetValue(id, out var s) ? s.Clone() : null);
    public Task UpsertSweepAsync(SweepRecord r, CancellationToken ct) => Mutate(() => _root.Sweeps[r.Id] = r.Clone());
    public Task<IReadOnlyList<SweepRecord>> GetSweepsAsync(CancellationToken ct)
        => WithLock<IReadOnlyList<SweepRecord>>(() => _root.Sweeps.Values.Select(s => s.Clone()).ToList());

    public Task EnqueueOutboxAsync(OutboxEvent e, CancellationToken ct)
        => Mutate(() => { if (!_root.Outbox.ContainsKey(e.Id)) _root.Outbox[e.Id] = e.Clone(); });

    public async Task<bool> CommitDepositCreditAsync(DepositRecord deposit, OutboxEvent e, CancellationToken ct)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Conditional on the COMMITTED state so two racing promote passes credit once.
            if (!_root.Deposits.TryGetValue(deposit.Key, out var stored) || stored.State != DepositState.Seen)
                return false;
            deposit.State = DepositState.Credited;        // reflect the transition to the caller (its callback)
            _root.Deposits[deposit.Key] = deposit.Clone(); // …but retain a DETACHED copy
            if (!_root.Outbox.ContainsKey(e.Id)) _root.Outbox[e.Id] = e.Clone();
            await PersistAsync().ConfigureAwait(false); // single atomic persist covers both writes
            return true;
        }
        finally { _gate.Release(); }
    }

    public Task CommitWithdrawalResolutionAsync(WithdrawalRecord withdrawal, OutboxEvent e, CancellationToken ct)
        => Mutate(() =>
        {
            _root.Withdrawals[withdrawal.IdempotencyKey] = withdrawal.Clone(); // detached copy
            if (!_root.Outbox.ContainsKey(e.Id)) _root.Outbox[e.Id] = e.Clone();
        });
    public Task<IReadOnlyList<OutboxEvent>> GetUndeliveredOutboxAsync(CancellationToken ct)
        => WithLock<IReadOnlyList<OutboxEvent>>(() => _root.Outbox.Values.Where(e => !e.Delivered).OrderBy(e => e.CreatedUtc).Select(e => e.Clone()).ToList());
    public Task MarkOutboxDeliveredAsync(string id, CancellationToken ct)
        => Mutate(() => { if (_root.Outbox.TryGetValue(id, out var e)) { e.Delivered = true; e.DeliveredUtc = DateTime.UtcNow; } });
    public Task IncrementOutboxAttemptsAsync(string id, CancellationToken ct)
        => Mutate(() => { if (_root.Outbox.TryGetValue(id, out var e) && !e.Delivered) e.Attempts++; });
}
