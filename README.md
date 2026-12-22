# Qubic.Gateway

Programmatic **deposits & withdrawals** for Qubic — a self-hostable hot-wallet
service that handles the chain-specific hard parts (tick targeting, auto-resend,
multi-source verification) so an integrator writes **no on-chain code**.

You run it as a Docker container and talk to it over a small REST + webhook API.
It is built entirely on the public Qubic NuGet packages, so anyone can run it.

> **Not a ledger.** The gateway is a *chain adapter*: it is authoritative over
> on-chain state, transaction execution and idempotency — never over user
> balances. The integrator (exchange, custodian, PSP, payout system) keeps its
> own ledger of record and reconciles against the gateway's events.

The published image is **[`qubiccore/gateway`](https://hub.docker.com/r/qubiccore/gateway)**.

---

## Run it

You run the gateway with **Docker Compose** — it is the supported way to run it.
Grab two files from this repo — [`docker-compose.yml`](docker-compose.yml) and
[`.env.example`](.env.example) — and go:

```bash
cp .env.example .env            # fill in your secrets & options (see below)
docker compose pull             # pull qubiccore/gateway + qubiccore/gateway-websim
docker compose up -d

# gateway API   → http://localhost:8085
# web simulator → http://localhost:8090
docker compose logs -f gateway  # follow the structured audit log
```

**`.env` is the only file you edit.** The compose file wires every value from it
into the containers, sets the hardening (read-only root, dropped capabilities,
loopback-only ports) and the `/data` volume (state DB + rolling audit log), and
adds the **web simulator** — a dashboard for watching deposits, withdrawals and
source consensus. With nothing set beyond the secrets it runs against mainnet
`rpc.qubic.org` **plus** the two public Bob nodes (`bobnet.qubic.li`,
`bob.qubic.global`) — three sources, **2-of-3** agreement — out of the box.

```bash
docker compose pull && docker compose up -d   # upgrade to the latest image
docker compose down                           # stop (add -v to also wipe state)
```

All ports bind to loopback — front them with a TLS proxy for anything public.
For the **seedless** deployment (gateway holds no secrets; a separate signer
does) use `docker-compose.seedless.yml` — see [Seedless mode](#seedless-mode).

> The compose file also carries a `build:` section, so from a full source
> checkout `docker compose up -d --build` builds the images locally instead of
> pulling.

### Tags

| Tag | What |
|---|---|
| `qubiccore/gateway:latest` · `:0.0.1` | the gateway — current release `0.0.1` |
| `qubiccore/gateway-websim:latest` · `:0.0.1` | the web simulator (demo UI) |
| `qubiccore/gateway-signer:latest` · `:0.0.1` | the remote signer for [seedless mode](#seedless-mode) |

---

## Configuration (env)

| Var | Meaning |
|---|---|
| `QG_RPC_URL` | RPC endpoint (default `https://rpc.qubic.org`) |
| `QG_BOB_URL` | Bob endpoints (comma-separated). Empty → the two public Bobs; `none` → RPC-only |
| `QG_MIN_SOURCES` | sources that must agree before a credit/send (default `min(2, #sources)`) |
| `QG_TICK_TOLERANCE` | how near (ticks) sources must be to count as agreeing on the head (default `10`); tick-targeting only |
| `QG_TICK_CACHE_MS` | reuse one tick consensus across concurrent trackers for this long (default `900`; cuts RPC load) |
| `QG_SOURCE_COOLDOWN_SECONDS` | park a source that returns HTTP 429 for this long instead of hammering it (default `5`) |
| `QG_AUTHORITATIVE_URL` | own, trusted Bob to use as the **sole** source of truth while healthy — see [authoritative mode](#authoritative-mode). Empty = normal quorum |
| `QG_AUTHORITATIVE_FALLBACK` | if the authoritative Bob is down/out-of-sync: `wait` (default) or `quorum` |
| `QG_AUTHORITATIVE_MAX_STALENESS_SECONDS` | tick-advance staleness before the authoritative Bob is deemed out-of-sync (default `15`) |
| `QG_HOT_SEED` | hot-wallet seed (55 letters); required for withdrawals (omit for deposit-only) |
| `QG_MASTER_SECRET` | secret from which per-user deposit seeds are derived (keep in a vault) |
| `QG_API_KEY` | key clients must send as `X-API-Key` on `/v1/*`. Required when a hot wallet is configured — the gateway refuses to start without it unless `QG_ALLOW_NO_AUTH=true` |
| `QG_ALLOW_NO_AUTH` | `true` to run the fund-moving `/v1` API with no `QG_API_KEY` (dev / trusted-network only) |
| `QG_WEBHOOK_URL` | where deposit/withdrawal events are POSTed |
| `QG_WEBHOOK_SECRET` | HMAC-SHA256 key for the `X-Qubic-Signature` on webhooks (required, ≥16 bytes, when `QG_WEBHOOK_URL` is set) |
| `QG_AUTO_TICK_OFFSET` | `true` (default): derive the target-tick offset from measured network speed |
| `QG_AUTO_LEAD_SECONDS` | desired wall-clock lead in seconds when auto is on (default `10`) |
| `QG_TICK_OFFSET` | fixed offset used when auto is off (hard minimum `3`) |
| `QG_MAX_RESENDS` | resends on a missed tick before giving up (default `10`; resending is safe — ticks are final) |
| `QG_REJECT_UNDERFUNDED` | `true` to reject a withdrawal with `422` when the hot wallet's verified balance can't cover it (default `false`; advisory — chain `moneyFlew=false` stays the backstop) |
| `QG_PEER_DNS` | DNS name whose A records bootstrap direct core peers to broadcast to (default `corenet.qubic.li`; `none` disables) |
| `QG_PEER_COUNT` | how many core peers to broadcast to (default `3`; `0` disables the peer path) |
| `QG_PEERS` | explicit core-peer endpoints `host[:port]` (comma-separated); overrides DNS bootstrap |
| `QG_DEPOSIT_MODE` | `subscription` (Bob WebSocket push), `polling`, or `auto` (default) |
| `QG_STATE_FILE` | crash-safe state DB (default `/data/gateway.db` in the image) |
| `QG_LOG_FILE` | also write the audit log to a rolling daily file (console is always on) |
| `QG_SIGNER_URL` / `QG_SIGNER_KEY` | point at a remote signer instead of holding seeds — see [seedless](#seedless-mode). `QG_SIGNER_KEY` is mandatory for the signer (no unauthenticated mode for the seed-holder) |
| `QG_SIGN_MAX_AMOUNT` | optional per-signature amount ceiling the signer enforces (QU); `0`/unset = no ceiling. The signer also hard-restricts deposit-role sweeps to the hot wallet |

See [`.env.example`](.env.example) for the annotated list.

---

## REST API (`/v1/*` require `X-API-Key`)

| Method & path | Purpose |
|---|---|
| `GET /health` | readiness: source agreement + deposit-monitor liveness + (subscription mode) stream discovery; `503` if any is down (open; used by the container healthcheck) |
| `GET /v1/tick` | agreed head + per-source ticks + the current target-tick offset |
| `POST /v1/deposit-addresses` `{userId}` | derive & watch a user's deposit identity → `{identity}` |
| `GET /v1/deposits` | observed deposits and their state |
| `POST /v1/withdrawals` `{idempotencyKey,toIdentity,amount}` | enqueue a withdrawal (202); idempotent on the key |
| `GET /v1/withdrawals/{key}` | withdrawal state (`Pending`→`Confirmed`/`Failed`/`Expired`) |
| `POST /v1/sweeps` `{userId}` | start a tracked sweep of a user's deposit address → hot wallet (202 → `{id}`) |
| `GET /v1/sweeps/{id}` | sweep job state (`Queued`→`Running`→`Completed`/`Failed`/`NothingToSweep`/`BalanceUnavailable`, or `Interrupted` after a restart) |
| `GET /v1/sweeps` | all sweep jobs and their state |
| `GET /v1/balances/{identity}` | multi-source verified balance |

Full integration walk-through (deposit & withdrawal flows, deposit-detection
scaling, seedless): [`docs/INTEGRATION.md`](docs/INTEGRATION.md).

### Webhooks

On `deposit.credited`, `withdrawal.confirmed`, `withdrawal.failed` and
`withdrawal.expired` the gateway POSTs a JSON event to `QG_WEBHOOK_URL`, signed
with **HMAC-SHA256** over the raw body in `X-Qubic-Signature` (`X-Qubic-Event`
carries the type). Delivery is retried with backoff; the receiver should be
idempotent on the tx hash.

### Audit log

Every decision and action is logged as a structured, timestamped event (Serilog
→ console, and → a **rolling daily file** when `QG_LOG_FILE` is set — kept 31
days, rolled at 50 MB, capped at the 100 most recent files): tick-consensus and target-tick choices, per-source
broadcast acceptance, resend decisions (with the reason), deposit seen/credited
(with which sources confirmed), withdrawal accepted / idempotency hits /
resolution, and every webhook attempt.

---

## Why a Qubic integration is non-trivial (what the engine gets right)

1. **Target-tick model** — a transaction executes *at* a chosen tick; if that
   tick passes without inclusion it is dropped (there is no mempool). The gateway
   resends with a fresh tick. Because **ticks are final**, a missed tx can never
   land later, which is what makes resending safe (no double-spend).
2. **No memo / destination tag** — so each user gets a unique deposit identity,
   derived deterministically from one master secret (`DepositAddressManager`).
3. **Finality is tick-based, not confirmation-count** — a deposit is credited
   once its tick is safely in the past and the tx is cross-verified.
4. **Single-RPC trust is unsafe** — every credit/settlement decision requires
   agreement across independent sources (`MultiSourceVerifier`). By default the
   gateway runs **three** sources (`rpc.qubic.org` + the two public Bobs) with a
   **2-of-3** policy, so one lagging/forked node can't cause a false credit *or*
   block a healthy majority.
5. **Transfers have no nonce** — a transfer is `(source, dest, amount, tick)`, so
   two identical transfers in the same tick are byte-identical and the network
   dedups them to one. The gateway de-conflicts the tick per in-flight transfer
   (`TransferDeconflicter`), so two distinct withdrawals of the same amount to the
   same destination never collapse into a single on-chain payment.
6. **Broadcast coverage matters** — a signed tx is pushed over **three** kinds of
   route at once for the widest propagation: the **RPC** endpoint, each **Bob**
   node, and a direct **core-peer** connection over the native Qubic protocol
   (`PeerBroadcaster`, default 3 peers bootstrapped from `corenet.qubic.li`). A tx
   reaches the computors even if every HTTP gateway is unhealthy. If no route acks,
   the same bytes are re-sent a few times (real delay, inside the lead window)
   before the tx is tracked to a verified miss — never marked failed on a timeout.

---

## Authoritative mode

If you run your **own** Bob node on trusted infrastructure, you can make it the
**sole source of truth** instead of adjudicating a quorum of endpoints you don't
control (public RPC/Bobs that get rate-limited or drift apart under load):

```bash
QG_AUTHORITATIVE_URL=https://your-bob.internal   # enables the mode
QG_AUTHORITATIVE_FALLBACK=wait                   # or: quorum
```

While your Bob is healthy it alone decides **every** verification fact — tick
targeting, withdrawal confirm/fail, miss/resend, balance **and deposit credits**.
Public sources drop to **broadcast/redundancy only** and are not cross-checked.
This is a deliberate **single-node trust model**: the multi-source Byzantine
protection is disabled while your node is healthy, so the gateway logs a loud
startup warning. It's the right trade-off only when you operate and trust that
node.

If your Bob goes down or falls out of sync (its tick stops advancing for
`QG_AUTHORITATIVE_MAX_STALENESS_SECONDS`, default 15 s), the fallback decides:

- **`wait`** (default) — pause credit/settlement decisions until it recovers;
  never let public sources decide. Fail-closed.
- **`quorum`** — revert to the normal multi-source quorum over the public sources.

Either way nothing settles on an unverified fact. Deposit **discovery** still
spans every configured Bob (so you never miss an inbound), but **crediting** is
gated by your authoritative node; for full isolation, set `QG_BOB_URL` to your own
Bob alone.

---

## Seedless mode

The gateway can run holding **no secrets**. A separate signer service
(`qubiccore/gateway-signer`) holds the hot seed and deposit master secret and
only signs — it never broadcasts and has no chain logic, so you can run it
isolated / HSM-backed on a private network. The gateway sends it
`(destination, amount, tick)` and broadcasts the returned signed bytes itself.

```bash
# signer holds the seeds (no host port); gateway gets QG_SIGNER_URL, no seeds
docker compose -f docker-compose.seedless.yml up -d
```

Set `QG_HOT_SEED` (+ `QG_MASTER_SECRET`) and `QG_SIGNER_KEY` in `.env`; the
gateway container gets `QG_SIGNER_URL`/`QG_SIGNER_KEY` instead of the seeds.
Validated live on mainnet: remote-signed withdrawal confirmed, broadcast
accepted by both Bobs, RPC correctly refusing the raw tx.

---

## Hardening

Chiseled non-root image (UID 1654, no shell/package manager); `read_only` root
filesystem with state confined to the `/data` volume and `/tmp` on tmpfs; all
Linux capabilities dropped; `no-new-privileges`; self-probe `HEALTHCHECK` (no
curl in the image); patched SQLite native lib; port bound to loopback (front
with a TLS proxy). The hot-wallet signer is pluggable (`ISigner`) — swap the
in-process seed for an HSM/KMS/remote signer so the gateway never holds the seed.

Fail-closed and bounded by design: the API refuses to start without `QG_API_KEY`
(the signer without `QG_SIGNER_KEY`), and refuses to start with a webhook URL but
no/short `QG_WEBHOOK_SECRET` (an empty HMAC key is publicly forgeable). Bearer-key
checks are constant-time. Request bodies, `userId`/idempotency-key lengths and
transfer amounts are bounded (the signer additionally rejects absurd amounts and
only signs a deposit sweep to the hot wallet). Outbound HTTP never auto-follows
redirects, so the signer key / signed webhook body can't be bounced to another
host. A graceful shutdown mid-withdrawal leaves the record **Pending** for
restart reconciliation — never a fabricated `Failed` settlement that an integrator
could act on (which would double-credit).

---

## The web simulator

A Blazor Server dashboard over the same engine — the "extended" demo for
*seeing* exchange operations run (`qubiccore/gateway-websim`, port 8090 in the
compose stack). It shows the live tick for each named source (RPC + both Bobs),
the agreed head and an IN AGREEMENT / DEGRADED badge, lets you create user
deposit addresses (with a copyable full address), fund them (real on-chain) and
submit withdrawals — watching the resend counter and per-source confirmation in
an event log. The headline feature is **fault injection**: take a Bob offline or
lag it and watch the 2-of-3 policy stay healthy (one bad node is outvoted) until
too many drop, at which point it goes DEGRADED and refuses credits/sends.

---

## Build from source

Everything above runs from the published image; you only need the SDK to hack on
it. Requires the .NET 10 SDK.

```bash
dotnet build -c Release          # build the solution
dotnet test                      # 153 tests, no network (see below)
docker compose up -d --build     # build the images locally instead of pulling

# minimal console reference (tick / balance / address / watch / withdraw / status)
cd samples/Qubic.Gateway.Demo
dotnet run -- tick
QG_MASTER_SECRET=... dotnet run -- address alice
QG_HOT_SEED=<seed> dotnet run -- withdraw <toIdentity> <amount>
```

### Repository layout

| Path | What |
|---|---|
| `src/Qubic.Gateway.Core` | the engine: address derivation, multi-source verification, tick targeting, broadcast + auto-resend, deposit monitor, withdrawal service |
| `src/Qubic.Gateway` | the product: REST + webhooks, SQLite, audit log, hardened Docker image |
| `src/Qubic.Gateway.Signer` | the remote signer for seedless mode |
| `samples/Qubic.Gateway.Demo` | minimal console reference over the same Core |
| `samples/Qubic.Gateway.WebSim` | the web simulator |
| `tests/Qubic.Gateway.Tests` | the test suite |

### Tests

`tests/Qubic.Gateway.Tests` (xUnit, 153 tests, no network) covers the money-path
logic with in-memory fakes: multi-source agreement / 2-of-3 quorum /
disagreement, tx verification and the "definitively missed" rule, auto/manual
tick offset and the hard floor of 3, config validation, withdrawal
**idempotency** (no double-pay) and the submitter's **resend /
failed-no-resend / expire** behavior, deposit detect + credit-once + **dedup**,
deterministic address derivation, signer output, and both state stores (JSON +
SQLite, incl. atomic insert-if-not-exists).

It also covers the hardening of the fund-safety paths: **restart reconciliation**
(a resumed withdrawal adopts a prior attempt that already settled and never
re-broadcasts; persists each attempt before broadcasting), **atomic idempotency**
under concurrency (same key broadcasts once; key reuse with a different
amount/destination is rejected), **deposit detail verification** (credits the
quorum-agreed amount, refuses a status-confirmed tx whose details lack a quorum),
**cursor safety on outage** (the scan cursor is pinned at watch time and doesn't
advance when every source fails, so deposits aren't skipped), the
**explicit-absence miss rule** (an ambiguous or couldn't-determine `Pending` never
counts as a miss — a thrown Bob lookup is not evidence of absence), and the
**durable webhook outbox** (settlement events persisted with a stable id in the
*same transaction* as the state change).

A second hardening round adds: **legacy-record reconciliation** (a pending
withdrawal with only the old `FinalHash`/`TargetTick` fields is reconciled, not
re-signed, so an upgrade can't double-pay), **resend-policy on resume** (recovery
honors `AutoResend`/`MaxResends` before signing a replacement), **confirm-delay on
the verified tick** (a deposit waits out the data-availability buffer against the
quorum-agreed inclusion tick, not just the discovery tick), **atomic
settlement+outbox** commits, and **tick de-confliction** (concurrent identical
transfers are signed at distinct ticks so the network can't dedup two withdrawals
into one payment).

A third round closes the remaining fund-safety edges: **index-coverage miss gate**
(an absence vote counts only from a source that has *indexed* — not merely synced —
past the target tick, via RPC `GetLastProcessedTick` / Bob `CurrentIndexingTick`),
**broadcast-timeout safety** (a broadcast that throws on every route is never a
terminal `Failed` — the persisted tx is tracked to chain truth, and the same bytes
are re-sent a few times with a real delay to ride out a blip in the original tick),
**legacy no-evidence hold** (a pre-upgrade pending record with no attempt evidence
is held for manual reconciliation, never auto-resent), **per-node subscription
checkpoints** (each Bob node's LogId cursor is independent, so a fast stream can't
skip a slow one), **polling start pinned before the lookup**, and **reservation
restore on restart** (in-flight attempts' ticks are re-reserved before new
withdrawals are accepted).

A fourth round closes three more edges and adds the peer path: **miss-gate read
ordering** (index coverage is read *before* the status on each source, so a source
that was behind when it answered `NotFound` can't have its absence counted once its
index catches up), **subscription-cursor upgrade backfill** (an upgraded SQLite DB
resumes each node from the legacy shared `deposit_logid` instead of a null start
that would skip the downtime gap), **legacy resend-budget carry-forward** (a
pre-upgrade record's persisted `Resends` count is honored so it can't be handed a
fresh budget), and **direct core-peer broadcast** (a signed tx is pushed to RPC +
Bob + direct peers at once, bootstrapped from `corenet.qubic.li`).

A fifth round tightens recovery and broadcast timing: **miss-gate read order**
(each source's index coverage is read *before* its status, so a catch-up between
the two reads can't fake a miss), **reconcile-all-before-resend** (every prior
attempt is driven to a definitive outcome — and any confirmed one adopted — before
a replacement is signed, so an unresolved older attempt can't be paid twice),
**monotonic resend count** (recovery never lowers a carried-forward `Resends`, so a
second crash can't hand a legacy record a fresh budget), **subscription startup
catch-up** (a tick-range backfill scan recovers deposits missed during downtime,
independent of the Bob LogId cursor), and **bounded per-route broadcast timeout**
(a hung RPC/Bob/peer route is abandoned so it can't consume the tick-lead while the
others have acked).

A sixth round hardens the deposit backfill and resend accounting: the startup
catch-up is a **retrying background loop** (it keeps backfilling until one full
index-covered scan of every watched address succeeds, instead of a one-shot scan
that silently does nothing when quorum or a history query is briefly unavailable);
the scan and its cursor are **bounded by each source's verified index coverage**
(never the network head, so a lagging source can't advance the cursor past
transfers it hasn't indexed yet); and the **attempt number is persisted before
broadcast** (so a crash after broadcast but before the first progress write can't
undercount a legacy record's resend budget).

A seventh round finishes the subscription-mode backfill: the catch-up now tracks a
**fixed target tick** (the head at startup) and retries until every address's cursor
has reached it — a lagging source covering only part of the gap no longer looks
"complete" — and the `Seen→Credited` transition is **conditional in storage**, so
the catch-up scan and the live promote loop racing the same deposit credit it (and
fire the in-process `OnDepositCredited` callback) **exactly once**.

An eighth round closes two remaining subscription-mode races. The promote loop's
"verified at a later tick, wait" branch **no longer writes the deposit back** — an
unconditional write of that still-`Seen` snapshot could clobber a concurrent
`Seen→Credited` commit and cause a second credit; the corrected amount/tick are
recomputed each pass and written atomically only at credit time. And the catch-up
scanner now **picks the source with the greatest verified index coverage** instead
of the first with any: a peer indexed only a confirmation buffer past the cursor
can "succeed" without advancing it, so stopping there left a fully-indexed peer
unconsulted and repeated the same range forever.

A ninth round hardens the JSON file store (the backend the demo and web simulator
run on) to match SQLite's **detached-record** semantics: deposits and withdrawals
are now cloned on both read and write, so the store is the sole writer of its own
state. Previously it handed back the live dictionary objects; because the promote
loop mutates a deposit's verified amount/tick before its conditional commit, those
edits could leak into durable state on the next unrelated persist — even when the
pass deferred or lost the commit. A regression test exercises the race directly
against `JsonFileStateStore`. The same detachment now also covers **outbox events**
(cloned on enqueue, commit and read), so a caller can't flip `Delivered` or rewrite
an already-signed `PayloadJson` on a returned event and have a later unrelated save
persist it — which would silently drop a webhook or alter a signed body.

A tenth round came out of an end-to-end review and fixes several production risks
across durability, correctness and ops:

- **Attempt durability.** The SQLite store now runs `synchronous=FULL` (was `NORMAL`).
  Under WAL, `NORMAL` can roll back the last commits on a power loss while the network
  already has the transaction — on restart the gateway would see no attempt record and
  could sign a second payment. This file records attempts *before* broadcast, so it must
  fsync each commit.
- **RPC deposit pagination.** The archive paginates identity history; the adapter read
  only the first page and advanced the cursor, permanently missing transfers beyond it.
  It now reads **every page** of a tick range (driven by the result's total hit count)
  before returning.
- **Webhook timeout recovery.** An HTTP request timeout surfaces as a cancellation not
  tied to the worker token; it used to escape the dispatcher, and the pump treated the
  escaping cancellation as shutdown — stopping *all* delivery until restart. Timeouts are
  now a retryable failure, and the pump exits only when its own token is cancelled.
- **Subscription-loop race.** A watch registration disposes the resubscribe token source;
  the Bob subscribe loop read `.Token` on it after releasing the lock, so a concurrent
  registration could throw `ObjectDisposedException` *before* the reconnect handler and
  kill the loop for good. The linked token is now built under the same lock.
- **Quorum de-duplication.** Repeating a Bob endpoint used to cast two correlated
  "independent" votes; duplicate verification endpoints are now normalized and collapsed
  to one source before the quorum is computed.
- **Health staleness.** `/health` now rejects a cached consensus older than 30s and does a
  bounded live read instead, so a stalled monitor can't leave the gateway reporting
  healthy indefinitely.
- **Signing exposure.** The gateway refuses to start with a live hot wallet and no
  `QG_API_KEY` (opt out with `QG_ALLOW_NO_AUTH=true`). The web simulator is now opt-in
  (`--profile sim`) and takes separate `QG_SIM_*` credentials instead of the live seed.
- **Sweep tracking.** `POST /v1/sweeps` was fire-and-forget and untracked. It now
  persists a durable `SweepRecord` and returns a job id; `GET /v1/sweeps/{id}` reports
  `Queued`→`Running`→`Completed`/`Failed`/`NothingToSweep`, and a restart marks an
  in-flight job `Interrupted` (re-requesting a sweep is safe — it is idempotent against
  the address balance). Records are detached on the store boundary like the others.

An eleventh round came out of a follow-up review and closes the remaining gaps in the
tenth round's fixes:

- **Archive pagination limits.** The adapter requested 1024 rows (the archive maxes at
  1000) and paged by the reported total — which the archive **caps at 10000**, so a busy
  catch-up range could look complete while older transfers stayed unread. It now clamps
  the page size to 1000, and when a range's total reaches the cap it **bisects the tick
  range** and reads each half (the only way to reach rows past offset 10000). An empty
  page arriving before an exact, sub-cap total is now treated as a truncated response and
  **fails the scan** (the cursor stays put) instead of being banked as complete.
- **Signer authentication.** The seedless **signer** — which holds the hot seed and every
  deposit seed — accepted unauthenticated signing requests when `QG_SIGNER_KEY` was unset,
  relying on network isolation alone. It now refuses to start without a key (same
  `QG_ALLOW_NO_AUTH=true` opt-out as the gateway), and `docker-compose.seedless.yml`
  requires `QG_SIGNER_KEY` and `QG_API_KEY`.
- **Sweep reconciliation handle.** A sweep saved its tx hash/tick only *after* tracking
  finished, so a restart after broadcast could leave an `Interrupted` job with no hash to
  reconcile. The hash+tick are now persisted **before broadcast** (as withdrawals already
  do). A balance that can't be quorum-verified is now a distinct `BalanceUnavailable`
  status (retryable) rather than being conflated with a verified-zero `NothingToSweep`.
- **Monitor liveness in `/health`.** A successful tick read could report `healthy` even
  after the deposit monitor loop had stopped. The monitor now keeps a **heartbeat** (the
  time of its last completed loop iteration), and `/health` degrades — with a `monitor`
  readiness block — if no iteration has completed within several poll intervals.

A twelfth round closes the two remaining gaps the eleventh round's fixes left:

- **Narrow-range archive query.** The archive's identity-history range query rejects a
  range "of size 0 or 1", but the cap-driven range splitter (and an ordinary scan whose
  coverage advanced only a tick or two) could emit a 1–2 tick range — stalling an RPC-only
  catch-up. Such a narrow window is now read **tick-by-tick** via the transactions-for-tick
  endpoint (a tick's transaction set is protocol-bounded and returned in one call, so it is
  always complete and never meets the cap), filtered to the identity locally. Bisection
  only ever produces halves that are either valid range queries (span ≥ 2) or narrow
  windows routed to the per-tick path, so a split never emits a rejected range.
- **Subscription-mode readiness.** The deposit monitor's heartbeat is refreshed by the
  promote loop, which ticks on its own timer independently of the Bob streams — so in
  subscription mode `/health` could stay green while every stream was disconnected and no
  new deposits were being discovered. The monitor now tracks **per-stream subscription
  availability** separately, and `/health` requires at least one connected stream (a
  `monitor.discoveryHealthy` flag) in subscription mode; polling mode is unaffected (its
  scan loop *is* discovery, covered by the heartbeat).

A thirteenth round closes two readiness edge cases the twelfth round left:

- **Subscription with no Bob nodes.** Requesting subscription mode explicitly while no Bob
  nodes are configured ran subscription with zero streams — no live discovery path once the
  one-shot startup catch-up ended — yet readiness treated it as polling and reported healthy.
  The monitor now **coerces that configuration to polling** (with a startup warning), so the
  run path and readiness agree; `EffectiveMode` exposes the strategy actually run.
- **Stale stream-connected flag.** The per-stream connected flag was set on subscribe but
  survived a normal stream completion and a watch-triggered resubscribe, so a stalled
  reconnect could keep readiness green with no active stream. The flag is now **cleared at
  the top of every subscribe-loop iteration** and re-affirmed only after a fresh
  subscription succeeds, so any stream end (completion, resubscribe, or error) leaves the
  node unhealthy until a new stream is actually established.

### Packages

Public, pinned: `Qubic.Core`, `Qubic.Crypto`, `Qubic.Rpc`, `Qubic.Bob`,
`Qubic.Network`. (`Qubic.Services` is intentionally **not** used — its
orchestration is wallet-app-oriented; the engine stays on the low-level clients
so the deposit/withdraw/tick/resend logic is explicit and legible.)
