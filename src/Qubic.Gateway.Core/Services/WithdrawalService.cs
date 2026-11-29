using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Core.Entities;

namespace Qubic.Gateway.Core;

/// <summary>
/// Executes withdrawals (hot wallet → external identity) idempotently and
/// crash-safely. It owns no ledger: the amount and destination come from the
/// caller's request; resend is driven by chain truth. The idempotency key makes
/// a retried request (or a restart mid-flight) never double-pay.
/// </summary>
public sealed class WithdrawalService
{
    private readonly TransactionSubmitter _submitter;
    private readonly IStateStore _store;
    private readonly GatewayConfig _cfg;
    private readonly ILogger _log;
    private CancellationToken _background = CancellationToken.None;

    /// <summary>
    /// Token used for fire-and-forget execution so it is NOT tied to the request
    /// that submitted the withdrawal (otherwise completing the HTTP response
    /// cancels the in-flight broadcast). Set to the app-lifetime token at start.
    /// </summary>
    public void UseBackgroundToken(CancellationToken ct) => _background = ct;

    public event Action<WithdrawalRecord>? OnStatusChanged;

    public WithdrawalService(TransactionSubmitter submitter, IStateStore store, GatewayConfig cfg, ILogger<WithdrawalService>? log = null)
    {
        _submitter = submitter;
        _store = store;
        _cfg = cfg;
        _log = log ?? NullLogger<WithdrawalService>.Instance;
    }

    /// <summary>
    /// Request a withdrawal. Idempotent on <paramref name="idempotencyKey"/>:
    /// the key is claimed with an ATOMIC insert, so concurrent requests with the
    /// same key never both execute — the loser returns the winner's record and
    /// does not broadcast. Reusing a key with a different amount or destination is
    /// rejected (it would be an ambiguous, unsafe request).
    /// </summary>
    public async Task<WithdrawalRecord> WithdrawAsync(string idempotencyKey, string toIdentity, long amount, CancellationToken ct)
    {
        if (InputLimits.ValidateIdempotencyKey(idempotencyKey) is { } kErr) throw new ArgumentException(kErr);
        if (InputLimits.ValidateAmount(amount) is { } aErr) throw new ArgumentException(aErr);
        if (!QubicIdentity.TryParse(toIdentity, out var dest)) throw new ArgumentException("Invalid destination identity.");

        // Optional fail-fast underfunding guard (QG_REJECT_UNDERFUNDED). Only for GENUINELY NEW
        // requests (a replay of an existing key must return that record, not be re-judged on a
        // balance that may since have moved), and only when the balance could actually be
        // quorum-verified — an unverifiable balance never blocks, so a source hiccup can't take
        // withdrawals offline. The on-chain moneyFlew=false outcome remains the real backstop.
        if (_cfg.RejectUnderfundedWithdrawals &&
            await _store.GetWithdrawalAsync(idempotencyKey, ct).ConfigureAwait(false) is null)
        {
            var bal = await _submitter.VerifyHotBalanceAsync(ct).ConfigureAwait(false);
            if (bal.Accepted && bal.Amount < amount)
            {
                _log.LogWarning("Withdrawal REJECTED (underfunded) key={Key} requested={Amount} hotBalance={Balance}", idempotencyKey, amount, bal.Amount);
                throw new InsufficientBalanceException(bal.Amount, amount);
            }
        }

        var record = new WithdrawalRecord
        {
            IdempotencyKey = idempotencyKey,
            ToIdentity = toIdentity,
            Amount = amount,
            State = TxState.Pending,
            Schema = WithdrawalRecord.CurrentSchema   // stamp the guarantee: attempts are persisted before broadcast
        };

        // Atomically claim the key. If someone already holds it, we did NOT win.
        var won = await _store.TryInsertWithdrawalAsync(record, ct).ConfigureAwait(false);
        if (!won)
        {
            var existing = await _store.GetWithdrawalAsync(idempotencyKey, ct).ConfigureAwait(false)
                           ?? throw new InvalidOperationException("Withdrawal key contended but no record found.");
            // Reusing a key for a DIFFERENT withdrawal is a client bug, not idempotency — reject it.
            if (existing.Amount != amount || !string.Equals(existing.ToIdentity, toIdentity, StringComparison.Ordinal))
            {
                _log.LogWarning("Withdrawal key REUSE with different params key={Key} existing=({EAmt}->{EDest}) new=({NAmt}->{NDest}) — rejecting",
                    idempotencyKey, existing.Amount, existing.ToIdentity, amount, toIdentity);
                throw new ArgumentException($"Idempotency key '{idempotencyKey}' was already used for a different amount/destination.");
            }
            _log.LogInformation("Withdrawal idempotency HIT key={Key} state={State} tx={Hash} — returning existing, NOT resending",
                idempotencyKey, existing.State, existing.FinalHash);
            return existing;   // ← idempotency guard (no double-pay)
        }

        _log.LogInformation("Withdrawal ACCEPTED key={Key} dest={Dest} amount={Amount}", idempotencyKey, toIdentity, amount);
        OnStatusChanged?.Invoke(record);

        // Execute on the background token, NOT the request token.
        _ = ExecuteAsync(record, dest, _background); // fire-and-track; caller polls or receives webhook
        return record;
    }

