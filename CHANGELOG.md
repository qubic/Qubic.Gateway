# Changelog

All notable changes to Qubic.Gateway are documented here.

## [Unreleased] — 0.0.4 (in progress)

Follow-up fixes after the 0.0.3 Docker release: a deposit/sweep bookkeeping gap found in
external mainnet testing (#9), issues raised by an external code review of the `dev` branch
(a `/health` restart loop, config-validation and sweep-concurrency gaps), and an internal-audit
cleanup. No release yet.

### Fixed — reported issue (#9, external mainnet testing)
- **#9 (Med): a completed sweep never linked back to the deposits it moved.** A sweep's outcome
  was recorded only on the `SweepRecord`; the deposits that funded the swept balance kept
  `state: Credited` / `sweepTxHash: null`, so `GET /v1/deposits` gave no way to tell a credit still
  sitting on a deposit address from one already moved to the hot wallet. On a confirmed sweep the
  gateway now stamps the sweep's final tx hash onto every `Credited` deposit of that address and
  advances them to `Swept` (`SweepDepositLinker`). Linking is gated by the on-chain tick the swept
  balance was read as-of, so a deposit that arrives while the sweep is in flight (and was not part
  of the swept amount) correctly stays `Credited`. A different address's deposits are left untouched,
  and an already-`Swept` record is never relabelled by a later sweep.
- **#10 (High): adding a deposit address replayed the whole epoch and missed live deposits.** While
  Bob was backfilling it emits a `catchUpProgress` ping every 100k logs; the ping carries an epoch
  but no `logId`, so `TransferNotification.LogId` deserialized to `0`. On a fresh process (empty
  in-memory checkpoint map) that `(epoch, 0)` seeded a node's resume checkpoint and, once persisted,
  made the next re-subscribe (e.g. triggered by `POST /v1/deposit-addresses`) resume at
  `startLogId=1` — replaying the whole epoch and never seeing a subsequent deposit live. The deposit
  monitor now (a) ignores any notification without a real `logId` (`logId <= 0`) so a progress/keepalive
  ping neither credits nor moves the checkpoint, and (b) preloads each node's in-memory checkpoint
  from its durable cursor at startup so advances always go through `BobTransferCursor.Max` and a
  stray low cursor can never regress a node that has already progressed. (Root cause also fixed in
  the `Qubic.Bob` library — see below — so the library's internal reconnect no longer resumes at
  `startLogId=1` either; the gateway fix is self-contained and does not require that bump.)

### Fixed — external code review (dev branch)
- **H1 (High): `/health` returned 503 forever in authoritative mode → container restart loop.**
  The readiness check required `LiveSources >= QG_MIN_SOURCES`, but a healthy pure-authoritative
  decision consults a single source (`LiveSources = 1`), so with the default `QG_MIN_SOURCES=2`
  `/health` was pegged at 503 — and the compose healthcheck would restart a perfectly healthy
  deployment. Readiness now keys off `InAgreement`, which already honours the *effective*
  (gate-resolved) threshold: `MinAgreeingSources` in quorum mode, `1` in pure-authoritative mode.
  The `/health` `policy` field now also reflects authoritative mode instead of always showing the
  configured quorum.
- **M1 (Med): `Validate()` could pass a quorum the engine can never meet.** It counted raw entries
  (`1 + BobUrls.Count`) while the engine de-duplicates Bob endpoints against each other *and against
  the RPC URL*. A config such as `QG_BOB_URL=<the RPC URL>` with the default `2-of-N` passed
  validation yet left one real source → tick agreement never holds → silent brick. `Validate()` now
  counts the distinct, post-dedup source set (shared `NormalizeEndpoint`).
- **M2 (Med): concurrent sweeps of one address re-drained the balance.** Each `POST /v1/sweeps`
  built its own submitter/deconflicter, so two sweeps of the same deposit address both verified the
  full balance and both broadcast a drain. Funds stayed safe (identical transfers dedupe; a second
  drain fails on the emptied balance) but duplicate sends were issued and job states could
  over-report. The gateway now permits one in-flight sweep per address (an atomic per-address
  claim), rejecting a concurrent second with **409 Conflict**.
- **M3 (Med): sweep→deposit linking could mark not-yet-swept deposits `Swept`** (follow-up to #9) —
  now gated by the swept balance's as-of tick (see the #9 entry).

### Fixed — internal audit (dead property OutboxEvent.Attempts)
- **`OutboxEvent.Attempts` was a counter nothing ever advanced.** The webhook pump now records each
  failed delivery (`IStateStore.IncrementOutboxAttemptsAsync`, a no-op once delivered). Every webhook
  delivery log line (delivered / rejected / timed-out / failed) now carries `attempt=N`, so a
  struggling event is visible without correlating across lines.

### Fixed — code-review low/info items
- **L6: undisposed `HMACSHA256` per webhook delivery** — now uses the static `HMACSHA256.HashData`
  (no per-attempt instance to leak).
- **L7: `EngineRunner` ignored the host's startup-cancellation token** — a host that aborts startup
  (the engine's resume/reconcile can block up to `TrackMaxDuration`) now actually stops the engine,
  via a registration bridging the startup token to the engine CTS; long-lived loops still stop via
  `StopAsync`.
- **I5: misleading "durable backoff" comment** in the webhook pump — reworded; retries are at a fixed
  pump interval (by design, so a broken webhook stays loud), not exponential backoff.
- **I6: audit-log retention was 31 *files*, not 31 *days*** — `RollingInterval.Day` + size-rolling +
  `retainedFileCountLimit: 31` evicted older files on a busy day well before 31 days. Retention is now
  time-based (`retainedFileTimeLimit: 31 days`) with the file count kept only as a safety ceiling
  (100); README updated to match.

### Changed — dead code removed (code-review scan)
- Removed `GatewayConfig.TickPollInterval` — a config knob the engine never honored (polling uses
  `DepositPollInterval`, tracking uses `TrackPollInterval`), so exposing it only misled integrators.
- Added a composite-key caveat to `IStateStore.GetDepositAsync` (returns an arbitrary record for a
  hash paying several addresses; not used on any production path).
- Corrected the stale `SignedTx.Tx` doc: broadcast always sends `Raw` (Bob and RPC alike); `Tx` is
  the typed form retained for inspection, not for broadcasting.
- **Kept by design** (public DTOs/members on the `IChainSource`/`ISigner`/`IDepositAddressProvider`
  extension seams — the library exists for integrators to implement these, so "the reference engine
  doesn't read it" does not make it dead): `IncomingTransfer.FromIdentity`,
  `TxStatusReading.MoneyFlew/Tick`, `SignedTx.Tx`, `IDepositAddressProvider.HasSeeds` (+ impls),
  `DepositAddress.HasSeed`, `TickProvider.LastEffectiveOffset`, and `DepositMonitor.EffectiveMode`.

## [0.0.3] — 2026-12-21

Robustness work prompted by a 22-hour epoch-transition stress run, during which a
shared RPC (`rpc.qubic.org`) was HTTP-429 rate-limited for long stretches. The
gateway stayed fund-safe throughout (zero double-pays, every failure was a correct
"sources not in agreement" refusal), but the load it put on RPC and the way it
handled a throttled source both made the degradation worse than necessary.

### Fixed — reported issues (#2–#8, external mainnet testing)

- **#4 (Critical): default config never credited deposits.** `BobChainSource` read transfers via
  the typed `GetTransfersAsync`, whose params the public Bobs (1.5.x) reject, so no Bob ever
  returned transfer details and every deposit stuck at `Seen`. The gateway now reads
  `qubic_getQuTransfers` → per-hash `qubic_getTransactionReceipt`, summing the decoded QU_TRANSFER
  legs whose destination is the identity. These calls live in the **base library** (`Qubic.Bob`
  1.6.3: `GetQuTransfersAsync`, plus receipt `from`/`to`/`amount`/`logs[]`), not a gateway-local
  JSON-RPC client. Validated live against a public Bob.
- **#2 (High): 500 after the withdrawal had already started.** A non-ASCII/control idempotency key
  reached the `Location` header (Kestrel threw) and a `/` broke the GET route — both *after* the key
  was claimed and work began. `ValidateIdempotencyKey` now restricts the charset (ASCII letters,
  digits, `. _ : -`), so the request is rejected with 400 *before* the claim.
- **#5 (High): withdrawal finalized `Failed` before signing on a transient tick disagreement.**
  Target-tick selection now WAITS for the sources to agree (like tracking waits through a halt)
  instead of throwing an outcome; cancellation still stops it. `TickProvider.NextTargetTickAsync`
  throws a typed `TransientTickException` and the submitter uses a waiting variant.
- **#7 (High): one tx paying two watched addresses credited only the first.** Deposits are now keyed
  by **(tx hash, recipient)** (composite key + per-recipient outbox id), with an idempotent SQLite
  migration for existing rows; and the verifier/Bob read now **sum** all QU_TRANSFER legs to an
  identity (fixing the related multi-leg under-credit). Webhook dedupe key is now (txHash, identity).
- **#6 (Med): polling/catch-up skipped contract payouts (SendMany legs) when RPC was picked.** The
  scan now bounds the pass by the deepest answering **Bob** and MERGES every covering source over
  that range, so a contract payout (tx destination = contract) is captured. RPC-only unchanged.
- **#3 (Med): conflicting terminal verdicts / balance ties.** `VerifyTxAsync` returns
  *indeterminate* when both Confirmed and Failed reach the threshold (was: Confirmed won); a balance
  is accepted only when exactly one value reaches the threshold (no GroupBy-order tie-break). Source
  URLs were already de-duplicated in the engine.
- **#8 (Low): four edges.** Deposit-only mode now returns **503** for withdrawals before claiming the
  key; `/health` no longer flaps to 503 on each new deposit address (a resubscribe grace window);
  `QG_API_KEY` is now required when only a master secret is set (not just with a hot wallet); and the
  subscription resume cursor is now epoch-aware `(epoch, logId)` and passes `StartEpoch`.

### Dependencies
- **`Qubic.Bob` 1.6.1 → 1.6.3.** Adds `BobClient.GetQuTransfersAsync` and surfaces receipt
  `from`/`to`/`amount` plus decoded `logs[]` (`BobReceiptLog`) on `TransactionReceiptResponse`, so
  the gateway reads transfers through the typed client instead of a hand-rolled RPC client (#4/#6/#7).
  `GetQuTransfersAsync` now also windows a wide tick range by the node's cap
  (`BobClient.MaxQuTransfersTickSpan`) and merges the hashes, so the gateway no longer chunks or
  hardcodes the 1000-tick limit. Also adds `BobTransferCursor` — an epoch-aware, monotonic
  transfer-stream position (ordering, `Advance`, `ToResumeOptions`, `Int64` round-trip) — so the
  subscription resume logic lives in the library rather than the gateway (#8.4); a legacy bare-logId
  cursor still resumes unchanged.

### Fixed — audit log silently not written
- **The rolling audit file (`QG_LOG_FILE`) wrote nothing in production.** On a live
  node `/data/logs` stayed empty despite the sink being configured. Root cause
  (reproduced in a chiseled, read-only container): the file sink used `shared: true`
  **with** `rollOnFileSizeLimit`, which makes Serilog report the target as "locked" and
  write nothing there — and the failure was swallowed because SelfLog was never wired.
  Fix: drop `shared` (a single gateway process never needs cross-process shared writes),
  pre-create the log directory, and route Serilog's SelfLog to stderr so a broken sink
  can never fail silently again. Logger setup extracted to `AuditLogger` and tested.
  Verified end-to-end: the rebuilt image now writes the audit file under the exact
  read-only/non-root/`/data`-volume conditions where it previously produced nothing.

### Added — authoritative mode (own Bob as the sole source of truth)
- **`QG_AUTHORITATIVE_URL`** points the gateway at an own, trusted Bob node that becomes
  the **sole** source of truth for ALL verification — tick targeting, withdrawal
  confirm/fail, miss/resend, balance AND deposit credits — while it is healthy. Public
  RPC/Bob sources fall to **broadcast/redundancy only** and are not cross-checked. A
  deliberate single-node trust model that sidesteps public-source rate-limits and drift;
  the startup safety warning states that multi-source Byzantine protection is disabled.
- **Fallback is a switch** (`QG_AUTHORITATIVE_FALLBACK`, default `wait`): if the own Bob
  goes down or out of sync (tick frozen past `QG_AUTHORITATIVE_MAX_STALENESS_SECONDS`,
  default 15 s), the gateway either **waits** for it to recover (never lets public sources
  decide) or falls back to the normal multi-source **quorum**. Every "wait" outcome reuses
  the existing degraded-but-safe handling (refuse/retry), so nothing settles on an
  unverified fact. Implemented as an authority gate in `MultiSourceVerifier`; +8 tests
  (`AuthoritativeModeTests`). Off by default.

### Changed — tick-agreement tolerance
- **Tick-agreement tolerance is now configurable and defaults to 10 ticks** (was a
  hardcoded 3) via `QG_TICK_TOLERANCE`. Small inter-node drift — common under load and
  at epoch rollover — no longer collapses the quorum (on the stress run, ~42% of the
  "not in agreement" refusals were a ≤10-tick two-source drift). Affects tick TARGETING
  only; credit/settlement verification still requires exact agreement.

### Added — rate-limit robustness
- **Coalesced tick reads (b1).** Concurrent in-flight trackers now share one
  multi-source tick consensus within a short TTL (single-flight) instead of each
  fanning a full read every poll — removing the per-transaction tick-read
  amplification that helped trip RPC's rate limit. Tunable via `QG_TICK_CACHE_MS`
  (deployed default 900 ms; `MultiSourceVerifier.GetTickCachedAsync`). Library
  default is 0 (disabled) so library/test callers stay deterministic.
- **Per-source rate-limit cooldown (b2).** When a source returns HTTP 429 / "Too
  Many Requests", it is parked for `QG_SOURCE_COOLDOWN_SECONDS` (deployed default
  5 s) — skipped during the window rather than hammered on every poll (which also
  drove the eject/rejoin churn behind each 429). A parked source simply abstains
  from the quorum, so it can only reduce load, never cause a false credit
  (`CooldownChainSource`).

### Tests
- +10 discriminating tests (`RobustnessTests`): tick-read coalescing (TTL reuse,
  zero-TTL bypass, TTL refresh, concurrent single-flight) and the 429 cooldown
  (park/skip, retry-after-window, healthy-never-parks, 429-only classification,
  broadcast skip), plus 4 for the audit-sink fix (`AuditLoggerTests`), 2 for the tick
  tolerance, and 8 for authoritative mode, plus 23 for the reported-issue fixes
  (`IssueFixTests`). Suite now **200** tests.

## [0.0.2] — 2026-11-29

Security-hardening release. Responds to the independent audit **QG-SEC-2026-001
v4.0** (conducted against the 0.0.1 release, commit `40bb844`). The two High
findings and the Medium/Low findings that held up on review are fixed; each fix
ships with a test that fails against 0.0.1. No API or config breaking changes —
every new control is additive and off by default unless noted.

### Fixed — correctness / fund safety
- **Graceful shutdown no longer risks a double-credit (SEC-016, High).** A
  withdrawal interrupted by cooperative cancellation (container stop, resume
  sweep cut short) is left **Pending** for restart reconciliation instead of
  being finalized as `Failed` with a `withdrawal.failed` webhook. Cancellation
  is not an outcome; only a genuine chain result (`confirmed`/`failed`/`expired`)
  finalizes a record.
- **Tracking cap is gated on tick progression.** The indeterminate-tracking
  timeout (`TrackMaxDuration`, default 10 min) now only accrues while the
  network's safe head is advancing. A halted chain (e.g. an epoch transition gap)
  never trips the cap — the gateway simply waits for the network to resume rather
  than giving up on an in-flight transaction.

### Added — defence in depth
- **Optional underfunded-withdrawal rejection (`QG_REJECT_UNDERFUNDED`, default
  off).** When on, a withdrawal whose amount exceeds the **quorum-verified**
  hot-wallet balance is rejected up front with **HTTP 422** instead of being
  broadcast as a transaction the chain would include with `moneyFlew=false`.
  Advisory: an unverifiable balance never blocks (fail-open), so correctness
  still rests on the chain. Off by default = one less balance read per
  withdrawal.
- **Constant-time secret comparison** for the API key, signer key, and webhook
  HMAC verification (`SecretComparer`, SHA-256 + `FixedTimeEquals`), closing a
  timing side channel on secret length/content.
- **Mandatory webhook secret.** If `QG_WEBHOOK_URL` is set, `QG_WEBHOOK_SECRET`
  is now required (≥ 16 bytes) — an empty secret keys the HMAC with a
  publicly-computable value, so the gateway refuses to start.
- **Per-signature amount ceiling** enforced in the signer and in
  `SignAuthorizationPolicy` (`QG_SIGN_MAX_AMOUNT` / hard `InputLimits.MaxAmount`),
  capping the drain any single request can cause.
- **Input bounds** on all `/v1/*` and signer endpoints (user id, idempotency
  key, amount) via `InputLimits`, plus Kestrel request-body caps (gateway 64 KB,
  signer 32 KB).
- **Outbound redirects disabled** on every HttpClient
  (`SocketsHttpHandler { AllowAutoRedirect = false }`) to prevent header /
  credential leakage to a redirected host; response buffers bounded.
- **Config safety warnings** logged at startup for weak settings
  (`MinAgreeingSources=1`, tick offset at the hard floor, low auto lead).

### Changed
- SQLite durability raised to `PRAGMA synchronous=FULL` (with `busy_timeout`),
  so a committed withdrawal/sweep record survives an OS-level crash.
- `EngineRunner.StopAsync` drains cooperatively (bounded 2 s) so in-flight work
  reaches a safe Pending state before exit.

### Docs / tests
- README hardening section, `docs/INTEGRATION.md`, and `.env.example` updated
  for the new controls and the mandatory webhook secret.
- Test suite grown to **153** tests; the security fixes are covered by
  discriminating tests that fail against 0.0.1.

## [0.0.1] — initial release

First public release of Qubic.Gateway: self-hostable Qubic deposit/withdrawal
chain adapter (deterministic deposit addresses, multi-source finality
verification, tracked sweeps, idempotent auto-resending withdrawals, signed
webhooks, optional seedless/remote-signer mode). Audited as QG-SEC-2026-001.

[0.0.2]: https://github.com/qubic/Qubic.Gateway/releases/tag/v0.0.2
[0.0.1]: https://github.com/qubic/Qubic.Gateway/releases/tag/v0.0.1
