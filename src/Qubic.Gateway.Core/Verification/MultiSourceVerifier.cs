using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>Consensus view of the current tick across all sources.</summary>
public sealed record TickConsensus(uint AgreedTick, ushort Epoch, int LiveSources, bool InAgreement, IReadOnlyList<TickReading> Readings)
{
    /// <summary>Lowest tick among live sources — the safe "head everyone has reached".</summary>
    public uint SafeHead => AgreedTick;
}

/// <summary>Result of verifying a transaction outcome across sources.</summary>
public sealed record TxVerdict(TxState State, int Agreeing, int LiveSources, bool Accepted, IReadOnlyList<TxStatusReading> Readings);

/// <summary>Result of verifying a balance across sources.</summary>
public sealed record BalanceVerdict(long Amount, int Agreeing, int LiveSources, bool Accepted, IReadOnlyList<BalanceReading> Readings);

/// <summary>Result of cross-verifying an incoming deposit's transfer details (amount, recipient, inclusion tick).</summary>
public sealed record DepositVerification(bool Accepted, long Amount, uint Tick, int Agreeing, int RespondingSources);

/// <summary>
/// The heart of the gateway's trust model. Instead of believing a single
/// endpoint, every credit- or settlement-affecting fact is cross-checked
/// across N independent sources (RPC + Bob). A fact is only <c>Accepted</c>
/// when at least <see cref="GatewayConfig.MinAgreeingSources"/> live sources
/// agree. A lagging or forked endpoint can no longer cause a false credit.
/// </summary>
public sealed class MultiSourceVerifier
{
    private readonly IReadOnlyList<IChainSource> _sources;
    private readonly GatewayConfig _cfg;

    // Authoritative mode: when set, this single trusted source is the SOLE truth for
    // verification while it is healthy; public sources fall to broadcast-only. See the
    // authority gate below. Null = normal multi-source quorum.
    private readonly IChainSource? _authoritative;
    private readonly IReadOnlyList<IChainSource> _authoritativeOnly;
    private readonly ILogger _log;

    public MultiSourceVerifier(IReadOnlyList<IChainSource> sources, GatewayConfig cfg, IChainSource? authoritative = null, ILogger? log = null)
    {
        _sources = sources;
        _cfg = cfg;
        _authoritative = authoritative;
        _authoritativeOnly = authoritative is null ? Array.Empty<IChainSource>() : new[] { authoritative };
        _log = log ?? NullLogger.Instance;
    }

    public IReadOnlyList<IChainSource> Sources => _sources;

    // ---- Authority gate ------------------------------------------------------
    // Every verification method resolves, per call, WHICH sources decide and with what
    // threshold — or that it must WAIT. In normal mode this is always (all sources,
    // MinAgreeingSources). In authoritative mode: when the authoritative source is healthy
    // it alone decides (threshold 1, public sources untouched); when it is down/out-of-sync
    // the configured fallback applies — Quorum (revert to the public multi-source quorum) or
    // Wait (return the not-accepted result, which every caller already handles as "retry").
    private readonly object _healthLock = new();
    private uint _authLastTick;
    private DateTime _authLastAdvanceUtc = DateTime.MinValue;
    private DateTime _authLastEvalUtc = DateTime.MinValue;
    private bool _authHealthy;
    // Re-evaluate health at most this often (one cheap authoritative tick read, shared across
    // all callers). Derived from the staleness bound — ~1s in production (15s staleness),
    // proportionally smaller for a short bound — clamped to [20ms, 1s].
    private TimeSpan HealthEvalInterval =>
        TimeSpan.FromMilliseconds(Math.Clamp(_cfg.AuthoritativeMaxStaleness.TotalMilliseconds / 3, 20, 1000));

    private async Task<bool> IsAuthoritativeHealthyAsync(CancellationToken ct)
    {
        lock (_healthLock)
            if (DateTime.UtcNow - _authLastEvalUtc < HealthEvalInterval) return _authHealthy;

        TickReading r;
        try { r = await _authoritative!.GetTickAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) { r = new TickReading(_authoritative!.Kind, _authoritative.Name, 0, 0, Live: false, ex.Message); }

        lock (_healthLock)
        {
            var now = DateTime.UtcNow;
            _authLastEvalUtc = now;
            if (r.Live && r.Tick > 0)
            {
                // Advancing = healthy; frozen past the staleness window = out of sync.
                if (_authLastAdvanceUtc == DateTime.MinValue || r.Tick > _authLastTick) { _authLastTick = r.Tick; _authLastAdvanceUtc = now; }
                _authHealthy = now - _authLastAdvanceUtc <= _cfg.AuthoritativeMaxStaleness;
            }
            else _authHealthy = false;   // unreachable
            return _authHealthy;
        }
    }

