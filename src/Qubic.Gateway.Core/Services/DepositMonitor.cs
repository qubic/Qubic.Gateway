using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Bob;
using Qubic.Bob.Models;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Discovers incoming deposits to watched identities and credits them once final
/// and cross-verified. Two discovery strategies:
///   * Subscription (default when Bob nodes are set): one Bob WebSocket transfer
///     subscription PER node (concurrent, redundant), filtered server-side by the
///     watched identities. Scales to many addresses; push; low latency.
///   * Polling: scans each watched identity per interval. Simple; small sets.
/// In both, discovery only records a deposit as Seen (deduped by tx hash); a
/// single background promote loop credits it exactly once after finality +
/// multi-source verification — so multiple Bobs buy reliability, never duplicates.
/// </summary>
public sealed class DepositMonitor
{
    private readonly MultiSourceVerifier _verifier;
    private readonly TickProvider _tick;
    private readonly IStateStore _store;
    private readonly GatewayConfig _cfg;
    private readonly IReadOnlyList<string> _bobNodes;
    private readonly ILogger _log;

    // identity -> userId, for O(1) membership + user lookup under concurrent WS handlers.
    private readonly ConcurrentDictionary<string, string> _watched = new();
    // Cancelled to force all subscribe loops to re-subscribe (e.g. when the watched set changes).
    private readonly object _resubLock = new();
    private CancellationTokenSource _resub = new();
    // Highest LogId durably processed PER NODE (each Bob node has its own LogId space).
    private readonly ConcurrentDictionary<string, long> _maxLogIdByNode = new();

    public event Action<DepositRecord>? OnDepositCredited;
    public event Action<DepositRecord>? OnDepositSeen;

    // Liveness heartbeat: the timestamp of the last completed monitor loop iteration
    // (promote loop in subscription mode, scan loop in polling mode). /health reads this
    // to catch a monitor that has STOPPED — chain connectivity alone (a successful tick
    // read) can report "healthy" while deposit processing is dead. Seeded to construction
    // time so a freshly-started gateway isn't flagged before its first pass completes.
    private long _lastProgressTicks = DateTime.UtcNow.Ticks;
    private void MarkProgress() => Interlocked.Exchange(ref _lastProgressTicks, DateTime.UtcNow.Ticks);
    /// <summary>UTC time of the last completed monitor loop iteration.</summary>
    public DateTime LastProgressUtc => new(Interlocked.Read(ref _lastProgressTicks), DateTimeKind.Utc);
    /// <summary>True if the monitor loop has completed an iteration within <paramref name="maxAge"/>.</summary>
    public bool IsProgressing(TimeSpan maxAge) => DateTime.UtcNow - LastProgressUtc <= maxAge;
    /// <summary>Test-only: record a loop heartbeat as a running loop iteration does.</summary>
    internal void MarkProgressForTest() => MarkProgress();

    // Per-Bob-node subscription liveness, tracked SEPARATELY from the promote-loop heartbeat.
    // The promote loop ticks on its own timer and advances the heartbeat even when every Bob
    // stream is down — so in subscription mode "the monitor is alive" is NOT the same as
    // "deposits are being discovered". A node is marked connected once its transfer
    // subscription is established, and cleared when that stream errors out or the loop exits.
    private readonly ConcurrentDictionary<string, bool> _nodeConnected = new();
    private void SetNodeConnected(string node, bool connected) => _nodeConnected[node] = connected;

    /// <summary>True when deposit discovery runs over Bob subscription streams (vs. polling).</summary>
    public bool UsesSubscriptionDiscovery => ResolveMode() == DepositDetectionMode.Subscription && _bobNodes.Count > 0;

    /// <summary>
    /// Whether deposit DISCOVERY (not merely the promote loop) is currently up. In polling
    /// mode this is always true — the scan loop is the discovery path and its liveness is the
    /// progress heartbeat. In subscription mode it requires at least one Bob stream to be
    /// currently subscribed; if every stream is disconnected or has exited, discovery is down
    /// even while the promote loop keeps the heartbeat fresh.
    /// </summary>
    // Registering a new deposit address intentionally resubscribes every Bob stream, so they all
    // briefly disconnect and reconnect at once. Without a grace that reported discovery unhealthy
    // (/health → 503) for ~1s on every address creation (#8.2). Treat discovery as healthy during
    // a short window after a resubscribe — the reconnect is expected — and only report down once
    // the window has passed with no stream connected (a genuine outage).
    private static readonly TimeSpan ResubscribeGrace = TimeSpan.FromSeconds(10);
    private DateTime _lastResubscribeUtc = DateTime.MinValue;

