using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>A step in a transaction's life, surfaced for logging / UI.</summary>
public sealed record SubmitProgress(string Phase, string Hash, uint TargetTick, int Attempt, string Detail);

/// <summary>Final outcome of a submit-and-confirm operation.</summary>
public sealed record SubmitResult(TxState State, string FinalHash, uint FinalTargetTick, int Resends, IReadOnlyList<string> AllHashes);

/// <summary>
/// Builds, signs, broadcasts and tracks a transfer to a terminal outcome,
/// auto-resending with a fresh target tick when a transaction misses its tick.
///
/// This is the Qubic-specific correctness core an exchange must get right:
///   * a tx targets a tick and is dropped if not included by then (no mempool);
///   * ticks are final, so a missed tx can NEVER land later → resending is safe;
///   * resend only on a verified miss, never on an included-but-failed tx.
/// </summary>
public sealed class TransactionSubmitter
{
    private readonly MultiSourceVerifier _verifier;
    private readonly TickProvider _tick;
    private readonly ISigner _signer;
    private readonly GatewayConfig _cfg;
    private readonly ILogger _log;
    // Extra broadcast-only targets (e.g. direct core peers) pushed to alongside the
    // RPC/Bob sources for the best propagation coverage. Volatile: set once at
    // startup (possibly after async DNS resolution), read on the broadcast path.
    private volatile IReadOnlyList<ITxBroadcaster> _extraBroadcasters;
    // One shared de-conflicter per submitter: all withdrawals from the single hot
    // wallet share it, so concurrent identical transfers never collide on a tick.
    private readonly TransferDeconflicter _deconflicter = new();

    /// <summary>Global feed of all progress across every submission (for a live UI/log).</summary>
    public event Action<SubmitProgress>? OnProgress;

    /// <summary>
    /// Restore the tick reservations of still-in-flight attempts (called on restart
    /// before accepting new withdrawals). Holds each prior attempt's (dest, amount,
    /// tick) so a concurrent new withdrawal for the same pair can't reuse a live
    /// attempt's tick and collapse both into one on-chain payment. Dispose when the
    /// withdrawal reaches a terminal outcome.
    /// </summary>
    public IDisposable ReserveAttemptTicks(QubicIdentity destination, long amount, IEnumerable<uint> ticks)
    {
        var holds = ticks.Distinct().Select(t => (IDisposable)_deconflicter.ReserveExact(destination, amount, t)).ToList();
        return new CompositeReservation(holds);
    }

    private sealed class CompositeReservation : IDisposable
    {
        private readonly List<IDisposable> _holds;
        public CompositeReservation(List<IDisposable> holds) => _holds = holds;
        public void Dispose() { foreach (var h in _holds) h.Dispose(); }
    }

    public TransactionSubmitter(MultiSourceVerifier verifier, TickProvider tick, ISigner signer, GatewayConfig cfg,
        ILogger<TransactionSubmitter>? log = null, IReadOnlyList<ITxBroadcaster>? extraBroadcasters = null)
    {
        _verifier = verifier;
        _tick = tick;
        _signer = signer;
        _cfg = cfg;
        _log = log ?? NullLogger<TransactionSubmitter>.Instance;
        _extraBroadcasters = extraBroadcasters ?? Array.Empty<ITxBroadcaster>();
    }

    /// <summary>
    /// Add broadcast-only targets after construction (e.g. core peers resolved via
    /// DNS at startup). Call before withdrawals begin; the combined list is swapped
    /// in atomically.
    /// </summary>
    public void AddBroadcasters(IEnumerable<ITxBroadcaster> broadcasters)
    {
        var combined = _extraBroadcasters.Concat(broadcasters).ToList();
        _extraBroadcasters = combined;  // volatile write; read by BroadcastEverywhereAsync
    }