    private async Task<(IReadOnlyList<IChainSource> sources, int threshold, bool wait)> ResolveAuthorityAsync(CancellationToken ct)
    {
        if (_authoritative is null) return (_sources, _cfg.MinAgreeingSources, false);                 // mode off
        if (await IsAuthoritativeHealthyAsync(ct).ConfigureAwait(false)) return (_authoritativeOnly, 1, false); // pure authoritative
        if (_cfg.AuthoritativeFallback == AuthoritativeFallbackMode.Quorum)
            return (_sources, _cfg.MinAgreeingSources, false);                                         // fall back to quorum
        return (_authoritativeOnly, 1, true);                                                         // wait for recovery
    }

    /// <summary>
    /// Agreed current tick. We take the MIN of live sources (the head all of
    /// them have reached) so we never target or confirm against a tick that
    /// only one optimistic endpoint claims to have. Sources are "in agreement"
    /// when their spread is within the configured tolerance.
    /// </summary>
    public async Task<TickConsensus> GetTickAsync(CancellationToken ct)
    {
        var (srcs, threshold, wait) = await ResolveAuthorityAsync(ct).ConfigureAwait(false);
        if (wait) return new TickConsensus(0, 0, 0, false, Array.Empty<TickReading>());

        var readings = await Task.WhenAll(srcs.Select(s => s.GetTickAsync(ct))).ConfigureAwait(false);
        var live = readings.Where(r => r.Live && r.Tick > 0).ToArray();
        if (live.Length == 0)
            return new TickConsensus(0, 0, 0, false, readings);

        // Quorum by sliding window: find the largest cluster of sources whose
        // ticks all fall within TickAgreementTolerance of each other. With 3
        // sources (RPC + 2 Bob) a single lagging/forked node no longer blocks a
        // healthy majority — but a credit still needs MinAgreeingSources inside
        // the cluster. AgreedTick is the cluster's MIN (the conservative head
        // every member of the quorum has reached).
        var ticks = live.Select(r => r.Tick).OrderBy(t => t).ToArray();
        int bestCount = 0; uint bestHead = ticks[0];
        for (int i = 0; i < ticks.Length; i++)
        {
            int j = i;
            while (j + 1 < ticks.Length && ticks[j + 1] - ticks[i] <= _cfg.TickAgreementTolerance) j++;
            int count = j - i + 1;
            if (count > bestCount) { bestCount = count; bestHead = ticks[i]; }
        }
        var inAgreement = bestCount >= threshold;
        var epoch = live.OrderByDescending(r => r.Tick).First().Epoch;
        return new TickConsensus(bestHead, epoch, live.Length, inAgreement, readings);
    }

    // --- b1: coalesced tick reads ------------------------------------------------
    // Many in-flight trackers each need the current head every poll. Served naively,
    // N concurrent transactions fan N full multi-source tick reads every poll, which
    // multiplies load on every endpoint (and trips RPC rate limits). GetTickCachedAsync
    // returns a shared consensus at most maxAge old and collapses concurrent misses into
    // ONE underlying read (single-flight): the first caller does the real read, the rest
    // await the same in-flight task. Cancellation of one caller never cancels the shared
    // read for the others.
    private readonly object _tickCacheLock = new();
    private TickConsensus? _cachedTick;
    private DateTime _cachedTickUtc;
    private Task<TickConsensus>? _tickInFlight;

