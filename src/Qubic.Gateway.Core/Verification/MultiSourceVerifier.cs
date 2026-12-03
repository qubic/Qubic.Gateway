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

    public MultiSourceVerifier(IReadOnlyList<IChainSource> sources, GatewayConfig cfg)
    {
        _sources = sources;
        _cfg = cfg;
    }

    public IReadOnlyList<IChainSource> Sources => _sources;

    /// <summary>
    /// Agreed current tick. We take the MIN of live sources (the head all of
    /// them have reached) so we never target or confirm against a tick that
    /// only one optimistic endpoint claims to have. Sources are "in agreement"
    /// when their spread is within the configured tolerance.
    /// </summary>
    public async Task<TickConsensus> GetTickAsync(CancellationToken ct)
    {
        var readings = await Task.WhenAll(_sources.Select(s => s.GetTickAsync(ct))).ConfigureAwait(false);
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
        var inAgreement = bestCount >= _cfg.MinAgreeingSources;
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
        var readings = await Task.WhenAll(_sources.Select(s => s.GetTxStatusAsync(txHash, ct))).ConfigureAwait(false);
        var live = readings.Where(r => r.Live).ToArray();

        int confirmed = live.Count(r => r.State == TxState.Confirmed);
        int failed = live.Count(r => r.State == TxState.Failed);

        if (confirmed >= _cfg.MinAgreeingSources)
            return new TxVerdict(TxState.Confirmed, confirmed, live.Length, true, readings);
        if (failed >= _cfg.MinAgreeingSources)
            return new TxVerdict(TxState.Failed, failed, live.Length, true, readings);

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
        // An agreeing cluster of >= MinAgreeingSources sources has all reached a
        // head safely past the target tick (SafeHead is that cluster's MIN). Those
        // same sources are the ones that must then report explicit absence below,
        // so "enough sources have a head past the tick" is already guaranteed here.
        if (tick.SafeHead <= targetTick + _cfg.ExpiryGraceTicks) return false; // tick not safely past yet

        // Per source, read INDEX DEPTH FIRST, then the tx status — sequentially, so
        // the coverage we trust is observed NO LATER than the NotFound. (Reading them
        // in parallel allowed a source to answer NotFound while still behind, then
        // report a caught-up index, pairing a stale absence with fresh coverage and
        // faking a miss.) The index only advances, so "covered at the index read"
        // implies "covered at the later status read". Sources run in parallel.
        var probes = await Task.WhenAll(_sources.Select(async s =>
        {
            uint? ix;
            try { ix = await s.GetIndexedTickAsync(ct).ConfigureAwait(false); }
            catch { ix = null; }
            bool covered = ix is uint v && v > targetTick + _cfg.ExpiryGraceTicks;
            var status = await s.GetTxStatusAsync(txHash, ct).ConfigureAwait(false);
            return (status, covered);
        })).ConfigureAwait(false);

        if (probes.Count(p => p.status.Live) < _cfg.MinAgreeingSources) return false; // not enough visibility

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
        return coveringAbsence >= _cfg.MinAgreeingSources;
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
        uint lo = aroundTick > window ? aroundTick - window : 0;
        uint hi = aroundTick + window;

        var perSource = await Task.WhenAll(_sources.Select(async s =>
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
        bool accepted = group.Count() >= _cfg.MinAgreeingSources;
        return new DepositVerification(accepted, group.Key.Amount, group.Key.Tick, group.Count(), responding);
    }

    public async Task<BalanceVerdict> VerifyBalanceAsync(QubicIdentity identity, CancellationToken ct)
    {
        var readings = await Task.WhenAll(_sources.Select(s => s.GetBalanceAsync(identity, ct))).ConfigureAwait(false);
        var live = readings.Where(r => r.Live).ToArray();
        if (live.Length == 0) return new BalanceVerdict(0, 0, 0, false, readings);

        // Group identical balances; the largest agreeing group wins.
        var group = live.GroupBy(r => r.Amount).OrderByDescending(g => g.Count()).First();
        var accepted = group.Count() >= _cfg.MinAgreeingSources;
        return new BalanceVerdict(group.Key, group.Count(), live.Length, accepted, readings);
    }
}
