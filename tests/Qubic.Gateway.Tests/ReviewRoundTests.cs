using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Qubic.Gateway.Host;
using Qubic.Rpc.Models;
using Xunit;

namespace Qubic.Gateway.Tests;

/// <summary>Regression tests for the end-to-end review round (durability, pagination,
/// webhook recovery, subscription-loop race, quorum dedup, health staleness).</summary>
public class ReviewRoundTests
{
    // ---- F1 (P1): RPC identity-history must be read across ALL pages, within the
    //      archive's hard limits (size ≤ 1000, offset/total capped at 10000) ----
    [Fact]
    public async Task Rpc_paging_reads_every_page_so_a_later_page_deposit_is_not_missed()
    {
        var id = TestIds.New();
        var page0 = new List<TransactionInfo> { Row("a", id, 1, 100), Row("b", id, 1, 101) };
        var page1 = new List<TransactionInfo> { Row("c", id, 1, 102), Row("TARGET", id, 42, 103) }; // only on page 2
        int calls = 0; uint maxSize = 0;

        var transfers = await RpcChainSource.ReadTransfersAsync(id, 0, 1000, (lo, hi, offset, size, ct) =>
        {
            calls++; maxSize = Math.Max(maxSize, size);
            IReadOnlyList<TransactionInfo> rows = offset == 0 ? page0 : offset == 2 ? page1 : new List<TransactionInfo>();
            return Task.FromResult((rows, total: 4u)); // 4 matching rows across two pages
        }, FailIfTickQueried, default);

        Assert.True(calls >= 2, "must request more than the first page");
        Assert.Equal(4, transfers.Count);
        Assert.Contains(transfers, t => t.TxHash == "TARGET" && t.Amount == 42); // the deposit beyond page 1
        Assert.True(maxSize <= 1000, "must never request more than the archive's max page size (1000)");
    }