    public async Task<TickConsensus> GetTickCachedAsync(TimeSpan maxAge, CancellationToken ct)
    {
        if (maxAge <= TimeSpan.Zero) return await GetTickAsync(ct).ConfigureAwait(false);
        Task<TickConsensus> flight;
        lock (_tickCacheLock)
        {
            if (_cachedTick is { } c && DateTime.UtcNow - _cachedTickUtc <= maxAge)
                return c;
            if (_tickInFlight is { } inProgress)
            {
                flight = inProgress;
            }
            else
            {
                // Start the one shared read and capture it in a LOCAL — the continuation below
                // clears the in-flight slot (even if the read finished synchronously), so we must
                // not re-read the field after. Clearing on completion is what lets the NEXT miss,
                // after the TTL lapses, start a fresh read.
                var started = RefreshTickCoreAsync();
                _tickInFlight = started;
                started.ContinueWith(
                    t => { lock (_tickCacheLock) { if (ReferenceEquals(_tickInFlight, t)) _tickInFlight = null; } },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                flight = started;
            }
        }
        // WaitAsync so THIS caller's cancellation is honoured without aborting the shared read.
        return await flight.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<TickConsensus> RefreshTickCoreAsync()
    {
        // Decoupled from any single caller's token: a cancelled caller must not fail the shared read.
        var c = await GetTickAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_tickCacheLock) { _cachedTick = c; _cachedTickUtc = DateTime.UtcNow; }
        return c;
    }

    /// <summary>
    /// Verify a transaction's final outcome. Accepted only when enough live
    /// sources report the SAME terminal state (Confirmed or Failed).
    /// </summary>
    public async Task<TxVerdict> VerifyTxAsync(string txHash, CancellationToken ct)
    {
        var (srcs, threshold, wait) = await ResolveAuthorityAsync(ct).ConfigureAwait(false);
        if (wait) return new TxVerdict(TxState.Pending, 0, 0, false, Array.Empty<TxStatusReading>());

        var readings = await Task.WhenAll(srcs.Select(s => s.GetTxStatusAsync(txHash, ct))).ConfigureAwait(false);
        var live = readings.Where(r => r.Live).ToArray();

        int confirmed = live.Count(r => r.State == TxState.Confirmed);
        int failed = live.Count(r => r.State == TxState.Failed);
        bool confirmedQuorum = confirmed >= threshold;
        bool failedQuorum = failed >= threshold;

        // CONFLICT: both terminal verdicts reach the threshold at once (only possible with >= 2*threshold
        // sources). The sources disagree on a FINAL outcome — never resolve it to one of them (#3); report
        // indeterminate so the caller waits/retries rather than trusting a coin-flip.
        if (confirmedQuorum && failedQuorum)
        {
            _log.LogError("Conflicting terminal verdicts for tx {Hash}: {Confirmed} sources Confirmed vs {Failed} Failed — treating as INDETERMINATE", txHash, confirmed, failed);
            return new TxVerdict(TxState.Pending, Math.Max(confirmed, failed), live.Length, false, readings);
        }
        if (confirmedQuorum) return new TxVerdict(TxState.Confirmed, confirmed, live.Length, true, readings);
        if (failedQuorum) return new TxVerdict(TxState.Failed, failed, live.Length, true, readings);

        // No quorum yet → still pending from the gateway's point of view.
        return new TxVerdict(TxState.Pending, Math.Max(confirmed, failed), live.Length, false, readings);
    }

    /// <summary>
    /// Confirm that a transaction is DEFINITIVELY absent (missed its tick).
    /// Qubic ticks are final: once <paramref name="targetTick"/> is safely in
    /// the past and no source reports the tx as Confirmed, it can never be
    /// included later — which is what makes resending safe. Returns true only
    /// when enough live sources agree the tx is not (and will not be) included.
    /// </summary>
    public async Task<bool> IsDefinitivelyMissedAsync(string txHash, uint targetTick, CancellationToken ct)
    {
        var tick = await GetTickAsync(ct).ConfigureAwait(false);
        return await IsDefinitivelyMissedAsync(txHash, targetTick, tick, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Overload taking an already-read tick consensus, so a caller that just fetched the head (e.g.
    /// the track loop, which also needs it for progression timing) does not read it twice. Ticks
    /// are monotonic, so using a head read moments earlier is only ever more conservative here.
    /// </summary>
    public async Task<bool> IsDefinitivelyMissedAsync(string txHash, uint targetTick, TickConsensus tick, CancellationToken ct)
    {
        if (!tick.InAgreement) return false;                          // can't be sure while sources disagree
        // An agreeing cluster of >= threshold sources has all reached a head safely past
        // the target tick (SafeHead is that cluster's MIN). Those same sources are the ones
        // that must then report explicit absence below, so "enough sources have a head past
        // the tick" is already guaranteed here.
        if (tick.SafeHead <= targetTick + _cfg.ExpiryGraceTicks) return false; // tick not safely past yet

        var (srcs, threshold, wait) = await ResolveAuthorityAsync(ct).ConfigureAwait(false);
        if (wait) return false;   // waiting for the authoritative source → never declare a miss (no unsafe resend)

        // Per source, read INDEX DEPTH FIRST, then the tx status — sequentially, so
        // the coverage we trust is observed NO LATER than the NotFound. (Reading them
        // in parallel allowed a source to answer NotFound while still behind, then
        // report a caught-up index, pairing a stale absence with fresh coverage and
        // faking a miss.) The index only advances, so "covered at the index read"
        // implies "covered at the later status read". Sources run in parallel.
        var probes = await Task.WhenAll(srcs.Select(async s =>
        {
            uint? ix;
            try { ix = await s.GetIndexedTickAsync(ct).ConfigureAwait(false); }
            catch { ix = null; }
            bool covered = ix is uint v && v > targetTick + _cfg.ExpiryGraceTicks;
            var status = await s.GetTxStatusAsync(txHash, ct).ConfigureAwait(false);
            return (status, covered);
        })).ConfigureAwait(false);

        if (probes.Count(p => p.status.Live) < threshold) return false; // not enough visibility

        // A "miss" requires EXPLICIT absence: NOT ONE live source reports the tx as
        // Pending/Confirmed/Failed. A source that hasn't indexed the tick yet, or
        // whose lookup could not complete, reports Pending (ambiguous, see
        // BobChainSource.ClassifyNoReceipt) — which blocks the miss, so we never
        // sign a replacement over a tx that might still be landing (double-pay).
        if (probes.Any(p => p.status.Live && p.status.State is TxState.Pending or TxState.Confirmed or TxState.Failed))
            return false;

        // Count a NotFound only from a source whose index (read BEFORE this status)
        // already covered the target tick. Sync head ahead of the transaction index
        // is NOT proof of absence — the tx could sit in a tick not yet processed.
        int coveringAbsence = probes.Count(p => p.status.Live && p.status.State == TxState.NotFound && p.covered);
        return coveringAbsence >= threshold;
    }

    /// <summary>
    /// Independently cross-verify a discovered deposit's TRANSFER DETAILS —
    /// amount, recipient and inclusion tick — rather than trusting the single
    /// source that first reported it. Queries every source for the transfer by
    /// hash in a small tick window, and accepts only when at least
    /// <see cref="GatewayConfig.MinAgreeingSources"/> sources independently
    /// report the SAME (amount, tick) into the expected identity. The returned
    /// amount/tick are the agreed values — so a wrong discovery record cannot
    /// credit a wrong amount.
    /// </summary>
    public async Task<DepositVerification> VerifyIncomingTransferAsync(
        QubicIdentity identity, string txHash, uint aroundTick, uint window, CancellationToken ct)
    {
        var (srcs, threshold, wait) = await ResolveAuthorityAsync(ct).ConfigureAwait(false);
        if (wait) return new DepositVerification(false, 0, 0, 0, 0);

        uint lo = aroundTick > window ? aroundTick - window : 0;
        uint hi = aroundTick + window;

        var perSource = await Task.WhenAll(srcs.Select(async s =>
        {
            try { return (ok: true, list: await s.GetIncomingTransfersAsync(identity, lo, hi, ct).ConfigureAwait(false)); }
            catch { return (ok: false, list: (IReadOnlyList<IncomingTransfer>)Array.Empty<IncomingTransfer>()); }
        })).ConfigureAwait(false);

        int responding = 0;
        var matches = new List<IncomingTransfer>();
        foreach (var (ok, list) in perSource)
        {
            if (!ok) continue;
            responding++;
            // At most one transfer per source for a given tx hash into this identity.
            var m = list.FirstOrDefault(t =>
                string.Equals(t.TxHash, txHash, StringComparison.Ordinal) &&
                string.Equals(t.ToIdentity, identity.Identity, StringComparison.Ordinal));
            if (m.TxHash is not null && m.Amount > 0) matches.Add(m);
        }
        if (matches.Count == 0) return new DepositVerification(false, 0, 0, 0, responding);

        // Largest group that agrees on BOTH amount and inclusion tick wins.
        var group = matches.GroupBy(m => (m.Amount, m.Tick)).OrderByDescending(g => g.Count()).First();
        bool accepted = group.Count() >= threshold;
        return new DepositVerification(accepted, group.Key.Amount, group.Key.Tick, group.Count(), responding);
    }

    public async Task<BalanceVerdict> VerifyBalanceAsync(QubicIdentity identity, CancellationToken ct)
    {
        var (srcs, threshold, wait) = await ResolveAuthorityAsync(ct).ConfigureAwait(false);
        if (wait) return new BalanceVerdict(0, 0, 0, false, Array.Empty<BalanceReading>());

        var readings = await Task.WhenAll(srcs.Select(s => s.GetBalanceAsync(identity, ct))).ConfigureAwait(false);
        var live = readings.Where(r => r.Live).ToArray();
        if (live.Length == 0) return new BalanceVerdict(0, 0, 0, false, readings);

        // Group identical balances. A balance is accepted only when EXACTLY ONE value reaches the
        // threshold — if two different balances each have a quorum (a tie, possible with >= 2*threshold
        // sources) the sources genuinely disagree, so it is not accepted rather than resolved by
        // GroupBy order (#3).
        var groups = live.GroupBy(r => r.Amount).Select(g => (amount: g.Key, count: g.Count())).ToList();
        var meeting = groups.Where(g => g.count >= threshold).ToList();
        var top = groups.OrderByDescending(g => g.count).First();
        if (meeting.Count > 1)
        {
            _log.LogError("Conflicting balances for {Identity}: {Groups} — treating as unverifiable",
                identity.Identity, string.Join(", ", meeting.Select(g => $"{g.amount}×{g.count}")));
            return new BalanceVerdict(top.amount, top.count, live.Length, false, readings);
        }
        var accepted = meeting.Count == 1;
        var winner = accepted ? meeting[0] : top;
        return new BalanceVerdict(winner.amount, winner.count, live.Length, accepted, readings);
    }
}