    /// <summary>
    /// Quorum-verify the balance of the signing (hot) identity. Used by the optional pre-send
    /// underfunding guard; returns the full verdict so the caller can tell "verified and short"
    /// from "could not be verified" (the latter must not block a withdrawal).
    /// </summary>
    public Task<BalanceVerdict> VerifyHotBalanceAsync(CancellationToken ct) =>
        _verifier.VerifyBalanceAsync(_signer.SourceIdentity, ct);

    /// <summary>
    /// Send and confirm a transfer. <paramref name="onProgress"/> is a per-call
    /// callback (safe under concurrency, unlike the shared event).
    /// <paramref name="onAttemptPrepared"/> is awaited with (hash, targetTick, attempt)
    /// BEFORE the transaction is broadcast, so the caller can durably record the
    /// attempt — including its NUMBER — first, guaranteeing a broadcast tx can never
    /// be lost by a crash, that restart can reconcile it, and that the resend budget
    /// can't be undercounted by a crash between broadcast and the first progress write.
    /// </summary>
    public async Task<SubmitResult> SendAndConfirmAsync(QubicIdentity destination, long amount, Action<SubmitProgress>? onProgress, CancellationToken ct,
        Func<string, uint, int, Task>? onAttemptPrepared = null, int startAttempt = 0)
    {
        void Report(SubmitProgress p) { onProgress?.Invoke(p); OnProgress?.Invoke(p); }
        var hashes = new List<string>();
        for (int attempt = startAttempt; ; attempt++)
        {
            // Wait through a transient "sources not in agreement" rather than letting it finalize
            // a not-yet-signed withdrawal as Failed (issue #5). Applies to every attempt/resend.
            var baseTarget = await _tick.NextTargetTickWaitingAsync(ct, _cfg.TrackPollInterval).ConfigureAwait(false);
            // Reserve a unique (dest, amount, tick): if another in-flight transfer
            // already targets this tuple, bump to the next free tick so the two
            // never become byte-identical (and get deduped to one) on-chain. Held
            // for this attempt's lifetime; released on resend or terminal outcome.
            using var reservation = _deconflicter.Reserve(destination, amount, baseTarget);
            var target = reservation.Tick;
            if (target != baseTarget)
                _log.LogInformation("Tick de-conflict: dest={Dest} amount={Amount} base tick {Base} already in flight → targeting {Target}",
                    destination.Identity, amount, baseTarget, target);
            var signed = await _signer.SignTransferAsync(destination, amount, target, ct).ConfigureAwait(false);
            var hash = signed.Hash ?? throw new InvalidOperationException("Signer returned an unsigned transaction.");
            hashes.Add(hash);

            // Persist the signed attempt BEFORE broadcasting. If we crash between
            // here and inclusion, the hash+tick are already on record, so restart
            // reconciles instead of blindly re-signing (no double-pay).
            if (onAttemptPrepared is not null) await onAttemptPrepared(hash, target, attempt).ConfigureAwait(false);

            // Broadcast is BEST-EFFORT: even if every call throws/times out, a node
            // may have ACCEPTED the transfer before its response failed. We must NOT
            // conclude failure from a broadcast error — the attempt is persisted, so
            // we always TRACK it to chain truth. Only a tick safely past with a
            // covering quorum of absence makes it a (safe-to-resend) miss.
            bool anyAccepted = await BroadcastEverywhereAsync(signed, ct).ConfigureAwait(false);
            // All routes failed → re-send the SAME bytes a few times, with a real delay
            // between tries (BroadcastRetryDelay) so we don't hammer the nodes. Identical
            // (source,dest,amount,tick) is idempotent on-chain, so this safely rides out
            // a transient blip and still lands in the ORIGINAL tick (no new tick, no
            // double-pay) as long as the retries finish inside the lead window. Stop as
            // soon as one source acks.
            for (int rb = 0; !anyAccepted && rb < _cfg.BroadcastRetries; rb++)
            {
                try { await Task.Delay(_cfg.BroadcastRetryDelay, ct).ConfigureAwait(false); } catch { break; }
                _log.LogWarning("Re-broadcasting same tx (no source acked) hash={Hash} tick={Target} retry={Retry}/{Max}", hash, target, rb + 1, _cfg.BroadcastRetries);
                anyAccepted = await BroadcastEverywhereAsync(signed, ct).ConfigureAwait(false);
            }
            Report(new SubmitProgress("broadcast", hash, target, attempt,
                (attempt == startAttempt ? "initial broadcast" : $"resend #{attempt}") +
                (anyAccepted ? "" : " (no source acked — tracking anyway; a node may have accepted on timeout)")));

            var outcome = await TrackToOutcomeAsync(hash, target, attempt, Report, ct).ConfigureAwait(false);
            if (outcome == TxState.Confirmed)
            {
                _log.LogInformation("Tx CONFIRMED hash={Hash} targetTick={Target} attempt={Attempt} dest={Dest} amount={Amount}",
                    hash, target, attempt, destination.Identity, amount);
                Report(new SubmitProgress("confirmed", hash, target, attempt, "verified across sources"));
                return new SubmitResult(TxState.Confirmed, hash, target, attempt, hashes);
            }
            if (outcome == TxState.Failed)
            {
                _log.LogWarning("Tx FAILED (included, no money moved) hash={Hash} targetTick={Target} attempt={Attempt} dest={Dest} amount={Amount}",
                    hash, target, attempt, destination.Identity, amount);
                Report(new SubmitProgress("failed", hash, target, attempt, "included but execution failed (no money moved)"));
                return new SubmitResult(TxState.Failed, hash, target, attempt, hashes);
            }

            // outcome == Expired (missed its tick)
            Report(new SubmitProgress("expired", hash, target, attempt, "missed target tick"));
            if (!_cfg.AutoResend || attempt >= _cfg.MaxResends)
            {
                _log.LogWarning("Tx EXPIRED and not resent hash={Hash} targetTick={Target} attempt={Attempt} autoResend={AutoResend} maxResends={Max}",
                    hash, target, attempt, _cfg.AutoResend, _cfg.MaxResends);
                return new SubmitResult(TxState.Expired, hash, target, attempt, hashes);
            }
            _log.LogWarning("Tx missed target tick {Target} (hash={Hash}); RESENDING with a fresh tick (next attempt {Next}/{Max})",
                target, hash, attempt + 1, _cfg.MaxResends);
            // loop → resend with a fresh target tick
        }
    }

