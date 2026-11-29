using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>
/// Regression tests for the QG-SEC-2026-001 audit fixes. Each behavioral test is written to FAIL
/// against the pre-fix code (the assertion names say how), so a future regression is caught.
///
/// Headline fix is SEC-016: a graceful shutdown (cooperative cancellation) must NOT finalize an
/// in-flight withdrawal as Failed and emit a settlement webhook — the signed tx may still land, so
/// an integrator acting on withdrawal.failed would double-credit. Cancellation leaves the record
/// Pending to be reconciled on the next start.
/// </summary>
public class SecurityAuditTests
{
    private static GatewayConfig Cfg(TimeSpan? trackMax = null, bool rejectUnderfunded = false) => new()
    {
        RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2, TickAgreementTolerance = 3,
        AutoTickOffset = false, TickOffset = 3, ExpiryGraceTicks = 3, AutoResend = true, MaxResends = 3,
        TrackPollInterval = TimeSpan.FromMilliseconds(20),
        TrackMaxDuration = trackMax ?? TimeSpan.FromMinutes(10),
        RejectUnderfundedWithdrawals = rejectUnderfunded
    };

    private static (FakeSource a, FakeSource b, TransactionSubmitter sub, FakeSigner signer) Env(GatewayConfig cfg, uint tick = 1000)
    {
        var a = new FakeSource(SourceKind.Rpc) { Tick = tick };
        var b = new FakeSource(SourceKind.Bob) { Tick = tick };
        var v = new MultiSourceVerifier(new[] { a, b }, cfg);
        var tp = new TickProvider(v, cfg) { AutoOffset = false, ManualOffset = 3 };
        var signer = new FakeSigner(TestIds.New());
        var sub = new TransactionSubmitter(v, tp, signer, cfg);
        return (a, b, sub, signer);
    }

    // ---- SEC-016: shutdown during an in-flight withdrawal -------------------------------------