    public bool IsDiscoveryHealthy() =>
        !UsesSubscriptionDiscovery
        || _nodeConnected.Values.Any(connected => connected)
        || DateTime.UtcNow - _lastResubscribeUtc < ResubscribeGrace;

    /// <summary>Test-only: simulate a node's stream connecting/disconnecting.</summary>
    internal void SetNodeConnectedForTest(string node, bool connected) => SetNodeConnected(node, connected);

    /// <summary>Test-only: drive one transfer notification through the real handler.</summary>
    internal Task HandleTransferForTestAsync(string node, TransferNotification n, CancellationToken ct = default)
        => HandleTransferAsync(node, n, ct);

    /// <summary>Test-only: read a node's in-memory resume checkpoint (null if unset).</summary>
    internal long? NodeCheckpointForTest(string node)
        => _maxLogIdByNode.TryGetValue(node, out var v) ? v : null;

    /// <summary>Test-only: run the startup checkpoint preload.</summary>
    internal Task PreloadNodeCheckpointsForTestAsync(CancellationToken ct = default)
        => PreloadNodeCheckpointsAsync(ct);

    // Preload each node's in-memory resume checkpoint from its durable cursor at startup. Then the
    // first notification after a (re)start advances the checkpoint through BobTransferCursor.Max
    // instead of replacing an absent entry — so a stray low cursor (a replayed or out-of-order
    // frame) can never regress a node that has already progressed. Belt-and-braces with the
    // logId<=0 guard in HandleTransferAsync (issue #10).
    private async Task PreloadNodeCheckpointsAsync(CancellationToken ct)
    {
        foreach (var node in _bobNodes)
            if (await _store.GetDepositLogCursorAsync(node, ct).ConfigureAwait(false) is long enc)
                _maxLogIdByNode[node] = enc;
    }

    public DepositMonitor(MultiSourceVerifier verifier, TickProvider tick, IStateStore store, GatewayConfig cfg,
        ILogger<DepositMonitor>? log = null, IReadOnlyList<string>? bobNodes = null)
    {
        _verifier = verifier;
        _tick = tick;
        _store = store;
        _cfg = cfg;
        _bobNodes = bobNodes ?? Array.Empty<string>();
        _log = log ?? NullLogger<DepositMonitor>.Instance;
    }

    public async Task WatchAsync(DepositAddress addr, CancellationToken ct)
    {
        await _store.AddWatchAsync(new WatchRecord(addr.UserId, addr.Identity.Identity), ct).ConfigureAwait(false);

        // Pin a DURABLE initial polling cursor now, from the current head. Without
        // this, a freshly-watched address has no stored cursor, so every scan
        // recomputes its start as (head - lookback) — a window that slides forward
        // for the whole duration of an outage and can step over a deposit that
        // landed in the gap. Pinning it once fixes the start point. (Best-effort:
        // if the chain is unreachable right now, the first successful scan pins it.)
        if (await _store.GetCursorAsync(addr.Identity.Identity, ct).ConfigureAwait(false) is null)
        {
            try
            {
                var c = await _tick.GetConsensusAsync(ct).ConfigureAwait(false);
                if (c.InAgreement && c.SafeHead > 0)
                {
                    uint start = c.SafeHead > _cfg.DepositScanLookbackTicks ? c.SafeHead - _cfg.DepositScanLookbackTicks : 0;
                    await _store.SetCursorAsync(addr.Identity.Identity, start, ct).ConfigureAwait(false);
                    _log.LogInformation("Watch {Identity}: pinned initial scan cursor at {Start} (head {Head})", addr.Identity.Identity, start, c.SafeHead);
                }
            }
            catch (Exception ex) { _log.LogDebug(ex, "Watch {Identity}: could not pin initial cursor now; first scan will", addr.Identity.Identity); }
        }

        _watched[addr.Identity.Identity] = addr.UserId;
        SignalResubscribe(); // pick up the new identity in the Bob subscription filter
    }