    /// <summary>
    /// Reconcile previously-broadcast attempts against chain truth before any
    /// replacement is signed — the crash-safety guard for restart. Returns a
    /// terminal <see cref="SubmitResult"/> when a prior attempt already settled
    /// (Confirmed is adopted as-is; a verified Failed is terminal and not resent),
    /// or <c>null</c> only when the most recent attempt is a VERIFIED miss, so a
    /// replacement is safe to sign. While any prior attempt could still be
    /// landing, this tracks it rather than signing a new transfer.
    /// </summary>
    public async Task<SubmitResult?> ReconcileAsync(IReadOnlyList<WithdrawalAttempt> priorAttempts, Action<SubmitProgress>? onProgress, CancellationToken ct)
    {
        if (priorAttempts is null || priorAttempts.Count == 0) return null;
        void Report(SubmitProgress p) { onProgress?.Invoke(p); OnProgress?.Invoke(p); }
        var hashes = priorAttempts.Select(a => a.Hash).ToList();
        int lastIdx = priorAttempts.Count - 1;

        // Drive EVERY prior attempt to a DEFINITIVE outcome before concluding. We only
        // resend when all are definitively non-confirmed (verified-missed, or included-
        // but-failed with no money moved). If ANY attempt is still indeterminate,
        // TrackToOutcomeAsync BLOCKS until it resolves — so we never sign a replacement
        // while an older attempt might still be landing (that would double-pay). This
        // matters for legacy/carried-forward records whose earlier attempts used weaker
        // expiry checks and so can't be dismissed by a single status read.
        SubmitResult? confirmed = null;
        int confirmedCount = 0;
        var last = priorAttempts[lastIdx];
        TxState lastOutcome = TxState.Expired;
        for (int i = 0; i < priorAttempts.Count; i++)
        {
            var a = priorAttempts[i];
            _log.LogInformation("Reconcile: resolving prior attempt {Idx}/{Total} hash={Hash} tick={Tick}", i + 1, priorAttempts.Count, a.Hash, a.Tick);
            var outcome = await TrackToOutcomeAsync(a.Hash, a.Tick, i, Report, ct).ConfigureAwait(false);
            if (outcome == TxState.Confirmed)
            {
                confirmedCount++;
                confirmed ??= new SubmitResult(TxState.Confirmed, a.Hash, a.Tick, lastIdx, hashes);
                _log.LogWarning("Reconcile: prior attempt CONFIRMED on-chain hash={Hash} tick={Tick} — will adopt, NOT resend", a.Hash, a.Tick);
                // keep resolving the rest only to DETECT an already-happened double-settle
            }
            if (i == lastIdx) lastOutcome = outcome;
        }

        // Confirmed (money moved) always wins and is adopted — never resend over it.
        if (confirmed is not null)
        {
            if (confirmedCount > 1)
                _log.LogCritical("Reconcile: {Count} prior attempts CONFIRMED on-chain for one withdrawal — a double-settle ALREADY occurred. hashes={Hashes}",
                    confirmedCount, string.Join(",", hashes));
            return confirmed;
        }
        // No confirm. An included-but-FAILED newest attempt is terminal (consistent with
        // "a failed execution is not resent"); otherwise all are verified misses → resend.
        if (lastOutcome == TxState.Failed)
        {
            _log.LogWarning("Reconcile: newest prior attempt FAILED (included, no money) hash={Hash} tick={Tick} — terminal, NOT resending", last.Hash, last.Tick);
            return new SubmitResult(TxState.Failed, last.Hash, last.Tick, lastIdx, hashes);
        }

        _log.LogWarning("Reconcile: all prior attempts resolved non-confirmed; a replacement is now safe to sign. attempts={Attempts}", priorAttempts.Count);
        return null; // every prior attempt definitively did not pay → caller may resend
    }

