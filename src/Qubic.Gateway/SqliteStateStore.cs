using System.Text.Json;
using Microsoft.Data.Sqlite;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.Host;

/// <summary>
/// Crash-safe <see cref="IStateStore"/> on a single SQLite file (lives on a
/// Docker volume). Holds only operational state — watches, cursors, observed
/// deposits, withdrawal work-orders — never a balance ledger. A global write
/// lock keeps it correct under the gateway's modest concurrency.
/// </summary>
public sealed class SqliteStateStore : IStateStore, IDisposable
{
    private readonly SqliteConnection _db;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions J = new();

    public SqliteStateStore(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString());
        _db.Open();
        // synchronous=FULL (not NORMAL): this file records withdrawal ATTEMPTS and
        // idempotency keys BEFORE the transaction is broadcast. Under WAL, NORMAL can
        // roll back the last commits on an OS crash / power loss while the network
        // already has the tx — on restart the gateway would see no attempt record and
        // could sign a SECOND payment. FULL fsyncs the WAL at each commit so a recorded
        // attempt is durable before we broadcast. (This store is not on the hot path;
        // the extra fsync is a non-issue for the gateway's modest write rate.)
        // busy_timeout: WAL serializes writers, but with no busy timeout a second connection
        // hitting a held write lock fails immediately with SQLITE_BUSY. Wait briefly instead so a
        // transient overlap (e.g. a backup/repair tool, or a restart window) retries rather than
        // erroring. This is NOT a multi-instance guard — two gateways on one DB is unsupported and
        // documented as such (SEC-021); it just makes incidental contention non-fatal.
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
        Exec("""
            CREATE TABLE IF NOT EXISTS watches (identity TEXT PRIMARY KEY, user_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS cursors (identity TEXT PRIMARY KEY, tick INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS deposits (tx_hash TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS withdrawals (idem_key TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sweeps (id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, ival INTEGER);
            CREATE TABLE IF NOT EXISTS outbox (id TEXT PRIMARY KEY, json TEXT NOT NULL, delivered INTEGER NOT NULL DEFAULT 0, created TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_outbox_undelivered ON outbox(delivered, created);
            """);
        // MIGRATION (#7): deposits are now keyed by (tx hash, recipient) — composite key
        // "<txHash>:<identity>". Rekey any legacy rows stored under the bare tx hash. Idempotent:
        // a key that already contains ':' is left alone, so this is a no-op after the first run.
        Exec("""
            UPDATE deposits
               SET tx_hash = tx_hash || ':' || json_extract(json,'$.Identity')
             WHERE instr(tx_hash, ':') = 0
               AND json_extract(json,'$.Identity') IS NOT NULL
               AND json_extract(json,'$.Identity') <> '';
            """);
    }

    private void Exec(string sql)
    {
        using var c = _db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    private async Task<T> Locked<T>(Func<T> f)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return f(); } finally { _gate.Release(); }
    }

    public Task AddWatchAsync(WatchRecord w, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO watches(identity,user_id) VALUES($i,$u) ON CONFLICT(identity) DO UPDATE SET user_id=$u";
        c.Parameters.AddWithValue("$i", w.Identity);
        c.Parameters.AddWithValue("$u", w.UserId);
        c.ExecuteNonQuery();
        return 0;
    });

    public Task<IReadOnlyList<WatchRecord>> GetWatchesAsync(CancellationToken ct) => Locked<IReadOnlyList<WatchRecord>>(() =>
    {
        var list = new List<WatchRecord>();
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT user_id,identity FROM watches";
        using var r = c.ExecuteReader();
        while (r.Read()) list.Add(new WatchRecord(r.GetString(0), r.GetString(1)));
        return list;
    });

    public Task<uint?> GetCursorAsync(string identity, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT tick FROM cursors WHERE identity=$i";
        c.Parameters.AddWithValue("$i", identity);
        var o = c.ExecuteScalar();
        return o is null or DBNull ? (uint?)null : (uint)Convert.ToInt64(o);
    });

    public Task SetCursorAsync(string identity, uint tick, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO cursors(identity,tick) VALUES($i,$t) ON CONFLICT(identity) DO UPDATE SET tick=$t";
        c.Parameters.AddWithValue("$i", identity);
        c.Parameters.AddWithValue("$t", (long)tick);
        c.ExecuteNonQuery();
        return 0;
    });

    // Deposits are keyed by the composite (tx hash, recipient) — DepositRecord.Key. GetDepositAsync
    // takes a bare tx hash and resolves it to the (single) matching row by its hash prefix.
    public Task<DepositRecord?> GetDepositAsync(string h, CancellationToken ct)
        => Locked(() => GetJson<DepositRecord>("SELECT json FROM deposits WHERE tx_hash=$k OR tx_hash LIKE $k || ':%' LIMIT 1", h));
    public Task UpsertDepositAsync(DepositRecord r, CancellationToken ct)
        => Locked(() => PutJson("deposits", "tx_hash", r.Key, r));
    public Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(CancellationToken ct)
        => Locked(() => AllJson<DepositRecord>("deposits"));

    public Task<bool> TryInsertDepositAsync(DepositRecord r, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO deposits(tx_hash,json) VALUES($k,$j) ON CONFLICT(tx_hash) DO NOTHING";
        c.Parameters.AddWithValue("$k", r.Key);
        c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(r, J));
        return c.ExecuteNonQuery() == 1; // 1 = inserted (new), 0 = already existed
    });

    public Task<long?> GetDepositLogCursorAsync(string node, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT ival FROM meta WHERE key=$k";
        c.Parameters.AddWithValue("$k", "deposit_logid:" + node);
        var o = c.ExecuteScalar();
        if (o is not (null or DBNull)) return Convert.ToInt64(o);

        // UPGRADE BACKFILL: before per-node cursors, a single shared cursor was
        // stored under "deposit_logid". Without this, an upgraded instance would
        // start each node's subscription from null (now) and skip every deposit
        // that landed during the downtime gap. Resume each node from the legacy
        // position instead; the first per-node write then takes over. (Duplicates
        // from the approximate cross-node position are deduped by tx hash.)
        using var legacy = _db.CreateCommand();
        legacy.CommandText = "SELECT ival FROM meta WHERE key='deposit_logid'";
        var lo = legacy.ExecuteScalar();
        return lo is null or DBNull ? (long?)null : Convert.ToInt64(lo);
    });

    public Task SetDepositLogCursorAsync(string node, long logId, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO meta(key,ival) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET ival=$v";
        c.Parameters.AddWithValue("$k", "deposit_logid:" + node);
        c.Parameters.AddWithValue("$v", logId);
        c.ExecuteNonQuery();
        return 0;
    });

    public Task<WithdrawalRecord?> GetWithdrawalAsync(string k, CancellationToken ct)
        => Locked(() => GetJson<WithdrawalRecord>("SELECT json FROM withdrawals WHERE idem_key=$k", k));

    public Task<bool> TryInsertWithdrawalAsync(WithdrawalRecord r, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO withdrawals(idem_key,json) VALUES($k,$j) ON CONFLICT(idem_key) DO NOTHING";
        c.Parameters.AddWithValue("$k", r.IdempotencyKey);
        c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(r, J));
        return c.ExecuteNonQuery() == 1; // 1 = we acquired the key, 0 = already existed
    });

    public Task UpsertWithdrawalAsync(WithdrawalRecord r, CancellationToken ct)
        => Locked(() => PutJson("withdrawals", "idem_key", r.IdempotencyKey, r));
    public Task<IReadOnlyList<WithdrawalRecord>> GetWithdrawalsAsync(CancellationToken ct)
        => Locked(() => AllJson<WithdrawalRecord>("withdrawals"));

    public Task<SweepRecord?> GetSweepAsync(string id, CancellationToken ct)
        => Locked(() => GetJson<SweepRecord>("SELECT json FROM sweeps WHERE id=$k", id));
    public Task UpsertSweepAsync(SweepRecord r, CancellationToken ct)
        => Locked(() => PutJson("sweeps", "id", r.Id, r));
    public Task<IReadOnlyList<SweepRecord>> GetSweepsAsync(CancellationToken ct)
        => Locked(() => AllJson<SweepRecord>("sweeps"));

    public Task EnqueueOutboxAsync(OutboxEvent e, CancellationToken ct) => Locked(() =>
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO outbox(id,json,delivered,created) VALUES($id,$j,0,$c) ON CONFLICT(id) DO NOTHING";
        c.Parameters.AddWithValue("$id", e.Id);
        c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(e, J));
        c.Parameters.AddWithValue("$c", e.CreatedUtc.ToString("O"));
        c.ExecuteNonQuery();
        return 0;
    });

    public Task<bool> CommitDepositCreditAsync(DepositRecord deposit, OutboxEvent e, CancellationToken ct) => Locked(() =>
    {
        // Conditional on the COMMITTED state: only the first promote pass to find it
        // still Seen performs the credit (and returns true to fire the callback once).
        var stored = GetJson<DepositRecord>("SELECT json FROM deposits WHERE tx_hash=$k", deposit.Key);
        if (stored is null || stored.State != DepositState.Seen) return false;
        deposit.State = DepositState.Credited;   // the store performs the transition
        CommitWithOutbox("deposits", "tx_hash", deposit.Key, deposit, e);
        return true;
    });

    public Task CommitWithdrawalResolutionAsync(WithdrawalRecord withdrawal, OutboxEvent e, CancellationToken ct)
        => Locked(() => CommitWithOutbox("withdrawals", "idem_key", withdrawal.IdempotencyKey, withdrawal, e));

    /// <summary>Upsert a record and insert its outbox event in a SINGLE transaction (both land or neither).</summary>
    private int CommitWithOutbox<T>(string table, string keyCol, string key, T record, OutboxEvent e)
    {
        using var tx = _db.BeginTransaction();

        using (var c = _db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = $"INSERT INTO {table}({keyCol},json) VALUES($k,$j) ON CONFLICT({keyCol}) DO UPDATE SET json=$j";
            c.Parameters.AddWithValue("$k", key);
            c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(record, J));
            c.ExecuteNonQuery();
        }
        using (var c = _db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "INSERT INTO outbox(id,json,delivered,created) VALUES($id,$j,0,$c) ON CONFLICT(id) DO NOTHING";
            c.Parameters.AddWithValue("$id", e.Id);
            c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(e, J));
            c.Parameters.AddWithValue("$c", e.CreatedUtc.ToString("O"));
            c.ExecuteNonQuery();
        }

        tx.Commit();
        return 0;
    }

    public Task<IReadOnlyList<OutboxEvent>> GetUndeliveredOutboxAsync(CancellationToken ct) => Locked<IReadOnlyList<OutboxEvent>>(() =>
    {
        var list = new List<OutboxEvent>();
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT json FROM outbox WHERE delivered=0 ORDER BY created";
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var v = JsonSerializer.Deserialize<OutboxEvent>(r.GetString(0), J);
            if (v is not null) list.Add(v);
        }
        return list;
    });

    public Task MarkOutboxDeliveredAsync(string id, CancellationToken ct) => Locked(() =>
    {
        // Re-read, stamp delivered, write back (keeps the JSON blob the source of truth).
        var e = GetJson<OutboxEvent>("SELECT json FROM outbox WHERE id=$k", id);
        if (e is null) return 0;
        e.Delivered = true;
        e.DeliveredUtc = DateTime.UtcNow;
        using var c = _db.CreateCommand();
        c.CommandText = "UPDATE outbox SET delivered=1, json=$j WHERE id=$id";
        c.Parameters.AddWithValue("$id", id);
        c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(e, J));
        c.ExecuteNonQuery();
        return 0;
    });

    public Task IncrementOutboxAttemptsAsync(string id, CancellationToken ct) => Locked(() =>
    {
        // Re-read, bump the attempt counter, write back (the JSON blob stays the source of truth).
        var e = GetJson<OutboxEvent>("SELECT json FROM outbox WHERE id=$k", id);
        if (e is null || e.Delivered) return 0;
        e.Attempts++;
        using var c = _db.CreateCommand();
        c.CommandText = "UPDATE outbox SET json=$j WHERE id=$id";
        c.Parameters.AddWithValue("$id", id);
        c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(e, J));
        c.ExecuteNonQuery();
        return 0;
    });

    private T? GetJson<T>(string sql, string key) where T : class
    {
        using var c = _db.CreateCommand();
        c.CommandText = sql;
        c.Parameters.AddWithValue("$k", key);
        var o = c.ExecuteScalar() as string;
        return o is null ? null : JsonSerializer.Deserialize<T>(o, J);
    }

    private int PutJson<T>(string table, string keyCol, string key, T value)
    {
        using var c = _db.CreateCommand();
        c.CommandText = $"INSERT INTO {table}({keyCol},json) VALUES($k,$j) ON CONFLICT({keyCol}) DO UPDATE SET json=$j";
        c.Parameters.AddWithValue("$k", key);
        c.Parameters.AddWithValue("$j", JsonSerializer.Serialize(value, J));
        c.ExecuteNonQuery();
        return 0;
    }

    private IReadOnlyList<T> AllJson<T>(string table)
    {
        var list = new List<T>();
        using var c = _db.CreateCommand();
        c.CommandText = $"SELECT json FROM {table}";
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var v = JsonSerializer.Deserialize<T>(r.GetString(0), J);
            if (v is not null) list.Add(v);
        }
        return list;
    }

    public void Dispose() { _db.Dispose(); _gate.Dispose(); }
}