    [Fact]
    public async Task Rpc_paging_fails_when_a_page_is_empty_before_the_reported_total()
    {
        // An EXACT (sub-cap) total of 1000 but only 2 rows ever return → a truncated/inconsistent
        // response. It must FAIL (so the cursor is not advanced past unseen transfers), not be
        // silently treated as a complete scan.
        var id = TestIds.New();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RpcChainSource.ReadTransfersAsync(id, 0, 100, (lo, hi, offset, size, ct) =>
            {
                IReadOnlyList<TransactionInfo> rows = offset == 0
                    ? new List<TransactionInfo> { Row("a", id, 1, 1), Row("b", id, 1, 2) }
                    : new List<TransactionInfo>();                 // empty at offset 2, total claims 1000
                return Task.FromResult((rows, total: 1000u));
            }, FailIfTickQueried, default));
    }

    [Fact]
    public async Task Rpc_paging_splits_a_capped_range_so_transfers_beyond_the_cap_are_not_lost()
    {
        // The archive caps hits.total and offset at 10000, so a range with more matching rows
        // than the cap can appear "complete" at 10000 while older transfers remain unread. The
        // reader must bisect the tick range and read each half — which is the only way to reach
        // a transfer that lives past the cap.
        var id = TestIds.New();
        uint maxSize = 0; bool subRangeQueried = false;

        var transfers = await RpcChainSource.ReadTransfersAsync(id, 0, 100, (lo, hi, offset, size, ct) =>
        {
            maxSize = Math.Max(maxSize, size);
            if (lo == 0 && hi == 100)
            {
                // Full range: total pinned at the 10000 cap; pages only reach offset 10000.
                IReadOnlyList<TransactionInfo> rows = offset < 10000
                    ? Enumerable.Range(0, (int)size).Select(i => Row($"g{offset}-{i}", id, 1, 50)).ToList()
                    : new List<TransactionInfo>();
                return Task.FromResult((rows, total: 10000u));
            }
            // A sub-range (after the split): exact, small, and the lower half carries the TARGET
            // that was unreachable past the cap in the full range.
            subRangeQueried = true;
            bool lowerHalfFirstPage = offset == 0 && hi <= 50;
            IReadOnlyList<TransactionInfo> sub = lowerHalfFirstPage
                ? new List<TransactionInfo> { Row("TARGET", id, 42, 10) }
                : new List<TransactionInfo>();
            return Task.FromResult((sub, total: (uint)(lowerHalfFirstPage ? 1 : 0)));
        }, FailIfTickQueried, default);

        Assert.True(subRangeQueried, "a capped range must be split into sub-ranges");
        Assert.Contains(transfers, t => t.TxHash == "TARGET");       // recovered only via the split
        Assert.True(maxSize <= 1000, "must never request more than the archive's max page size (1000)");
    }

    // ---- F3 (P1): a webhook request timeout must be a retryable failure, never escape ----
    [Fact]
    public async Task Webhook_request_timeout_returns_false_instead_of_throwing()
    {
        using var http = new HttpClient(new DelayHandler(TimeSpan.FromSeconds(30)))
        {
            Timeout = TimeSpan.FromMilliseconds(40) // forces a TaskCanceledException (an OCE) not tied to our token
        };
        var disp = new WebhookDispatcher(new SingleClientFactory(http), Config(new()
        {
            ["QG_WEBHOOK_URL"] = "http://webhook.invalid/hook",
            ["QG_WEBHOOK_SECRET"] = "secret"
        }), NullLogger<WebhookDispatcher>.Instance);

        // Worker token is NOT cancelled — this is a request timeout, which must be swallowed
        // and reported as a retryable failure (pre-fix: the OCE escaped the dispatcher).
        var ok = await disp.TryDeliverAsync("deposit.credited", "evt-1", "{}", ct: CancellationToken.None);
        Assert.False(ok);
    }

    // ---- F4 (P1): registering a watch (resubscribe) must never crash a subscribe loop ----
    [Fact]
    public async Task Resubscribe_race_never_reads_a_disposed_token()
    {
        var mon = NewMonitor();
        using var outer = new CancellationTokenSource();
        var stop = false;
        Exception? caught = null;

        var signaller = Task.Run(() => { while (!Volatile.Read(ref stop)) mon.SignalResubscribeForTest(); });
        var linker = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 200_000 && !Volatile.Read(ref stop); i++)
                {
                    var (_, linked) = mon.LinkResubToken(outer.Token); // must not throw ObjectDisposedException
                    linked.Dispose();
                }
            }
            catch (Exception ex) { caught = ex; }
        });

        await linker;
        Volatile.Write(ref stop, true);
        await signaller;
        Assert.Null(caught);
    }

    // ---- F7 (P2): duplicate verification endpoints must not inflate the quorum ----
    [Fact]
    public void Duplicate_bob_endpoints_are_collapsed_to_one_source()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "https://rpc.qubic.org",
            BobUrls = new[] { "https://bob.one/", "https://bob.one", "HTTPS://BOB.ONE", "https://bob.two" },
            MinAgreeingSources = 1
        };
        var engine = new GatewayEngine(cfg, new DisabledSigner(), new InMemoryStateStore());
        // 1 RPC + exactly 2 DISTINCT Bobs (the three spellings of bob.one collapse to one).
        Assert.Equal(3, engine.Sources.Count);
    }

    [Theory]
    [InlineData("https://bob.one/", "https://bob.one")]
    [InlineData("https://BOB.one", "https://bob.one/")]
    [InlineData("http://h:80/p/", "http://h/p")]
    public void NormalizeEndpoint_treats_trivial_variants_as_equal(string a, string b)
        => Assert.Equal(GatewayEngine.NormalizeEndpoint(a), GatewayEngine.NormalizeEndpoint(b));

    // ---- F8 (P2): /health must not trust a stale cached consensus ----
    [Fact]
    public async Task Tick_cached_consensus_reports_its_freshness()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        var tp = new TickProvider(new MultiSourceVerifier(new[] { src }, cfg), cfg);

        Assert.False(tp.IsLastFresh(TimeSpan.FromMinutes(1))); // nothing read yet → not fresh (health must do a live read)
        await tp.GetConsensusAsync(default);
        Assert.True(tp.IsLastFresh(TimeSpan.FromMinutes(1)));  // just read → fresh
        Assert.False(tp.IsLastFresh(TimeSpan.FromMilliseconds(-1))); // any positive age exceeds a negative window → stale
    }

    // ---- F6 (P2): a sweep interrupted by a restart gets a definitive terminal status ----
    [Fact]
    public async Task Interrupted_sweeps_are_marked_on_restart()
    {
        var store = new InMemoryStateStore();
        await store.UpsertSweepAsync(new SweepRecord { Id = "run", UserId = "u", FromIdentity = "F", ToIdentity = "H", State = SweepState.Running }, default);
        await store.UpsertSweepAsync(new SweepRecord { Id = "q", UserId = "u", FromIdentity = "F", ToIdentity = "H", State = SweepState.Queued }, default);
        await store.UpsertSweepAsync(new SweepRecord { Id = "done", UserId = "u", FromIdentity = "F", ToIdentity = "H", State = SweepState.Completed }, default);

        var cfg = new GatewayConfig { RpcUrl = "https://rpc.qubic.org", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        var engine = new GatewayEngine(cfg, new DisabledSigner(), store);

        await engine.RecoverInterruptedSweepsAsync(default);

        Assert.Equal(SweepState.Interrupted, (await store.GetSweepAsync("run", default))!.State);  // in-flight → Interrupted
        Assert.Equal(SweepState.Interrupted, (await store.GetSweepAsync("q", default))!.State);    // queued → Interrupted
        Assert.Equal(SweepState.Completed, (await store.GetSweepAsync("done", default))!.State);   // terminal → untouched
        Assert.NotNull((await store.GetSweepAsync("run", default))!.ResolvedUtc);
    }

    // M2: one sweep per address at a time (duplicate concurrent sweeps re-drain the balance).
    [Fact]
    public void A_second_sweep_of_the_same_address_is_rejected_until_the_first_releases()
    {
        var cfg = new GatewayConfig { RpcUrl = "https://rpc.qubic.org", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        var engine = new GatewayEngine(cfg, new DisabledSigner(), new InMemoryStateStore());

        Assert.True(engine.TryBeginSweep("ADDR_A"));    // first claim wins
        Assert.False(engine.TryBeginSweep("ADDR_A"));   // concurrent second is blocked
        Assert.True(engine.TryBeginSweep("ADDR_B"));    // a DIFFERENT address is unaffected

        engine.EndSweep("ADDR_A");
        Assert.True(engine.TryBeginSweep("ADDR_A"));     // released → a fresh sweep may begin
    }

    [Fact]
    public async Task Rpc_narrow_range_reads_per_tick_not_via_the_rejected_history_query()
    {
        // The identity-history range query rejects a range "of size 0 or 1". A 2-tick window
        // [N, N+1] (size 1) must therefore be read tick-by-tick, never via the range query —
        // otherwise an RPC-only catch-up can get stuck on it.
        var id = TestIds.New();
        int pageCalls = 0; var tickCalls = new List<uint>();

        var transfers = await RpcChainSource.ReadTransfersAsync(id, 500, 501,
            fetchPage: (lo, hi, off, size, ct) => { pageCalls++; return Task.FromResult(((IReadOnlyList<TransactionInfo>)new List<TransactionInfo>(), 0u)); },
            fetchTick: (tick, ct) =>
            {
                tickCalls.Add(tick);
                IReadOnlyList<TransactionInfo> rows = tick == 501
                    ? new List<TransactionInfo> { Row("HIT", id, 9, 501), Row("other", TestIds.New(), 5, 501) }
                    : new List<TransactionInfo>();
                return Task.FromResult(rows);
            }, default);

        Assert.Equal(0, pageCalls);                                   // MUST NOT use the range query
        Assert.Equal(new uint[] { 500, 501 }, tickCalls.ToArray());   // one query per tick, inclusive
        Assert.Contains(transfers, t => t.TxHash == "HIT" && t.Amount == 9);
        Assert.DoesNotContain(transfers, t => t.TxHash == "other");   // filtered to THIS identity locally
    }

    [Fact]
    public async Task Rpc_single_tick_range_reads_only_that_tick()
    {
        var id = TestIds.New(); var tickCalls = new List<uint>();
        var transfers = await RpcChainSource.ReadTransfersAsync(id, 700, 700,
            fetchPage: (lo, hi, off, size, ct) => throw new InvalidOperationException("history range must not be queried for a single tick"),
            fetchTick: (tick, ct) => { tickCalls.Add(tick); return Task.FromResult<IReadOnlyList<TransactionInfo>>(new List<TransactionInfo> { Row("T", id, 3, 700) }); },
            default);
        Assert.Equal(new uint[] { 700 }, tickCalls.ToArray());
        Assert.Contains(transfers, t => t.TxHash == "T");
    }

    // ---- F2 (P2): subscription-mode readiness must track DISCOVERY, not just the promote loop ----
    [Fact]
    public void Subscription_readiness_is_down_when_all_streams_are_down_even_if_the_promote_loop_ticks()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = new[] { "https://bob.one" }, MinAgreeingSources = 1,
            DepositMode = DepositDetectionMode.Subscription
        };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1 };
        var verifier = new MultiSourceVerifier(new[] { src }, cfg);
        var mon = new DepositMonitor(verifier, new TickProvider(verifier, cfg), new InMemoryStateStore(), cfg,
            bobNodes: new[] { "bob1" });

        mon.MarkProgressForTest();                 // promote loop is alive...
        Assert.True(mon.IsProgressing(TimeSpan.FromMinutes(1)));
        Assert.True(mon.UsesSubscriptionDiscovery);
        Assert.False(mon.IsDiscoveryHealthy());    // ...but NO stream is connected → discovery down

        mon.SetNodeConnectedForTest("bob1", true);
        Assert.True(mon.IsDiscoveryHealthy());      // a live stream → discovery up
        mon.SetNodeConnectedForTest("bob1", false);
        Assert.False(mon.IsDiscoveryHealthy());     // every stream down again → discovery down
    }

    [Fact]
    public void Polling_mode_discovery_is_healthy_without_subscription_streams()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1 };
        var verifier = new MultiSourceVerifier(new[] { src }, cfg);
        var mon = new DepositMonitor(verifier, new TickProvider(verifier, cfg), new InMemoryStateStore(), cfg);

        Assert.False(mon.UsesSubscriptionDiscovery);   // no Bob nodes → polling
        Assert.True(mon.IsDiscoveryHealthy());         // the scan loop IS discovery (covered by the heartbeat)
    }

    [Fact]
    public void Explicit_subscription_mode_with_no_bob_nodes_falls_back_to_polling()
    {
        // Subscription needs streams to subscribe to; with none, there is no live discovery
        // path. The monitor must run polling (and report so), not subscription-with-zero-streams
        // that /health would wrongly treat as healthy.
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1,
            DepositMode = DepositDetectionMode.Subscription // explicit, but nothing to subscribe to
        };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1 };
        var verifier = new MultiSourceVerifier(new[] { src }, cfg);
        var mon = new DepositMonitor(verifier, new TickProvider(verifier, cfg), new InMemoryStateStore(), cfg,
            bobNodes: Array.Empty<string>());

        Assert.Equal(DepositDetectionMode.Polling, mon.EffectiveMode); // coerced to polling
        Assert.False(mon.UsesSubscriptionDiscovery);
        Assert.True(mon.IsDiscoveryHealthy());                         // polling scan loop is the discovery path
    }

    // ---- F3 (P2): a verified-zero balance must be distinct from an UNVERIFIABLE one ----
    [Theory]
    [InlineData(false, 0, SweepPreflight.BalanceUnavailable)]   // sources down → retryable, NOT "nothing to sweep"
    [InlineData(false, 100, SweepPreflight.BalanceUnavailable)] // disputed → retryable
    [InlineData(true, 0, SweepPreflight.NothingToSweep)]        // verified zero → terminal
    [InlineData(true, -5, SweepPreflight.NothingToSweep)]       // verified non-positive → terminal
    [InlineData(true, 100, SweepPreflight.Proceed)]             // verified funds → sweep
    public void Sweep_preflight_distinguishes_unverifiable_balance_from_verified_zero(bool accepted, long amount, SweepPreflight expected)
        => Assert.Equal(expected, SweepPreflightClassifier.Classify(accepted, amount));

    // ---- F3 (P2): the sweep's tx hash+tick must be persisted BEFORE broadcast ----
    [Fact]
    public async Task Sweep_records_the_attempt_before_it_is_broadcast()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1,
            TrackPollInterval = TimeSpan.FromMilliseconds(20), TickPollInterval = TimeSpan.FromMilliseconds(20)
        };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1000 };
        src.SetTx("faketx1", TxState.Confirmed); // so tracking terminates on the first poll
        var verifier = new MultiSourceVerifier(new[] { src }, cfg);
        var tick = new TickProvider(verifier, cfg);
        var addr = new DepositAddress("u", Qubic.Core.QubicSeed.Generate(), TestIds.New());
        var sweeps = new SweepService(verifier, tick, cfg, TestIds.New(), a => new FakeSigner(a.Identity));

        bool broadcastHappened = false, preparedBeforeBroadcast = false;
        string? preparedHash = null;
        src.OnBroadcastAttempt = _ => broadcastHappened = true;

        var result = await sweeps.SweepAsync(addr, 5000, onProgress: null, ct: default,
            onAttemptPrepared: (hash, targetTick, attempt) =>
            {
                preparedHash = hash;
                preparedBeforeBroadcast = !broadcastHappened; // the broadcast must NOT have run yet
                return Task.CompletedTask;
            });

        Assert.Equal(TxState.Confirmed, result.State);
        Assert.Equal("faketx1", preparedHash);
        Assert.True(preparedBeforeBroadcast, "the attempt must be persisted before the tx is broadcast");
    }

    // ---- F4 (P2): /health must detect a STOPPED deposit monitor via its heartbeat ----
    [Fact]
    public async Task Monitor_polling_loop_advances_its_liveness_heartbeat()
    {
        var cfg = new GatewayConfig
        {
            RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1,
            DepositPollInterval = TimeSpan.FromMilliseconds(30), TickPollInterval = TimeSpan.FromMilliseconds(10)
        };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 100 };
        var verifier = new MultiSourceVerifier(new[] { src }, cfg);
        var mon = new DepositMonitor(verifier, new TickProvider(verifier, cfg), new InMemoryStateStore(), cfg);

        var t0 = mon.LastProgressUtc;
        using var cts = new CancellationTokenSource();
        var run = mon.RunAsync(cts.Token); // polling mode (no Bob nodes)
        await Task.Delay(200);
        var advanced = mon.LastProgressUtc;
        cts.Cancel();
        try { await run; } catch { /* cancellation */ }

        Assert.True(advanced > t0, "a running monitor loop must advance its heartbeat");
        Assert.True(mon.IsProgressing(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Monitor_heartbeat_reports_staleness_past_the_window()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1 };
        var verifier = new MultiSourceVerifier(new[] { src }, cfg);
        var mon = new DepositMonitor(verifier, new TickProvider(verifier, cfg), new InMemoryStateStore(), cfg);

        mon.MarkProgressForTest();
        Assert.True(mon.IsProgressing(TimeSpan.FromMinutes(1)));         // just beat → fresh
        Assert.False(mon.IsProgressing(TimeSpan.FromMilliseconds(-1)));  // any positive age exceeds a negative window → stale
    }

    // ---------- helpers ----------
    // For wide-range pagination tests: the per-tick endpoint must never be consulted.
    private static Task<IReadOnlyList<TransactionInfo>> FailIfTickQueried(uint tick, CancellationToken ct)
        => throw new InvalidOperationException($"per-tick endpoint must not be queried for a wide range (tick {tick})");

    private static TransactionInfo Row(string hash, QubicIdentity to, long amount, uint tick) => new()
    {
        Hash = hash, Source = TestIds.New().Identity, Destination = to.Identity,
        Amount = amount.ToString(), TickNumber = tick, MoneyFlew = true
    };

    private static DepositMonitor NewMonitor()
    {
        var cfg = new GatewayConfig { RpcUrl = "x", BobUrls = Array.Empty<string>(), MinAgreeingSources = 1 };
        var src = new FakeSource(SourceKind.Rpc) { Tick = 1 };
        var v = new MultiSourceVerifier(new[] { src }, cfg);
        var tp = new TickProvider(v, cfg);
        return new DepositMonitor(v, tp, new InMemoryStateStore(), cfg);
    }

    private static IConfiguration Config(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class DelayHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;
        public DelayHandler(TimeSpan delay) => _delay = delay;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(_delay, ct).ConfigureAwait(false); // cancelled by HttpClient.Timeout → TaskCanceledException
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _c;
        public SingleClientFactory(HttpClient c) => _c = c;
        public HttpClient CreateClient(string name) => _c;
    }
}