    [Fact]
    public async Task Shutdown_during_an_in_flight_withdrawal_leaves_it_Pending_with_no_settlement_event()
    {
        var cfg = Cfg();
        var (_, _, sub, signer) = Env(cfg);
        var store = new InMemoryStateStore();
        using var appToken = new CancellationTokenSource();

        // Hold the withdrawal in-flight at the signing step, then "shut down" by cancelling the
        // app-lifetime (background) token — exactly what EngineRunner.StopAsync does.
        var reachedSigning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signer.BeforeSign = async () => { reachedSigning.TrySetResult(); await Task.Delay(Timeout.Infinite, appToken.Token); };

        var svc = new WithdrawalService(sub, store, cfg);
        svc.UseBackgroundToken(appToken.Token);
        await svc.WithdrawAsync("k", TestIds.New().Identity, 10, default);
        await reachedSigning.Task; // the fire-and-forget execution is now in-flight

        appToken.Cancel(); // graceful shutdown

        // The record must STAY Pending with no resolution and no outbox event. (Pre-fix: the generic
        // catch finalized it Failed and emitted a durable withdrawal.failed event.) Assert the
        // invariant holds across a window so a late finalize would still be caught.
        for (int i = 0; i < 40; i++)
        {
            var w = await store.GetWithdrawalAsync("k", default);
            Assert.Equal(TxState.Pending, w!.State);          // ← never fabricated to Failed by cancellation
            Assert.Null(w.ResolvedUtc);                       // ← not finalized
            Assert.Empty(await store.GetUndeliveredOutboxAsync(default)); // ← no withdrawal.failed webhook
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_genuine_failure_still_finalizes_as_Failed_with_a_settlement_event()
    {
        // Control: the new cancellation catch must NOT swallow real failures. A non-cancellation
        // exception on the money path still resolves the withdrawal and emits the event.
        var cfg = Cfg();
        var (_, _, sub, signer) = Env(cfg);
        var store = new InMemoryStateStore();
        signer.BeforeSign = () => Task.FromException(new InvalidOperationException("boom"));

        var svc = new WithdrawalService(sub, store, cfg);
        svc.UseBackgroundToken(CancellationToken.None);
        await svc.WithdrawAsync("k", TestIds.New().Identity, 10, default);

        WithdrawalRecord w = await WaitAsync(store, "k", r => r.State != TxState.Pending);
        Assert.Equal(TxState.Failed, w.State);
        Assert.NotNull(w.ResolvedUtc);
        var outbox = await store.GetUndeliveredOutboxAsync(default);
        Assert.Contains(outbox, e => e.Type == "withdrawal.failed");
    }

    [Fact]
    public async Task Resume_interrupted_by_shutdown_leaves_the_record_Pending()
    {
        // A crash-recovery resume that is cancelled mid-reconciliation must also stay Pending
        // (pre-fix: ResumeOneAsync's generic catch finalized it Failed).
        var cfg = Cfg();
        var (a, b, sub, _) = Env(cfg, tick: 1000); // head 1000 < prior target 1000+grace → never a verified miss
        var store = new InMemoryStateStore();
        await store.UpsertWithdrawalAsync(new WithdrawalRecord
        {
            IdempotencyKey = "r", ToIdentity = TestIds.New().Identity, Amount = 10, State = TxState.Pending,
            Attempts = { new WithdrawalAttempt("p0", 1000) }, AllHashes = { "p0" }, FinalHash = "p0", TargetTick = 1000,
            Schema = WithdrawalRecord.CurrentSchema
        }, default);
        a.SetTx("p0", TxState.Pending); b.SetTx("p0", TxState.Pending); // seen-but-unresolved → reconcile blocks

        using var appToken = new CancellationTokenSource();
        var svc = new WithdrawalService(sub, store, cfg);
        await svc.ResumePendingAsync(appToken.Token);
        await Task.Delay(60); // let reconciliation start blocking in TrackToOutcome
        appToken.Cancel();

        for (int i = 0; i < 30; i++)
        {
            var w = await store.GetWithdrawalAsync("r", default);
            Assert.Equal(TxState.Pending, w!.State);  // ← cancellation never finalizes a resumed record
            Assert.Null(w.ResolvedUtc);
            Assert.Empty(await store.GetUndeliveredOutboxAsync(default));
            Assert.Empty(a.Broadcasts);               // ← and never resends over a still-tracked attempt
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_source_stuck_ambiguous_while_ticks_progress_trips_the_indeterminate_cap()
    {
        // SEC-016 companion: the chain keeps ticking forward but a source serves the tx as Pending
        // forever, so neither a confirm nor a provable miss ever forms. The cap (measured over tick
        // PROGRESSION) stops the otherwise-infinite poll loop and surfaces an indeterminate result.
        var cfg = Cfg(trackMax: TimeSpan.FromMilliseconds(100));
        var (a, b, sub, _) = Env(cfg, tick: 1000);
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Pending); b.SetTx(s.Hash, TxState.Pending); }; // perpetually ambiguous

        using var stop = new CancellationTokenSource();
        var pump = Task.Run(async () => { while (!stop.IsCancellationRequested) { a.Advance(2); b.Advance(2); await Task.Delay(10); } });

        await Assert.ThrowsAsync<TrackingIndeterminateException>(
            () => sub.SendAndConfirmAsync(TestIds.New(), 1, null, default));
        stop.Cancel();
    }

    [Fact]
    public async Task A_halted_chain_never_trips_the_cap_the_gateway_just_waits()
    {
        // The user's epoch-transition case: while the head does NOT advance (network halted / sources
        // disagreeing), the cap accrues nothing, so tracking keeps WAITING — it must not give up.
        var cfg = Cfg(trackMax: TimeSpan.FromMilliseconds(100));
        var (a, b, sub, _) = Env(cfg, tick: 1000); // head FROZEN at 1000 — no Advance anywhere
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Pending); b.SetTx(s.Hash, TxState.Pending); };

        using var cts = new CancellationTokenSource();
        var call = sub.SendAndConfirmAsync(TestIds.New(), 1, null, cts.Token);
        var done = await Task.WhenAny(call, Task.Delay(500)); // 5x the cap

        Assert.NotSame(call, done); // still tracking after 5x the cap — a halt is not "indeterminate"
        cts.Cancel();
        try { await call; } catch (OperationCanceledException) { }
    }

