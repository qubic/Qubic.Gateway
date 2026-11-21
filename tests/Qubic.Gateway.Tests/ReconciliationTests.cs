using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Fix #1 (P0): restarting the gateway must never pay a withdrawal twice. On
/// resume, prior broadcast attempts are reconciled against chain truth before
/// any replacement is signed; and each attempt is persisted BEFORE it is
/// broadcast, so a crash can't leave an on-chain tx the gateway has no record of.
/// </summary>
public class ReconciliationTests
{
    private static (GatewayConfig cfg, FakeSource a, FakeSource b, TransactionSubmitter sub, MultiSourceVerifier v, TickProvider tp) Env(uint tick = 1100)
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 3, AutoResend = true, MaxResends = 3,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var a = new FakeSource(SourceKind.Rpc) { Tick = tick };
        var b = new FakeSource(SourceKind.Bob) { Tick = tick };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var sub = new TransactionSubmitter(v, tp, new FakeSigner(TestIds.New()), cfg);
        return (cfg, a, b, sub, v, tp);
    }

    private static async Task<WithdrawalRecord> WaitResolvedAsync(IStateStore store, string key)
    {
        for (int i = 0; i < 300; i++)
        {
            var w = await store.GetWithdrawalAsync(key, default);
            if (w is not null && w.State != TxState.Pending && w.ResolvedUtc is not null) return w;
            await Task.Delay(10);
        }
        throw new TimeoutException($"withdrawal {key} never resolved");
    }

    [Fact]
    public async Task Resume_adopts_a_prior_attempt_that_already_confirmed_and_does_not_resend()
    {
        var (cfg, a, b, sub, _, _) = Env();
        var store = new InMemoryStateStore();
        // A withdrawal left Pending by a crash — but its prior attempt actually LANDED.
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "k", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            Attempts = { new WithdrawalAttempt("prior1", 1000) }, AllHashes = { "prior1" }, FinalHash = "prior1", TargetTick = 1000
        }, default);
        a.SetTx("prior1", TxState.Confirmed); b.SetTx("prior1", TxState.Confirmed);

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "k");

        Assert.Equal(TxState.Confirmed, w.State);
        Assert.Equal("prior1", w.FinalHash);        // adopted the settled attempt
        Assert.Empty(a.Broadcasts);                 // ← NO second broadcast => no double-pay
        Assert.Empty(b.Broadcasts);
    }

    [Fact]
    public async Task Resume_signs_a_replacement_only_after_the_prior_attempt_is_a_verified_miss()
    {
        var (cfg, a, b, sub, _, _) = Env(tick: 1100);
        var store = new InMemoryStateStore();
        // Prior attempt targeted tick 1000; head is 1100 and no source ever saw it → a verified miss.
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "k", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            Attempts = { new WithdrawalAttempt("prior1", 1000) }, AllHashes = { "prior1" }, FinalHash = "prior1", TargetTick = 1000
        }, default);
        // The replacement confirms as soon as it is broadcast.
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "k");

        Assert.Equal(TxState.Confirmed, w.State);
        Assert.Single(a.Broadcasts);                // exactly one replacement sent
        Assert.NotEqual("prior1", w.FinalHash);     // a fresh tx, because the prior one verifiably missed
    }

    [Fact]
    public async Task Each_attempt_is_persisted_before_it_is_broadcast()
    {
        var (cfg, a, b, sub, _, _) = Env();
        var order = new List<string>();

        Task OnPrepared(string hash, uint tick, int attempt) { lock (order) order.Add("prepared:" + hash); return Task.CompletedTask; }
        a.OnBroadcast = s => { lock (order) order.Add("broadcast:" + s.Hash); a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };

        var res = await sub.SendAndConfirmAsync(TestIds.New(), 1, null, default, OnPrepared);

        Assert.Equal(TxState.Confirmed, res.State);
        Assert.Equal(2, order.Count);
        Assert.StartsWith("prepared:", order[0]);   // persisted first
        Assert.StartsWith("broadcast:", order[1]);  // broadcast second
        Assert.Equal(order[0].Split(':')[1], order[1].Split(':')[1]); // same hash
    }

    // ---- Fourth-round fix #2 (P1): every prior attempt resolved before resend ----
    [Fact]
    public async Task Reconcile_waits_for_an_older_still_pending_attempt_and_adopts_it_when_it_confirms()
    {
        var (cfg, a, b, sub, _, _) = Env(tick: 1100);
        // Older attempt p0 is still PENDING (seen, not final); newest p1 is absent.
        a.SetTx("p0", TxState.Pending); b.SetTx("p0", TxState.Pending);
        // p1 unknown => would be a verified miss on its own.
        // p0 confirms shortly after reconciliation starts tracking it.
        _ = Task.Run(async () => { await Task.Delay(60); a.SetTx("p0", TxState.Confirmed); b.SetTx("p0", TxState.Confirmed); });

        var result = await sub.ReconcileAsync(
            new[] { new WithdrawalAttempt("p0", 1000), new WithdrawalAttempt("p1", 1010) }, null, default);

        Assert.NotNull(result);
        Assert.Equal(TxState.Confirmed, result!.State);   // older attempt is honored, not ignored
        Assert.Equal("p0", result.FinalHash);
        Assert.Empty(a.Broadcasts);                        // ← never resent over a still-landing attempt
    }

    // ---- Fourth-round fix #3 (P2): resend count is monotonic across recovery ----
    [Fact]
    public async Task Recovery_never_lowers_the_persisted_resend_count()
    {
        var (cfg, a, b, sub, _, _) = Env(tick: 1100);
        var store = new InMemoryStateStore();
        // Legacy record that already did 5 resends; its single backfilled attempt p0 is
        // briefly Pending then confirms, so recovery tracks (firing progress at index 0)
        // and then adopts it. The persisted Resends must never drop below 5.
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "mono", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            FinalHash = "p0", TargetTick = 1000, Resends = 5
        }, default);
        a.SetTx("p0", TxState.Pending); b.SetTx("p0", TxState.Pending);
        _ = Task.Run(async () => { await Task.Delay(60); a.SetTx("p0", TxState.Confirmed); b.SetTx("p0", TxState.Confirmed); });

        var seen = new List<int>();
        var svc = new WithdrawalService(sub, store, cfg);
        svc.OnStatusChanged += r => { lock (seen) seen.Add(r.Resends); };
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "mono");

        Assert.Equal(TxState.Confirmed, w.State);
        Assert.True(w.Resends >= 5, $"final Resends={w.Resends}");
        lock (seen) Assert.All(seen, r => Assert.True(r >= 5, $"saw Resends={r} during recovery (reset below carried-forward 5)"));
    }

    [Fact]
    public async Task Reconcile_returns_failed_for_a_prior_included_but_failed_attempt()
    {
        var (cfg, a, b, sub, _, _) = Env();
        a.SetTx("prior1", TxState.Failed); b.SetTx("prior1", TxState.Failed);

        var result = await sub.ReconcileAsync(new[] { new WithdrawalAttempt("prior1", 1000) }, null, default);

        Assert.NotNull(result);
        Assert.Equal(TxState.Failed, result!.State);  // terminal; must not be resent
        Assert.Empty(a.Broadcasts);
    }

    // ---- Second-round fix #1 (P0): legacy records with no Attempts list ----
    [Fact]
    public async Task Resume_reconciles_a_legacy_record_from_FinalHash_and_does_not_double_pay()
    {
        var (cfg, a, b, sub, _, _) = Env();
        var store = new InMemoryStateStore();
        // A record written BEFORE the Attempts field existed: it has FinalHash +
        // TargetTick but an EMPTY Attempts list. Its prior attempt actually landed.
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "legacy", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            FinalHash = "prior1", TargetTick = 1000   // NOTE: no Attempts entry
        }, default);
        a.SetTx("prior1", TxState.Confirmed); b.SetTx("prior1", TxState.Confirmed);

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "legacy");

        Assert.Equal(TxState.Confirmed, w.State);
        Assert.Equal("prior1", w.FinalHash);   // adopted the legacy attempt via backfill
        Assert.Empty(a.Broadcasts);            // ← NO fresh broadcast => no double-pay on upgrade
        Assert.Empty(b.Broadcasts);
    }

    // ---- Second-round fix #3 (P1): resume honors the resend policy ----
    [Fact]
    public async Task Resume_does_not_resend_when_the_resend_budget_is_already_spent()
    {
        // MaxResends=1 → budget is initial(0) + 1 resend = indices 0,1. A record that
        // already broadcast attempts at indices 0,1,2 (3 attempts) is over budget.
        var (_, a, b, _, _, _) = Env();   // reuse the fakes; build a tight-budget config below
        var cfg1 = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 3, AutoResend = true, MaxResends = 1,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var subTight = new TransactionSubmitter(new MultiSourceVerifier(new[] { a, b }, cfg1),
            new TickProvider(new MultiSourceVerifier(new[] { a, b }, cfg1), cfg1) { AutoOffset = false, ManualOffset = 3 },
            new FakeSigner(TestIds.New()), cfg1);
        var store = new InMemoryStateStore();
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "spent", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            Attempts =
            {
                new WithdrawalAttempt("p0", 1000), new WithdrawalAttempt("p1", 1010), new WithdrawalAttempt("p2", 1020)
            },
            FinalHash = "p2", TargetTick = 1020
        }, default);
        // All prior attempts verifiably missed (head 1100, none ever seen).

        var svc = new WithdrawalService(subTight, store, cfg1);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "spent");

        Assert.Equal(TxState.Expired, w.State);   // budget spent → Expired, not resent
        Assert.Empty(a.Broadcasts);               // ← no replacement broadcast past MaxResends
    }

    // ---- Third-round fix #3 (P1): legacy no-evidence records are held ----
    [Fact]
    public async Task Resume_holds_a_legacy_record_with_no_attempt_evidence_instead_of_broadcasting()
    {
        var (cfg, a, b, sub, _, _) = Env();
        var store = new InMemoryStateStore();
        // Pre-upgrade record (Schema 0), Pending, NO attempts and NO hash: the old
        // version could have crashed after broadcast before recording the hash, so
        // its on-chain status is unknown. Must be HELD, not re-broadcast.
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "legacy-noevidence", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending
            // Schema defaults to 0; no Attempts; no FinalHash
        }, default);

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        await Task.Delay(50);

        var w = await store.GetWithdrawalAsync("legacy-noevidence", default);
        Assert.True(w!.HeldForReconciliation);   // flagged for manual reconciliation
        Assert.Equal(TxState.Pending, w.State);  // not resolved, not paid
        Assert.Empty(a.Broadcasts);              // ← never re-broadcast
        Assert.Empty(b.Broadcasts);
    }

    [Fact]
    public async Task Resume_sends_a_current_engine_record_with_no_attempts_as_fresh()
    {
        // Control: a current-engine record (Schema = CurrentSchema) with no attempts
        // provably never reached broadcast (hash is persisted before broadcast), so
        // it is safe to send fresh — NOT held.
        var (cfg, a, b, sub, _, _) = Env(tick: 1000);
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var store = new InMemoryStateStore();
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "fresh", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            Schema = WithdrawalRecord.CurrentSchema
        }, default);

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "fresh");

        Assert.Equal(TxState.Confirmed, w.State);
        Assert.False(w.HeldForReconciliation);
        Assert.Single(a.Broadcasts);
    }

    // ---- Third-round fix #3 (P2): legacy Resends count is carried forward ----
    [Fact]
    public async Task Resume_respects_a_legacy_records_already_spent_resend_count()
    {
        // Pre-upgrade record: one hash (FinalHash) but a persisted Resends that already
        // reached the budget. Backfill reconstructs ONE attempt, but the budget check
        // must use the carried-forward Resends — otherwise it looks like a 1-attempt
        // record and gets a whole fresh budget.
        var (cfg, a, b, sub, _, _) = Env();   // MaxResends = 3
        var store = new InMemoryStateStore();
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "legacy-spent", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            FinalHash = "p-last", TargetTick = 1000, Resends = 3   // already used initial + 3 resends
            // no Attempts entry (legacy)
        }, default);
        // Prior attempt verifiably missed (head 1100, never seen).

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "legacy-spent");

        Assert.Equal(TxState.Expired, w.State);   // budget already spent → not resent
        Assert.Empty(a.Broadcasts);               // ← no replacement broadcast
    }

    [Fact]
    public async Task Resume_does_not_resend_when_auto_resend_is_off()
    {
        var a = new FakeSource(SourceKind.Rpc) { Tick = 1100 };
        var b = new FakeSource(SourceKind.Bob) { Tick = 1100 };
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
            AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 3, AutoResend = false, MaxResends = 3,
            TrackPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var sub = new TransactionSubmitter(v, new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 },
            new FakeSigner(TestIds.New()), cfg);
        var store = new InMemoryStateStore();
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "noauto", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            Attempts = { new WithdrawalAttempt("p0", 1000) }, FinalHash = "p0", TargetTick = 1000
        }, default);

        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(default);
        var w = await WaitResolvedAsync(store, "noauto");

        Assert.Equal(TxState.Expired, w.State);   // auto-resend off → a missed attempt is not resent
        Assert.Empty(a.Broadcasts);
    }
}