    /// <summary>
    /// Re-drive any withdrawal left Pending by a crash. Call once at startup.
    /// Each is RECONCILED against chain truth before any replacement is signed:
    /// if a prior attempt already settled it is adopted, and only a verified miss
    /// leads to a fresh send — so a restart can never pay a withdrawal twice.
    /// </summary>
    public async Task ResumePendingAsync(CancellationToken ct)
    {
        foreach (var w in await _store.GetWithdrawalsAsync(ct).ConfigureAwait(false))
        {
            if (w.State != TxState.Pending) continue;
            if (w.HeldForReconciliation) { LogHeld(w); continue; } // already held; never auto-broadcast
            if (!QubicIdentity.TryParse(w.ToIdentity, out var dest)) continue;

            // A record with NO attempt evidence (no attempts, no hash) that was NOT
            // created by the current engine could have an untracked on-chain tx (the
            // old version could crash after broadcast, before recording the hash).
            // Re-sending would double-pay, so HOLD it for manual reconciliation
            // instead of broadcasting. Current-engine records persist the hash before
            // broadcast, so no-evidence there provably means "never broadcast" → safe.
            bool noEvidence = w.Attempts.Count == 0 && string.IsNullOrEmpty(w.FinalHash);
            if (noEvidence && w.Schema < WithdrawalRecord.CurrentSchema)
            {
                w.HeldForReconciliation = true;
                w.Error = "Held: pre-upgrade withdrawal with no attempt evidence; on-chain status unknown. Manual reconciliation required before it can be re-sent.";
                await _store.UpsertWithdrawalAsync(w, ct).ConfigureAwait(false);
                LogHeld(w);
                continue;
            }

            _log.LogWarning("Resuming interrupted withdrawal key={Key} dest={Dest} amount={Amount} priorAttempts={Attempts}",
                w.IdempotencyKey, w.ToIdentity, w.Amount, string.Join(",", w.Attempts.Select(a => $"{a.Hash}@{a.Tick}")));

            // Restore the tick reservations of any still-in-flight attempts BEFORE
            // kicking off recovery (and before new withdrawals race in), so a new
            // withdrawal for the same (dest, amount) can't reuse a live attempt's tick
            // and have both settle against one on-chain payment. Covers the legacy
            // single-hash case too (its TargetTick).
            var liveTicks = w.Attempts.Select(a => a.Tick).ToList();
            if (liveTicks.Count == 0 && !string.IsNullOrEmpty(w.FinalHash)) liveTicks.Add(w.TargetTick);
            var reservation = liveTicks.Count > 0 ? _submitter.ReserveAttemptTicks(dest, w.Amount, liveTicks) : null;

            _ = ResumeOneAsync(w, dest, reservation, ct);
        }
    }

    private void LogHeld(WithdrawalRecord w) =>
        _log.LogCritical("Withdrawal HELD for manual reconciliation key={Key} dest={Dest} amount={Amount} — pre-upgrade record with no attempt evidence; NOT broadcasting",
            w.IdempotencyKey, w.ToIdentity, w.Amount);