    // ---- Underfunding guard (QG_REJECT_UNDERFUNDED), default off -----------------------------

    [Fact]
    public async Task Underfunded_withdrawal_is_rejected_when_the_guard_is_on()
    {
        var cfg = Cfg(rejectUnderfunded: true);
        var (a, b, sub, _) = Env(cfg);
        a.Balance = 50; b.Balance = 50;                 // quorum-verified hot balance = 50
        var store = new InMemoryStateStore();
        var svc = new WithdrawalService(sub, store, cfg);
        svc.UseBackgroundToken(CancellationToken.None);

        await Assert.ThrowsAsync<InsufficientBalanceException>(
            () => svc.WithdrawAsync("k", TestIds.New().Identity, 100, default));
        Assert.Null(await store.GetWithdrawalAsync("k", default)); // key NOT claimed → a retry after top-up works
        Assert.Empty(a.Broadcasts);                                // nothing signed/broadcast
    }

    [Fact]
    public async Task Underfunded_withdrawal_is_accepted_when_the_guard_is_off()
    {
        // Default behavior: no pre-check — the request is accepted and the chain decides (moneyFlew=false).
        var cfg = Cfg(); // guard off
        var (a, b, sub, _) = Env(cfg);
        a.Balance = 50; b.Balance = 50;
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); }; // resolve the bg task
        var svc = new WithdrawalService(sub, store: new InMemoryStateStore(), cfg);
        svc.UseBackgroundToken(CancellationToken.None);

        var rec = await svc.WithdrawAsync("k", TestIds.New().Identity, 100, default);
        Assert.Equal(TxState.Pending, rec.State); // accepted, not rejected
    }

    [Fact]
    public async Task Sufficient_balance_passes_the_guard()
    {
        var cfg = Cfg(rejectUnderfunded: true);
        var (a, b, sub, _) = Env(cfg);
        a.Balance = 100; b.Balance = 100;
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var svc = new WithdrawalService(sub, store: new InMemoryStateStore(), cfg);
        svc.UseBackgroundToken(CancellationToken.None);

        var rec = await svc.WithdrawAsync("k", TestIds.New().Identity, 100, default);
        Assert.Equal(TxState.Pending, rec.State);
    }

    [Fact]
    public async Task An_unverifiable_balance_never_blocks_even_with_the_guard_on()
    {
        // Sources disagree on the balance → not quorum-verified. The guard is advisory, so it must
        // NOT block (a source hiccup can't take withdrawals offline); the chain stays the backstop.
        var cfg = Cfg(rejectUnderfunded: true);
        var (a, b, sub, _) = Env(cfg);
        a.Balance = 50; b.Balance = 999;               // disagree → VerifyBalance not Accepted
        a.OnBroadcast = s => { a.SetTx(s.Hash, TxState.Confirmed); b.SetTx(s.Hash, TxState.Confirmed); };
        var svc = new WithdrawalService(sub, store: new InMemoryStateStore(), cfg);
        svc.UseBackgroundToken(CancellationToken.None);

        var rec = await svc.WithdrawAsync("k", TestIds.New().Identity, 100, default);
        Assert.Equal(TxState.Pending, rec.State); // accepted despite 100 > 50, because balance couldn't be verified
    }

    private static async Task<WithdrawalRecord> WaitAsync(IStateStore store, string key, Func<WithdrawalRecord, bool> until, int timeoutMs = 2000)
    {
        for (int i = 0; i < timeoutMs / 10; i++)
        {
            var w = await store.GetWithdrawalAsync(key, default);
            if (w is not null && until(w)) return w;
            await Task.Delay(10);
        }
        throw new TimeoutException($"withdrawal {key} never reached the expected state");
    }

    // ---- SEC-015: constant-time secret comparison --------------------------------------------

    [Theory]
    [InlineData("secret-key-123", "secret-key-123", true)]
    [InlineData("secret-key-123", "secret-key-124", false)]
    [InlineData("short", "a-much-longer-value", false)]  // different lengths must not match
    [InlineData("", "", true)]
    [InlineData("x", "", false)]
    public void Secret_comparison_matches_exactly(string provided, string expected, bool shouldMatch)
        => Assert.Equal(shouldMatch, SecretComparer.Equals(provided, expected));

    [Fact]
    public void Secret_comparison_is_null_safe() => Assert.False(SecretComparer.Equals(null, "x"));

    // ---- SEC-005: webhook secret guard -------------------------------------------------------

    [Fact]
    public void Webhook_url_without_a_secret_is_refused()
        => Assert.NotNull(WebhookSecretPolicy.Validate("https://hooks.example/x", ""));

    [Fact]
    public void Webhook_url_with_a_too_short_secret_is_refused()
        => Assert.NotNull(WebhookSecretPolicy.Validate("https://hooks.example/x", "short"));

    [Fact]
    public void Webhook_url_with_an_adequate_secret_is_allowed()
        => Assert.Null(WebhookSecretPolicy.Validate("https://hooks.example/x", new string('s', 32)));

    [Fact]
    public void No_webhook_url_needs_no_secret()
        => Assert.Null(WebhookSecretPolicy.Validate(null, null));

    // ---- SEC-007 / SEC-017: input bounds -----------------------------------------------------

    [Fact]
    public void Oversized_userId_is_rejected()
        => Assert.NotNull(InputLimits.ValidateUserId(new string('u', InputLimits.MaxUserIdLength + 1)));

    [Fact]
    public void Oversized_idempotency_key_is_rejected()
        => Assert.NotNull(InputLimits.ValidateIdempotencyKey(new string('k', InputLimits.MaxIdempotencyKeyLength + 1)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(InputLimits.MaxAmount + 1)]
    public void Out_of_range_amounts_are_rejected(long amount) => Assert.NotNull(InputLimits.ValidateAmount(amount));

    [Fact]
    public void A_sane_amount_and_ids_pass()
    {
        Assert.Null(InputLimits.ValidateAmount(1_000));
        Assert.Null(InputLimits.ValidateUserId("user-42"));
        Assert.Null(InputLimits.ValidateIdempotencyKey("idem-42"));
    }

    // ---- SEC-017: the signer refuses an absurd amount regardless of the optional ceiling ------

    [Fact]
    public void Signer_refuses_an_absurd_amount_even_with_no_configured_ceiling()
    {
        var hot = TestIds.New().Identity;
        var auth = SignAuthorizationPolicy.Authorize(SignRole.Hot, hot, TestIds.New().Identity, InputLimits.MaxAmount + 1, maxAmount: 0);
        Assert.False(auth.Allowed);
    }

    // ---- SEC-011: legal-but-risky config is surfaced as a warning ----------------------------

    [Fact]
    public void Single_source_quorum_produces_a_startup_warning()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        Assert.Contains(cfg.SafetyWarnings(), w => w.Contains("MinAgreeingSources=1"));
    }

    [Fact]
    public void A_healthy_quorum_produces_no_quorum_warning()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = new[] { "a" }, MinAgreeingSources = 2 };
        Assert.DoesNotContain(cfg.SafetyWarnings(), w => w.Contains("MinAgreeingSources"));
    }
}
