# Changelog

All notable changes to Qubic.Gateway are documented here.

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