    private async Task ResumeOneAsync(WithdrawalRecord record, QubicIdentity dest, IDisposable? tickReservation, CancellationToken ct)
    {
        try
        {
            // Records written before the Attempts field existed (or by any path that
            // set FinalHash without an Attempts entry) still carry the last broadcast
            // hash + target tick. Reconstruct a synthetic attempt from them so a
            // legacy in-flight withdrawal is RECONCILED against chain truth rather
            // than blindly re-signed — otherwise an upgrade could pay it twice.
            if (record.Attempts.Count == 0 && !string.IsNullOrEmpty(record.FinalHash))
            {
                _log.LogWarning("Resume: backfilling reconciliation attempt from legacy fields key={Key} hash={Hash} tick={Tick}",
                    record.IdempotencyKey, record.FinalHash, record.TargetTick);
                record.Attempts.Add(new WithdrawalAttempt(record.FinalHash!, record.TargetTick));
            }

            // Effective count of prior attempts for budget/numbering. A legacy record
            // backfills only ONE attempt from FinalHash but its persisted Resends count
            // shows how many it already spent — carry that forward so an old record that
            // already exhausted its retries isn't handed a fresh budget (and the next
            // attempt is numbered correctly). Zero stays zero (a genuinely fresh send).
            int priorAttempts = record.Attempts.Count;
            if (priorAttempts > 0) priorAttempts = Math.Max(priorAttempts, record.Resends + 1);

            // Reconcile prior broadcast attempts FIRST — never sign a replacement
            // until we have confirmed the earlier ones did not (and cannot) settle.
            if (record.Attempts.Count > 0)
            {
                var reconciled = await _submitter.ReconcileAsync(record.Attempts, MakeProgress(record, ct), ct).ConfigureAwait(false);
                if (reconciled is not null)
                {
                    ApplyResult(record, reconciled);
                    await FinalizeAsync(record).ConfigureAwait(false);
                    return; // already terminal (confirmed/failed) — no replacement
                }

                // Prior attempts verified MISSED. A fresh send is now a RESEND, so it
                // is subject to the resend policy — honor it HERE too (the submitter
                // only enforces it after broadcasting, which on the resume path would
                // push one attempt past the budget / resend with auto-resend off).
                if (!_cfg.AutoResend || priorAttempts > _cfg.MaxResends)
                {
                    _log.LogWarning("Resume: verified miss but resend budget spent key={Key} priorAttempts={Attempts} maxResends={Max} autoResend={Auto} — marking Expired, NOT resending",
                        record.IdempotencyKey, priorAttempts, _cfg.MaxResends, _cfg.AutoResend);
                    record.State = TxState.Expired;
                    record.Error = $"Transaction missed its target tick and was not resent (attempts={priorAttempts}, maxResends={_cfg.MaxResends}, autoResend={_cfg.AutoResend}).";
                    await FinalizeAsync(record).ConfigureAwait(false);
                    return;
                }
            }
            // Verified miss within budget (or nothing ever broadcast) → safe to send.
            await ExecuteAsync(record, dest, ct, startAttempt: priorAttempts).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNotAnOutcome(ex, ct))
        {
            // Shutdown, or an indeterminate tracking stop — NOT an outcome. Leave the record
            // Pending with its attempt evidence; the next start reconciles it. No settlement event.
            _log.LogWarning("Withdrawal RESUME interrupted before an outcome key={Key} dest={Dest} amount={Amount} — staying Pending for the next resume ({Reason})",
                record.IdempotencyKey, record.ToIdentity, record.Amount,
                ex is TrackingIndeterminateException ? "tracking window elapsed" : "shutdown");
        }
        catch (Exception ex)
        {
            record.State = TxState.Failed;
            record.Error = ex.Message;
            _log.LogError(ex, "Withdrawal RESUME errored key={Key} dest={Dest} amount={Amount}", record.IdempotencyKey, record.ToIdentity, record.Amount);
            await FinalizeAsync(record).ConfigureAwait(false);
        }
        finally
        {
            // Release the restored tick reservations once this withdrawal is terminal.
            tickReservation?.Dispose();
        }
    }

    // Cancellation (shutdown) and an indeterminate tracking stop are NOT withdrawal outcomes:
    // the signed transaction may still land. The record must stay Pending — with its pre-broadcast
    // attempt evidence — so the next start reconciles it against chain truth. Finalizing here would
    // fabricate a terminal state (and a settlement webhook) for a payment that may yet confirm,
    // which an integrator acting on the event double-credits. See SEC-016.
    private static bool IsNotAnOutcome(Exception ex, CancellationToken ct) =>
        (ex is OperationCanceledException && ct.IsCancellationRequested) || ex is TrackingIndeterminateException;

    private Action<SubmitProgress> MakeProgress(WithdrawalRecord record, CancellationToken ct) => p =>
    {
        record.FinalHash = p.Hash;
        record.TargetTick = p.TargetTick;
        // MONOTONIC: never let the persisted resend count go DOWN. During recovery the
        // reconcile/track callbacks carry the reconstructed attempt's small index (e.g.
        // 0 for a legacy record's single backfilled attempt), which must not overwrite a
        // carried-forward Resends=3 — a crash before finalization would otherwise grant
        // the record a fresh budget on the next restart.
        if (p.Attempt > record.Resends) record.Resends = p.Attempt;
        if (!record.AllHashes.Contains(p.Hash)) record.AllHashes.Add(p.Hash);
        _ = _store.UpsertWithdrawalAsync(record, ct);
        OnStatusChanged?.Invoke(record);
    };

