using Microsoft.Data.Sqlite;
using Qubic.Gateway.Core;
using Qubic.Gateway.Host;
using Xunit;

namespace Qubic.Gateway.Tests;

public class StoreTests
{
    // Third-round fix #2 (P1): an instance upgraded from the pre-per-node schema must
    // resume each node's subscription from the legacy shared "deposit_logid" cursor,
    // not from a null start (which would skip the downtime gap).
    [Fact]
    public async Task Sqlite_backfills_per_node_log_cursor_from_the_legacy_shared_key()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-{Guid.NewGuid():N}.db");
        try
        {
            // Create the schema, then write the legacy single cursor as a pre-upgrade DB would.
            using (var s = new SqliteStateStore(path)) { }
            using (var raw = new SqliteConnection($"Data Source={path}"))
            {
                raw.Open();
                using var c = raw.CreateCommand();
                c.CommandText = "INSERT INTO meta(key,ival) VALUES('deposit_logid',500) ON CONFLICT(key) DO UPDATE SET ival=500";
                c.ExecuteNonQuery();
            }

            using var store = new SqliteStateStore(path);
            // Every node resumes from the legacy position until it writes its own.
            Assert.Equal(500, await store.GetDepositLogCursorAsync("nodeA", default));
            Assert.Equal(500, await store.GetDepositLogCursorAsync("nodeB", default));
            // Once a node advances, its own cursor wins; others still fall back.
            await store.SetDepositLogCursorAsync("nodeA", 600, default);
            Assert.Equal(600, await store.GetDepositLogCursorAsync("nodeA", default));
            Assert.Equal(500, await store.GetDepositLogCursorAsync("nodeB", default));
        }
        finally { foreach (var f in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*")) try { File.Delete(f); } catch { } }
    }

    // Latest round (P2): the JSON store must hand out DETACHED deposit records. The promote
    // loop mutates a deposit's verified amount/tick/credit-timestamp BEFORE its conditional
    // commit; if the store returned its live object, those edits would sit in memory and the
    // next unrelated persist would flush them to disk even when the pass defers or loses the
    // commit — corrupting a still-Seen record. (SQLite is inherently detached; this is the
    // backend the demo + web simulator run on.)
    [Fact]
    public async Task JsonFileStateStore_returns_detached_deposit_records()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-{Guid.NewGuid():N}.json");
        try
        {
            var store = new JsonFileStateStore(path);
            await store.TryInsertDepositAsync(
                new DepositRecord { TxHash = "tx", UserId = "u", Identity = "ID", Amount = 10, Tick = 5, State = DepositState.Seen }, default);

            // Mutate the returned record exactly as a waiting/losing promote pass would.
            var fetched = Assert.Single(await store.GetDepositsAsync(default));
            fetched.Amount = 999; fetched.Tick = 777; fetched.CreditedUtc = DateTime.UtcNow; fetched.State = DepositState.Credited;

            // Any unrelated write persists the whole root; a leaked mutation would reach disk.
            await store.SetCursorAsync("ID", 1, default);

            // Reload from disk: the stored deposit must be exactly as inserted.
            var reloaded = new JsonFileStateStore(path);
            var d = await reloaded.GetDepositAsync("tx", default);
            Assert.Equal(10, d!.Amount);
            Assert.Equal(5u, d.Tick);
            Assert.Null(d.CreditedUtc);
            Assert.Equal(DepositState.Seen, d.State);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    // Latest round (P2): the JSON store must likewise hand out DETACHED outbox events.
    // A caller that flips Delivered or rewrites PayloadJson on a returned event (outside the
    // lock) must not have that change reach persisted state on a later unrelated save —
    // which would silently drop a webhook or alter an already-signed body.
    [Fact]
    public async Task JsonFileStateStore_returns_detached_outbox_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-{Guid.NewGuid():N}.json");
        try
        {
            var store = new JsonFileStateStore(path);
            await store.EnqueueOutboxAsync(OutboxEvent.For("deposit.credited", "evt-1", new { amount = 10 }), default);

            // Mutate the returned event as a caller never should — but could.
            var fetched = Assert.Single(await store.GetUndeliveredOutboxAsync(default));
            fetched.Delivered = true;
            fetched.PayloadJson = "TAMPERED";

            // Unrelated write persists the whole root; a leaked mutation would reach disk.
            await store.SetCursorAsync("ID", 1, default);

            // Reload: the event must still be undelivered with its original signed body.
            var reloaded = new JsonFileStateStore(path);
            var pending = Assert.Single(await reloaded.GetUndeliveredOutboxAsync(default));
            Assert.Equal("evt-1", pending.Id);
            Assert.False(pending.Delivered);
            Assert.DoesNotContain("TAMPERED", pending.PayloadJson);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public Task JsonFileStateStore_satisfies_contract()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-{Guid.NewGuid():N}.json");
        try { return RunContract(new JsonFileStateStore(path)); }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public Task SqliteStateStore_satisfies_contract()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-{Guid.NewGuid():N}.db");
        var store = new SqliteStateStore(path);
        try { return RunContract(store); }
        finally { store.Dispose(); foreach (var f in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*")) try { File.Delete(f); } catch { } }
    }

    private static async Task RunContract(IStateStore s)
    {
        var ct = CancellationToken.None;

        // Atomic insert-if-not-exists dedup (the multi-Bob guarantee)
        var dep = new DepositRecord { TxHash = "tx1", UserId = "u", Identity = "ID", Amount = 10, Tick = 5 };
        Assert.True(await s.TryInsertDepositAsync(dep, ct));          // first wins
        Assert.False(await s.TryInsertDepositAsync(dep, ct));         // duplicate rejected
        var got = await s.GetDepositAsync("tx1", ct);
        Assert.Equal(10, got!.Amount);
        Assert.Single(await s.GetDepositsAsync(ct));

        // Upsert updates in place (state transition)
        dep.State = DepositState.Credited;
        await s.UpsertDepositAsync(dep, ct);
        Assert.Equal(DepositState.Credited, (await s.GetDepositAsync("tx1", ct))!.State);
        Assert.Single(await s.GetDepositsAsync(ct));

        // Withdrawals round-trip + idempotent lookup
        var w = new WithdrawalRecord { IdempotencyKey = "k1", ToIdentity = "ID", Amount = 7 };
        await s.UpsertWithdrawalAsync(w, ct);
        Assert.Equal(7, (await s.GetWithdrawalAsync("k1", ct))!.Amount);
        Assert.Null(await s.GetWithdrawalAsync("missing", ct));

        // Atomic withdrawal insert-if-not-exists (the concurrency guard)
        Assert.True(await s.TryInsertWithdrawalAsync(new WithdrawalRecord { IdempotencyKey = "k2", ToIdentity = "ID", Amount = 3 }, ct)); // first wins
        Assert.False(await s.TryInsertWithdrawalAsync(new WithdrawalRecord { IdempotencyKey = "k2", ToIdentity = "ID", Amount = 3 }, ct)); // key already held
        Assert.Equal(3, (await s.GetWithdrawalAsync("k2", ct))!.Amount);

        // Outbox: enqueue is idempotent on id; undelivered listing; mark delivered
        await s.EnqueueOutboxAsync(OutboxEvent.For("deposit.credited", "evt-1", new { amount = 10 }), ct);
        await s.EnqueueOutboxAsync(OutboxEvent.For("deposit.credited", "evt-1", new { amount = 999 }), ct); // same id → ignored
        var pending = await s.GetUndeliveredOutboxAsync(ct);
        Assert.Single(pending);
        Assert.Equal("evt-1", pending[0].Id);
        Assert.Equal(0, pending[0].Attempts);
        // Failed delivery attempts are counted and PERSIST in the blob.
        await s.IncrementOutboxAttemptsAsync("evt-1", ct);
        await s.IncrementOutboxAttemptsAsync("evt-1", ct);
        Assert.Equal(2, (await s.GetUndeliveredOutboxAsync(ct)).Single().Attempts);
        await s.MarkOutboxDeliveredAsync("evt-1", ct);
        Assert.Empty(await s.GetUndeliveredOutboxAsync(ct));
        await s.IncrementOutboxAttemptsAsync("evt-1", ct);   // delivered → no-op, nothing requeued
        Assert.Empty(await s.GetUndeliveredOutboxAsync(ct));

        // Conditional atomic Seen→Credited + outbox (crash-safety AND credit-once):
        // the transition only fires once, and the state change + event land together.
        var cdep = new DepositRecord { TxHash = "tx2", UserId = "u", Identity = "ID", Amount = 55, Tick = 9, State = DepositState.Seen };
        Assert.True(await s.TryInsertDepositAsync(cdep, ct));                      // Seen
        Assert.True(await s.CommitDepositCreditAsync(cdep, OutboxEvent.For("deposit.credited", "deposit.credited:tx2", new { amount = 55 }), ct)); // first → transitions
        Assert.Equal(DepositState.Credited, (await s.GetDepositAsync("tx2", ct))!.State);
        Assert.Contains(await s.GetUndeliveredOutboxAsync(ct), e => e.Id == "deposit.credited:tx2");
        // A second attempt (a racing promote pass) does NOT re-transition or re-enqueue.
        Assert.False(await s.CommitDepositCreditAsync(cdep, OutboxEvent.For("deposit.credited", "deposit.credited:tx2:dup", new { amount = 55 }), ct));
        Assert.DoesNotContain(await s.GetUndeliveredOutboxAsync(ct), e => e.Id == "deposit.credited:tx2:dup");

        var cwd = new WithdrawalRecord { IdempotencyKey = "k3", ToIdentity = "ID", Amount = 8, State = TxState.Confirmed, FinalHash = "wh" };
        await s.CommitWithdrawalResolutionAsync(cwd, OutboxEvent.For("withdrawal.confirmed", "withdrawal.confirmed:k3", new { amount = 8 }), ct);
        Assert.Equal(TxState.Confirmed, (await s.GetWithdrawalAsync("k3", ct))!.State);
        Assert.Contains(await s.GetUndeliveredOutboxAsync(ct), e => e.Id == "withdrawal.confirmed:k3");

        // Deposit log cursor (subscription resume point), tracked PER NODE
        Assert.Null(await s.GetDepositLogCursorAsync("nodeA", ct));
        await s.SetDepositLogCursorAsync("nodeA", 42, ct);
        await s.SetDepositLogCursorAsync("nodeB", 7, ct);
        Assert.Equal(42, await s.GetDepositLogCursorAsync("nodeA", ct));
        Assert.Equal(7, await s.GetDepositLogCursorAsync("nodeB", ct));   // independent per node
        await s.SetDepositLogCursorAsync("nodeA", 99, ct);
        Assert.Equal(99, await s.GetDepositLogCursorAsync("nodeA", ct));
        Assert.Equal(7, await s.GetDepositLogCursorAsync("nodeB", ct));   // unaffected

        // Sweep jobs round-trip, update in place, and list
        Assert.Null(await s.GetSweepAsync("s1", ct));
        var sw = new SweepRecord { Id = "s1", UserId = "u", FromIdentity = "FROM", ToIdentity = "HOT", State = SweepState.Queued };
        await s.UpsertSweepAsync(sw, ct);
        Assert.Equal(SweepState.Queued, (await s.GetSweepAsync("s1", ct))!.State);
        sw.State = SweepState.Completed; sw.FinalHash = "swhash"; sw.Amount = 123;
        await s.UpsertSweepAsync(sw, ct);
        var sgot = await s.GetSweepAsync("s1", ct);
        Assert.Equal(SweepState.Completed, sgot!.State);
        Assert.Equal(123, sgot.Amount);
        Assert.Equal("swhash", sgot.FinalHash);
        Assert.Single(await s.GetSweepsAsync(ct));

        // Per-identity tick cursor
        Assert.Null(await s.GetCursorAsync("ID", ct));
        await s.SetCursorAsync("ID", 123, ct);
        Assert.Equal(123u, await s.GetCursorAsync("ID", ct));

        // Watches
        await s.AddWatchAsync(new WatchRecord("u", "ID"), ct);
        Assert.Single(await s.GetWatchesAsync(ct));
    }
}