    private void SignalResubscribe()
    {
        _lastResubscribeUtc = DateTime.UtcNow;   // open the discovery-health grace window (#8.2)
        lock (_resubLock)
        {
            var old = _resub;
            _resub = new CancellationTokenSource();
            old.Cancel();
            old.Dispose();
        }
    }

    /// <summary>
    /// Atomically capture the current resubscribe source and a token linked to it +
    /// the outer token, holding <see cref="_resubLock"/> for both — so a concurrent
    /// <see cref="SignalResubscribe"/> (which cancels+disposes the source under the same
    /// lock) can never dispose it between the capture and the <c>.Token</c> read.
    /// </summary>
    internal (CancellationTokenSource resub, CancellationTokenSource linked) LinkResubToken(CancellationToken ct)
    {
        lock (_resubLock)
        {
            var resub = _resub;
            return (resub, CancellationTokenSource.CreateLinkedTokenSource(ct, resub.Token));
        }
    }

    /// <summary>Test-only: trigger a resubscribe (swap+cancel+dispose the source) as a watch registration does.</summary>
    internal void SignalResubscribeForTest() => SignalResubscribe();

    // Subscription REQUIRES Bob nodes to subscribe to. With none configured — even when
    // subscription is requested explicitly — there is no live discovery path (the startup
    // catch-up is one-shot and then ends), so fall back to polling consistently. This keeps
    // the run path and readiness in agreement: a config that would otherwise run subscription
    // mode with zero streams, yet report healthy, instead runs the RPC polling scan.
    private DepositDetectionMode ResolveMode() => _cfg.DepositMode switch
    {
        DepositDetectionMode.Subscription => _bobNodes.Count > 0 ? DepositDetectionMode.Subscription : DepositDetectionMode.Polling,
        DepositDetectionMode.Polling => DepositDetectionMode.Polling,
        _ => _bobNodes.Count > 0 ? DepositDetectionMode.Subscription : DepositDetectionMode.Polling
    };

    /// <summary>The discovery strategy this monitor will actually run (after config coercion).</summary>
    public DepositDetectionMode EffectiveMode => ResolveMode();

    public async Task RunAsync(CancellationToken ct)
    {
        if (_cfg.DepositMode == DepositDetectionMode.Subscription && _bobNodes.Count == 0)
            _log.LogWarning("Deposit mode 'Subscription' was requested but no Bob nodes are configured; " +
                "falling back to POLLING (RPC scan) so deposit discovery stays live.");

        if (ResolveMode() == DepositDetectionMode.Subscription)
            await RunSubscriptionAsync(ct).ConfigureAwait(false);
        else
            await RunPollingAsync(ct).ConfigureAwait(false);
    }