    private async Task ExecuteAsync(WithdrawalRecord record, QubicIdentity dest, CancellationToken ct, int startAttempt = 0)
    {
        try
        {
            // Durably record each attempt (hash + target tick + NUMBER) BEFORE broadcast.
            // Persisting the attempt number here (not just in the later progress write)
            // means a crash AFTER broadcast but BEFORE the first progress update can't
            // undercount the resend budget — the number is already on record.
            async Task OnAttemptPrepared(string hash, uint tick, int attempt)
            {
                record.FinalHash = hash;
                record.TargetTick = tick;
                if (attempt > record.Resends) record.Resends = attempt; // monotonic attempt number, persisted pre-broadcast
                if (!record.AllHashes.Contains(hash)) record.AllHashes.Add(hash);
                if (!record.Attempts.Any(a => a.Hash == hash)) record.Attempts.Add(new WithdrawalAttempt(hash, tick));
                await _store.UpsertWithdrawalAsync(record, ct).ConfigureAwait(false);
            }

            var result = await _submitter.SendAndConfirmAsync(dest, record.Amount, MakeProgress(record, ct), ct, OnAttemptPrepared, startAttempt).ConfigureAwait(false);
            ApplyResult(record, result);
        }
        catch (Exception ex) when (IsNotAnOutcome(ex, ct))
        {
            // Shutdown/cancellation or an indeterminate tracking stop is NOT a terminal outcome.
            // The tx may already be broadcast and still land; leave the record Pending (its
            // attempts are persisted) so the next start reconciles it against chain truth, and
            // emit NO settlement event. Finalizing as Failed here is the SEC-016 double-credit bug.
            _log.LogWarning("Withdrawal INTERRUPTED before an outcome key={Key} dest={Dest} amount={Amount} — staying Pending for resume reconcile ({Reason})",
                record.IdempotencyKey, record.ToIdentity, record.Amount,
                ex is TrackingIndeterminateException ? "tracking window elapsed" : "shutdown");
            return; // no FinalizeAsync — cancellation is not an outcome
        }
        catch (Exception ex)
        {
            record.State = TxState.Failed;
            record.Error = ex.Message;
            _log.LogError(ex, "Withdrawal ERRORED key={Key} dest={Dest} amount={Amount}", record.IdempotencyKey, record.ToIdentity, record.Amount);
        }
        await FinalizeAsync(record).ConfigureAwait(false);
    }

    private static void ApplyResult(WithdrawalRecord record, SubmitResult result)
    {
        record.State = result.State;
        record.FinalHash = result.FinalHash;
        record.TargetTick = result.FinalTargetTick;
        if (result.Resends > record.Resends) record.Resends = result.Resends; // monotonic (see MakeProgress)
        foreach (var h in result.AllHashes)
            if (!record.AllHashes.Contains(h)) record.AllHashes.Add(h);
        if (record.State == TxState.Expired)
            record.Error = $"Transaction missed its target tick after {record.Resends} resend(s).";
    }

    private async Task FinalizeAsync(WithdrawalRecord record)
    {
        record.ResolvedUtc = DateTime.UtcNow;
        // Persist the resolution AND its settlement event in ONE store transaction,
        // so a crash (or a failed enqueue) can never leave a resolved withdrawal
        // with no durable event for the webhook pump to deliver.
        // ALWAYS commit on CancellationToken.None: a terminal outcome that has already
        // been computed must become durable even when the app-lifetime token is already
        // cancelled (shutdown) — otherwise the commit would be skipped mid-write and a
        // settled withdrawal would look unresolved on restart (SEC-016).
        var evt = BuildSettlementEvent(record);
        await _store.CommitWithdrawalResolutionAsync(record, evt, CancellationToken.None).ConfigureAwait(false);
        var level = record.State == TxState.Confirmed ? LogLevel.Information : LogLevel.Warning;
        _log.Log(level, "Withdrawal RESOLVED key={Key} state={State} tx={Hash} resends={Resends} dest={Dest} amount={Amount}",
            record.IdempotencyKey, record.State, record.FinalHash, record.Resends, record.ToIdentity, record.Amount);
        OnStatusChanged?.Invoke(record);
    }

    /// <summary>Build the durable settlement event (stable id, idempotent) committed with the resolution.</summary>
    private static OutboxEvent BuildSettlementEvent(WithdrawalRecord w)
    {
        var type = w.State switch
        {
            TxState.Confirmed => "withdrawal.confirmed",
            TxState.Failed => "withdrawal.failed",
            TxState.Expired => "withdrawal.expired",
            _ => "withdrawal.updated"
        };
        var id = $"{type}:{w.IdempotencyKey}";
        return OutboxEvent.For(type, id, new
        {
            idempotencyKey = w.IdempotencyKey, toIdentity = w.ToIdentity, amount = w.Amount,
            state = w.State.ToString(), txHash = w.FinalHash, resends = w.Resends, error = w.Error
        });
    }
}