    /// <summary>
    /// Broadcast to every source. Returns true if at least one source acked.
    /// NEVER throws on rejection/timeout: a broadcast error is not proof the
    /// network didn't receive the tx (a node can accept it before its response
    /// times out), so the caller tracks the persisted hash to chain truth instead
    /// of treating a broadcast error as a terminal failure (which could mark a
    /// paid withdrawal Failed).
    /// </summary>
    private async Task<bool> BroadcastEverywhereAsync(SignedTx signed, CancellationToken ct)
    {
        // Fan out to EVERY route — RPC + each Bob + each core peer — CONCURRENTLY, so
        // a slow/timing-out route never delays the others (each target is a distinct
        // client, called once, so there are no concurrent calls to a single client).
        async Task<(string name, bool ok, string? err)> Push(string name, Func<CancellationToken, Task> send)
        {
            // Cap each route so one slow/hung route can't hold up the others (which may
            // already have acked) past the tick-lead window. A timed-out route counts as
            // failed; the tx is tracked to chain truth regardless, so nothing is lost.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_cfg.BroadcastTimeout);
            try { await send(cts.Token).ConfigureAwait(false); return (name, true, null); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
            { return (name, false, $"timeout after {_cfg.BroadcastTimeout.TotalSeconds:0.#}s"); }
            catch (Exception ex) { return (name, false, ex.Message); }
        }

        var tasks = new List<Task<(string name, bool ok, string? err)>>(_verifier.Sources.Count + _extraBroadcasters.Count);
        foreach (var s in _verifier.Sources) tasks.Add(Push(s.Name, t => s.BroadcastAsync(signed, t)));
        foreach (var b in _extraBroadcasters) tasks.Add(Push(b.Name, t => b.BroadcastAsync(signed, t)));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        var accepted = results.Where(r => r.ok).Select(r => r.name).ToList();
        var errors = results.Where(r => !r.ok).Select(r => $"{r.name}: {r.err}").ToList();
        if (accepted.Count == 0)
            _log.LogError("Broadcast acked by NO route (tracking the persisted tx anyway — a node may have accepted on timeout). hash={Hash} errors={Errors}",
                signed.Hash, string.Join("; ", errors));
        else
            _log.LogInformation("Broadcast hash={Hash} acceptedBy={Accepted} failedOn={Failed}",
                signed.Hash, string.Join(",", accepted), errors.Count == 0 ? "(none)" : string.Join("; ", errors));
        return accepted.Count > 0;
    }

    /// <summary>Poll until the tx reaches a terminal state or is a verified miss.</summary>
    private async Task<TxState> TrackToOutcomeAsync(string hash, uint target, int attempt, Action<SubmitProgress> report, CancellationToken ct)
    {
        // Bound the otherwise-unbounded poll loop, but ONLY against the genuine pathology: a source
        // stuck serving ambiguous status while the chain keeps ticking forward, so neither a confirm
        // NOR a provable miss ever forms. The cap therefore accrues ONLY wall-clock during which the
        // agreed head actually ADVANCED; it does NOT run while the network is halted or sources
        // disagree (e.g. an epoch transition: the chain stops, then resumes at a higher tick). There
        // the gateway simply WAITS for ticks to resume — a pause is not an indeterminate tx. When the
        // cap is reached we must not GUESS an outcome (a wrong miss resends → double-pay), so we
        // surface an indeterminate result and the caller leaves the withdrawal Pending to reconcile.
        // 0/negative disables the cap. See SEC-016.
        TimeSpan progressing = TimeSpan.Zero;
        uint? lastHead = null;
        var lastPoll = DateTime.UtcNow;
        while (true)
        {
            await Task.Delay(_cfg.TrackPollInterval, ct).ConfigureAwait(false);
            var now = DateTime.UtcNow;

            var verdict = await _verifier.VerifyTxAsync(hash, ct).ConfigureAwait(false);
            if (verdict.Accepted && verdict.State == TxState.Confirmed) return TxState.Confirmed;
            if (verdict.Accepted && verdict.State == TxState.Failed) return TxState.Failed;

            // One head read, shared by the miss check and the progression timer below.
            // Coalesced (b1): concurrent in-flight trackers share one multi-source read
            // within TickCacheTtl instead of each fanning a full read every poll.
            var head = await _verifier.GetTickCachedAsync(_cfg.TickCacheTtl, ct).ConfigureAwait(false);
            if (await _verifier.IsDefinitivelyMissedAsync(hash, target, head, ct).ConfigureAwait(false))
                return TxState.Expired;

            // Accrue toward the cap only when the chain is in agreement AND its head moved forward
            // since the last poll. A halt (head frozen) or a disagreeing/transitioning network
            // accrues nothing, so tracking waits indefinitely for the chain to progress.
            if (head.InAgreement && lastHead is uint prev && head.SafeHead > prev)
                progressing += now - lastPoll;
            if (head.InAgreement) lastHead = head.SafeHead;
            lastPoll = now;

            if (_cfg.TrackMaxDuration > TimeSpan.Zero && progressing > _cfg.TrackMaxDuration)
            {
                _log.LogError("Tx tracking INDETERMINATE after {Window} of tick PROGRESSION (a source is stuck ambiguous while the chain advanced): neither confirmed nor a provable miss. hash={Hash} tick={Target} — leaving Pending for reconciliation",
                    _cfg.TrackMaxDuration, hash, target);
                throw new TrackingIndeterminateException(hash, target);
            }

            report(new SubmitProgress("pending", hash, target, attempt,
                $"{verdict.Agreeing}/{verdict.LiveSources} sources, awaiting tick {target}"));
        }
    }
}