    // ====================== Subscription mode ===============================
    private async Task RunSubscriptionAsync(CancellationToken ct)
    {
        foreach (var w in await _store.GetWatchesAsync(ct).ConfigureAwait(false))
            _watched[w.Identity] = w.UserId;

        await PreloadNodeCheckpointsAsync(ct).ConfigureAwait(false);

        _log.LogInformation("Deposit discovery: Bob subscription on {Nodes} node(s), {Count} address(es) watched",
            _bobNodes.Count, _watched.Count);

        // STARTUP CATCH-UP (background, RETRYING): backfill any deposits missed during
        // downtime with a tick-based polling scan. The Bob LogId cursor only resumes the
        // LIVE stream (and an upgraded instance may inherit a checkpoint that advanced
        // past an unstored deposit), so this tick-range scan is what actually recovers
        // the gap. It runs ALONGSIDE the live subscription (so live deposits aren't
        // delayed) and RETRIES until a full index-covered scan succeeds — a one-shot
        // scan would silently do nothing if quorum or a history query was unavailable.
        var tasks = _bobNodes.Select(n => SubscribeNodeLoopAsync(n, ct)).ToList();
        tasks.Add(PromoteLoopAsync(ct));
        tasks.Add(CatchUpLoopAsync(ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Retry the startup backfill until every watched address has been scanned THROUGH a
    /// FIXED catch-up target (the head captured at startup). A single scan reporting
    /// "success" is NOT enough: a lagging source can cover only part of the gap (e.g.
    /// index 1000 of a 1100 head) and still return success, leaving a deposit at 1050
    /// undiscovered. We stop only once each address's cursor has reached the target.
    /// </summary>
    public async Task CatchUpLoopAsync(CancellationToken ct)
    {
        // 1. Establish the fixed target once tick quorum is available.
        uint target = 0;
        while (!ct.IsCancellationRequested && target == 0)
        {
            try { var c = await _tick.GetConsensusAsync(ct).ConfigureAwait(false); if (c.InAgreement && c.SafeHead > 0) target = c.SafeHead; }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogDebug(ex, "catch-up: waiting for tick quorum to set target"); }
            if (target == 0) { try { await Task.Delay(_cfg.DepositPollInterval, ct).ConfigureAwait(false); } catch { return; } }
        }
        if (ct.IsCancellationRequested) return;
        uint need = target > _cfg.DepositConfirmTicks ? target - _cfg.DepositConfirmTicks : 0;
        _log.LogInformation("Deposit discovery: startup catch-up target tick {Target} (cursors must reach {Need})", target, need);

        // 2. Scan and retry until every watched address's cursor has reached the target.
        for (int attempt = 1; !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                await ScanOnceAsync(ct).ConfigureAwait(false); // advances cursors as far as each source has indexed

                bool complete = true;
                foreach (var w in await _store.GetWatchesAsync(ct).ConfigureAwait(false))
                {
                    var cur = await _store.GetCursorAsync(w.Identity, ct).ConfigureAwait(false);
                    if (cur is null || cur < need) { complete = false; break; }
                }
                if (complete)
                {
                    _log.LogInformation("Deposit discovery: startup catch-up complete through tick {Target} after {Attempts} attempt(s)", target, attempt);
                    return;
                }
                _log.LogDebug("Deposit discovery: catch-up attempt {Attempts} not yet through target {Target}; will retry", attempt, target);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogDebug(ex, "catch-up attempt {Attempts} errored; will retry", attempt); }
            try { await Task.Delay(_cfg.DepositPollInterval, ct).ConfigureAwait(false); } catch { return; }
        }
    }

    private async Task PromoteLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var c = await _tick.GetConsensusAsync(ct).ConfigureAwait(false);
                if (c.InAgreement) await PromoteSeenDepositsAsync(c.SafeHead, ct).ConfigureAwait(false);
                // Persist each node's durable resume point independently.
                foreach (var kv in _maxLogIdByNode)
                    await _store.SetDepositLogCursorAsync(kv.Key, kv.Value, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogDebug(ex, "promote loop tick error"); }
            MarkProgress(); // heartbeat: a completed iteration (even one that hit a transient error) proves the monitor is alive
            try { await Task.Delay(_cfg.DepositPollInterval, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    private async Task SubscribeNodeLoopAsync(string node, CancellationToken ct)
    {
        var opts = new BobWebSocketOptions { Nodes = new[] { node } };
        BobWebSocketClient? client = null;
        while (!ct.IsCancellationRequested)
        {
            // Start every iteration as NOT connected. The flag is re-affirmed only after a
            // fresh SubscribeTransfersAsync succeeds below, so any way the previous stream
            // ended — a normal completion that loops back, a watch-triggered resubscribe, or
            // an error — leaves the node unhealthy until the new stream is actually up. A
            // stalled reconnect therefore keeps readiness red instead of green.
            SetNodeConnected(node, false);
            // Capture the current resub source AND build the linked token UNDER the lock.
            // SignalResubscribe() replaces and DISPOSES _resub under the same lock; doing
            // the capture and the .Token read in one locked step means we can never read
            // .Token on an already-disposed source (ObjectDisposedException), which — thrown
            // here, before the try — would otherwise escape and kill the node loop for good.
            // (IsCancellationRequested, used in the catch below, is safe on a disposed CTS.)
            var (resub, linkedCts) = LinkResubToken(ct);
            using var linked = linkedCts;
            try
            {
                if (client is null)
                {
                    client = new BobWebSocketClient(opts);
                    await client.ConnectAsync(linked.Token).ConfigureAwait(false);
                }

                var ids = _watched.Keys.ToList();
                // Resume after the last durably-processed transfer. The cursor is epoch-aware
                // (Bob resets LogId each epoch) — BobTransferCursor owns that; a legacy bare
                // logId persisted before epoch-awareness decodes as epoch 0 and omits StartEpoch.
                var subOpts = await _store.GetDepositLogCursorAsync(node, ct).ConfigureAwait(false) is long enc
                    ? BobTransferCursor.FromInt64(enc).ToResumeOptions(ids)
                    : new TransferSubscriptionOptions { Identities = ids };
                var sub = await client.SubscribeTransfersAsync(subOpts, linked.Token).ConfigureAwait(false);
                SetNodeConnected(node, true); // this stream is now established → discovery is up on it
                _log.LogInformation("Bob WS {Node}: subscribed to transfers ({Count} identities, startEpoch={Epoch} startLogId={Start})", node, ids.Count, subOpts.StartEpoch, subOpts.StartLogId);

                await foreach (var n in sub.WithCancellation(linked.Token).ConfigureAwait(false))
                    await HandleTransferAsync(node, n, ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested) { SetNodeConnected(node, false); break; }
            catch (Exception ex) when (resub.IsCancellationRequested)
            {
                // Watched set changed: cancelling the stream surfaces as a WS error, not OCE.
                // Re-subscribe cleanly with the updated identities (fresh client is cheap). The
                // top-of-loop clear already marked the node not-connected, so it stays down until
                // the re-subscribe actually succeeds.
                _log.LogInformation("Bob WS {Node}: re-subscribing (watched set changed)", node);
                _log.LogDebug(ex, "resubscribe trigger detail");
                client?.Dispose();
                client = null;
            }
            catch (Exception ex)
            {
                SetNodeConnected(node, false); // stream is down until we reconnect
                _log.LogWarning("Bob WS {Node} subscription error ({Msg}); reconnecting", node, ex.Message);
                client?.Dispose();
                client = null;
                try { await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); } catch { break; }
            }
        }
        SetNodeConnected(node, false); // loop exited: this node no longer discovers
        client?.Dispose();
    }

    private async Task HandleTransferAsync(string node, TransferNotification n, CancellationToken ct)
    {
        if (n.CatchUpComplete) return;

        // Catch-up PROGRESS pings (Bob emits one every 100k logs while backfilling) — and any
        // keepalive frame — carry an epoch but NO logId, so TransferNotification.LogId deserializes
        // to 0. They are not real transfers: they must neither be credited nor move THIS node's
        // resume checkpoint. Letting (epoch, 0) into the checkpoint makes the next (re)subscribe
        // resume at startLogId=1 and replay the whole epoch, so a deposit that lands after the ping
        // is never seen live (issue #10). A real incoming transfer always has logId >= 1.
        if (n.LogId <= 0) return;

        var to = n.Body?.To;
        if (!string.IsNullOrEmpty(n.TxHash) && !string.IsNullOrEmpty(to)
            && _watched.TryGetValue(to!, out var userId)) // incoming transfer to a watched address
        {
            var amount = n.Body is { } b ? ParseAmount(b.Amount) : 0;
            if (amount > 0)
            {
                var rec = new DepositRecord
                {
                    TxHash = n.TxHash,
                    UserId = userId,
                    Identity = to!,
                    Amount = amount,
                    Tick = n.Tick,
                    State = DepositState.Seen
                };
                // Atomic insert-if-not-exists dedups concurrent notifications of the same tx from multiple Bobs.
                if (await _store.TryInsertDepositAsync(rec, ct).ConfigureAwait(false))
                {
                    _log.LogInformation("Deposit SEEN (bob-sub) user={User} amount={Amount} tick={Tick} tx={Hash} logId={LogId}",
                        userId, amount, n.Tick, n.TxHash, n.LogId);
                    OnDepositSeen?.Invoke(rec);
                }
            }
        }

        // Advance THIS node's durable resume checkpoint ONLY after the notification
        // is fully processed (durably inserted when it was ours). Doing it first — as
        // before — meant a crash between the checkpoint and the insert resumed PAST an
        // un-inserted deposit, skipping it forever. Per-node so a faster stream can't
        // move another node's checkpoint past a notification it hasn't persisted.
        // Checkpoint is (epoch, logId)-aware (#8.4): Bob restarts LogId numbering each epoch, so a
        // bare LogId cursor stays at the previous epoch's larger value after a flip and a resume
        // with it replays nothing. BobTransferCursor keeps the checkpoint monotone across the
        // boundary (epoch first, then logId) and stores as one long so the generic cursor store
        // needs no schema change.
        var cursor = new BobTransferCursor(n.Epoch, n.LogId);
        _maxLogIdByNode.AddOrUpdate(node, cursor.ToInt64(),
            (_, cur) => BobTransferCursor.Max(BobTransferCursor.FromInt64(cur), cursor).ToInt64());
    }

    private static long ParseAmount(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : 0,
        JsonValueKind.String => long.TryParse(e.GetString(), out var s) ? s : 0,
        _ => 0
    };

    // ====================== Polling mode ====================================
    private async Task RunPollingAsync(CancellationToken ct)
    {
        _log.LogInformation("Deposit discovery: polling {Count} watched address(es) every {Interval}", _watched.Count, _cfg.DepositPollInterval);
        while (!ct.IsCancellationRequested)
        {
            try { await ScanOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch { /* transient; next tick */ }
            MarkProgress(); // heartbeat: a completed scan iteration proves the polling monitor is alive
            try { await Task.Delay(_cfg.DepositPollInterval, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    /// <summary>One polling pass. Returns true only if tick quorum was available AND every watched address was scanned (index-covered) this pass.</summary>
    public async Task<bool> ScanOnceAsync(CancellationToken ct)
    {
        var consensus = await _tick.GetConsensusAsync(ct).ConfigureAwait(false);
        if (!consensus.InAgreement) return false;   // no quorum → nothing scanned; caller should retry
        uint head = consensus.SafeHead;

        bool allScanned = true;
        foreach (var watch in await _store.GetWatchesAsync(ct).ConfigureAwait(false))
        {
            if (!QubicIdentity.TryParse(watch.Identity, out var identity)) continue;
            uint cursor;
            if (await _store.GetCursorAsync(watch.Identity, ct).ConfigureAwait(false) is uint stored)
                cursor = stored;
            else
            {
                // No cursor yet (e.g. the watch-time pin couldn't reach the chain).
                // Persist the start point NOW, BEFORE the transfer lookup — so if the
                // lookup then fails, the next scan re-reads from here instead of a
                // lookback window that has slid forward (which would skip deposits).
                cursor = head > _cfg.DepositScanLookbackTicks ? head - _cfg.DepositScanLookbackTicks : 0;
                await _store.SetCursorAsync(watch.Identity, cursor, ct).ConfigureAwait(false);
            }
            if (!await DetectNewTransfersAsync(watch, identity, cursor, head, ct).ConfigureAwait(false))
                allScanned = false;
        }

        await PromoteSeenDepositsAsync(head, ct).ConfigureAwait(false);
        return allScanned;
    }

    /// <summary>Scan [fromTick, head] for one identity. Returns true only if a source with VERIFIED index coverage scanned the range and the cursor advanced.</summary>
    private async Task<bool> DetectNewTransfersAsync(WatchRecord watch, QubicIdentity identity, uint fromTick, uint head, CancellationToken ct)
    {
        // Rank sources by how far each has actually INDEXED past our cursor, and scan the
        // one with the GREATEST coverage — never merely the first with any. Bounding the
        // scan by a source's index (not the network head) keeps us from advancing past
        // transfers it hasn't processed yet; but stopping at the FIRST indexed source let
        // a peer indexed only a confirmation buffer past the cursor "succeed" without
        // moving it (safeCursor == fromTick), while a fully-indexed peer later in the list
        // was never consulted — so the same range repeated forever. Picking the deepest
        // index means that whenever ANY source can advance the cursor, we use it.
        var ranked = new List<(IChainSource src, uint coverTo)>();
        foreach (var src in _verifier.Sources)
        {
            uint? indexed;
            try { indexed = await src.GetIndexedTickAsync(ct).ConfigureAwait(false); }
            catch { indexed = null; }
            if (indexed is not uint idx) continue;
            uint coverTo = Math.Min(head, idx);
            if (coverTo > fromTick) ranked.Add((src, coverTo)); // has coverage past our cursor
        }
        // Bound the pass by the deepest answering BOB and MERGE every source covering that range
        // (issue #6). A contract payout — e.g. a QUTIL SendMany leg — has the CONTRACT as the tx
        // destination, so RpcChainSource (which only returns a tx whose own destination is the
        // identity) can never see it, while Bob can. The old code scanned only the single
        // deepest-indexed source; RPC usually indexes deepest, won every tie, and then silently
        // skipped every contract payout in the range as the cursor advanced past it. Bounding by
        // Bob (never past what Bob has indexed) and merging the other covering sources captures
        // Bob's legs and RPC's direct transfers over the same range. With no Bob configured,
        // bounding falls back to the deepest source — RPC-only deployments are unchanged.
        bool haveBob = ranked.Any(r => r.src.Kind == SourceKind.Bob);
        var boundLevels = ranked
            .Where(r => !haveBob || r.src.Kind == SourceKind.Bob)
            .Select(r => r.coverTo)
            .Distinct()
            .OrderByDescending(t => t)
            .ToList();

        uint scannedTo = 0;
        bool scanned = false;
        foreach (var level in boundLevels)
        {
            // Every source whose index covers this bound contributes over [fromTick, level].
            var covering = ranked.Where(r => r.coverTo >= level).Select(r => r.src).ToList();
            var merged = new List<IncomingTransfer>();
            bool anyAnswered = false;
            foreach (var src in covering)
            {
                try { merged.AddRange(await src.GetIncomingTransfersAsync(identity, fromTick, level, ct).ConfigureAwait(false)); anyAnswered = true; }
                catch { /* this source unavailable for the range; others still count */ }
            }
            if (!anyAnswered) continue; // nothing answered at this bound; drop to a shallower one

            scanned = true;
            scannedTo = level; // fully covered [fromTick, level] from an indexed source
            var seenHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in merged)
            {
                if (t.Tick > level) continue;          // defensive: never accept beyond verified coverage
                if (!seenHashes.Add(t.TxHash)) continue; // same tx reported by several sources → once
                var rec = new DepositRecord
                {
                    TxHash = t.TxHash, UserId = watch.UserId, Identity = watch.Identity,
                    Amount = t.Amount, Tick = t.Tick, State = DepositState.Seen
                };
                if (await _store.TryInsertDepositAsync(rec, ct).ConfigureAwait(false))
                {
                    _log.LogInformation("Deposit SEEN user={User} identity={Identity} amount={Amount} tick={Tick} tx={Hash} (awaiting finality)",
                        rec.UserId, rec.Identity, rec.Amount, rec.Tick, rec.TxHash);
                    OnDepositSeen?.Invoke(rec);
                }
            }
            break;
        }

        // Advance the cursor ONLY after a source with index coverage actually scanned
        // the range. If none had coverage (or all failed), leave the cursor where it is
        // so the next scan re-reads [fromTick, …] — otherwise an outage or a lagging
        // index would skip deposits in that window, permanently.
        if (!scanned)
        {
            _log.LogWarning("Deposit scan for {Identity} from {From}: no source has indexed past it; NOT advancing cursor", watch.Identity, fromTick);
            return false;
        }

        // Advance only within what we verifiably scanned (scannedTo ≤ a source's index),
        // keeping a small re-scan buffer for data-availability on the most recent ticks.
        uint safeCursor = scannedTo > _cfg.DepositConfirmTicks ? scannedTo - _cfg.DepositConfirmTicks : 0;
        if (safeCursor > fromTick)
            await _store.SetCursorAsync(watch.Identity, safeCursor, ct).ConfigureAwait(false);
        return true;
    }

    // ====================== Crediting (shared, single-point) ================
    private async Task PromoteSeenDepositsAsync(uint head, CancellationToken ct)
    {
        foreach (var dep in await _store.GetDepositsAsync(ct).ConfigureAwait(false))
        {
            if (dep.State != DepositState.Seen) continue;
            if (head <= dep.Tick + _cfg.DepositConfirmTicks) continue;

            var verdict = await _verifier.VerifyTxAsync(dep.TxHash, ct).ConfigureAwait(false);
            if (!(verdict.Accepted && verdict.State == TxState.Confirmed))
            {
                _log.LogDebug("Deposit tx={Hash} not yet creditable: state={State} agreeing={Agreeing}/{Live} (need {Min})",
                    dep.TxHash, verdict.State, verdict.Agreeing, verdict.LiveSources, _cfg.MinAgreeingSources);
                continue;
            }

            // Status quorum alone is not enough: the discovery record's amount /
            // recipient / tick came from ONE source. Independently cross-verify the
            // transfer details across sources and credit the QUORUM-agreed amount,
            // so a wrong or malicious discovery can never credit a wrong value.
            if (!QubicIdentity.TryParse(dep.Identity, out var depId))
            {
                _log.LogWarning("Deposit tx={Hash} has unparseable identity {Identity}; NOT crediting", dep.TxHash, dep.Identity);
                continue;
            }
            var details = await _verifier.VerifyIncomingTransferAsync(depId, dep.TxHash, dep.Tick, _cfg.DepositVerifyWindowTicks, ct).ConfigureAwait(false);
            if (!details.Accepted)
            {
                _log.LogWarning("Deposit tx={Hash} status-confirmed but transfer details NOT quorum-verified (agreeing={Agreeing}/{Responding}); NOT crediting",
                    dep.TxHash, details.Agreeing, details.RespondingSources);
                continue;
            }
            if (details.Amount != dep.Amount || details.Tick != dep.Tick)
            {
                _log.LogWarning("Deposit tx={Hash} discovery disagreed with quorum (discovery amount={DAmount} tick={DTick}; quorum amount={QAmount} tick={QTick}); crediting QUORUM value",
                    dep.TxHash, dep.Amount, dep.Tick, details.Amount, details.Tick);
                dep.Amount = details.Amount;
                dep.Tick = details.Tick;
            }

            // Apply the confirmation delay to the VERIFIED inclusion tick, not just
            // the discovery tick. If the quorum places the transfer at a LATER tick
            // than discovery reported, the earlier delay check was satisfied against
            // a tick that isn't yet safely in the past — wait for the real one.
            if (head <= details.Tick + _cfg.DepositConfirmTicks)
            {
                // NOT yet past the confirm delay — wait, but do NOT persist here. This
                // snapshot is still Seen; an unconditional write would clobber a
                // CONCURRENT pass (the catch-up scan vs. the live loop) that may have
                // already committed Seen→Credited, reverting it to Seen and causing a
                // second credit + callback. The corrected amount/tick are recomputed
                // from quorum on every pass and written atomically at credit time
                // (CommitDepositCreditAsync), so deferring this write loses nothing.
                _log.LogDebug("Deposit tx={Hash} verified at tick {Tick} not yet past the confirm delay (head {Head}); waiting",
                    dep.TxHash, details.Tick, head);
                continue;
            }

            dep.CreditedUtc = DateTime.UtcNow;   // do NOT pre-set State — the store makes the Seen→Credited transition
            // Atomically transition Seen→Credited + persist the event in ONE store
            // transaction, ONLY if still Seen. Two promote passes (the catch-up scan and
            // the live loop) can both reach this point for the same deposit; only the one
            // that actually makes the transition fires the in-process credit callback.
            var evt = BuildCreditEvent(dep);
            if (!await _store.CommitDepositCreditAsync(dep, evt, ct).ConfigureAwait(false))
            {
                _log.LogDebug("Deposit tx={Hash} already credited by a concurrent pass; skipping duplicate callback", dep.TxHash);
                continue;
            }
            _log.LogInformation("Deposit CREDITED user={User} amount={Amount} tx={Hash} tick={Tick} confirmedBy={Agreeing}/{Live} detailsBy={DAgreeing} sources={Sources}",
                dep.UserId, dep.Amount, dep.TxHash, dep.Tick, verdict.Agreeing, verdict.LiveSources, details.Agreeing,
                string.Join(",", verdict.Readings.Where(r => r.Live).Select(r => $"{r.Name}:{r.State}")));
            OnDepositCredited?.Invoke(dep);
        }
    }

    /// <summary>Build the durable credit event (stable id, idempotent) committed with the credit.</summary>
    private static OutboxEvent BuildCreditEvent(DepositRecord dep)
        // Event id is per (tx hash, recipient) so one tx paying several watched addresses emits a
        // distinct credit event for each (issue #7). Consumers dedupe by (txHash, identity).
        => OutboxEvent.For("deposit.credited", $"deposit.credited:{dep.Key}", new
        {
            userId = dep.UserId, identity = dep.Identity, amount = dep.Amount,
            tick = dep.Tick, txHash = dep.TxHash, creditedUtc = dep.CreditedUtc
        });
}
