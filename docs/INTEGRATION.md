# Integrating an exchange with Qubic.Gateway

This is the end-to-end guide for connecting an exchange (or custodian / PSP) to
Qubic through the gateway. You run one container, call a small REST API, and
receive signed webhooks. You write **no on-chain code**.

## The division of responsibility

| | Gateway (chain adapter) | Your exchange (ledger of record) |
|---|---|---|
| Deposit addresses | derives them deterministically | maps them to your users |
| On-chain state | authoritative (multi-source verified) | — |
| Tx execution + resend | owns it | — |
| **User balances** | **never** | **authoritative** |
| Policy / limits / AML / 2FA | — | owns it |
| Idempotency keys | honours them | generates them |

The gateway holds the hot-wallet seed and the deposit-address master secret; it
does **not** hold a ledger of who owns what. You keep that and reconcile against
the gateway's events.

## 1. Deploy

```bash
cp .env.example .env     # set the values below
docker compose up -d
```

Minimum configuration:

| Env | Purpose |
|---|---|
| `QG_HOT_SEED` | hot-wallet seed (or wire an external/HSM signer — see Security) |
| `QG_MASTER_SECRET` | derives every user's deposit address; **back this up** |
| `QG_API_KEY` | required on `X-API-Key` for all `/v1/*` calls |
| `QG_WEBHOOK_URL` / `QG_WEBHOOK_SECRET` | where credited-deposit / settled-withdrawal events are POSTed, and the HMAC key (the secret is required, ≥16 bytes, whenever a URL is set — the gateway refuses to start otherwise) |
| `QG_RPC_URL` / `QG_BOB_URL` | verification sources (defaults: RPC + the two public Bobs, 2-of-3) |

The gateway's entire durable state is a small SQLite file on the `/data` volume
(idempotency + in-flight work + deposit cursors). It is **not** a ledger.

## 2. Deposits (money in)

```
┌─ user asks for a deposit address
│   POST /v1/deposit-addresses {"userId":"<your-user-id>"}
│   → {"identity":"QUBIC...60 chars"}        (deterministic; same user ⇒ same address)
│   show that identity to your user
│
├─ user sends QU to it from any wallet
│
├─ gateway detects it, waits for tick finality, cross-verifies across sources
│
└─ webhook POST → QG_WEBHOOK_URL
     X-Qubic-Event: deposit.credited
     X-Qubic-Signature: <hmac-sha256 of the raw body>
     { "type":"deposit.credited",
       "data":{ "userId":"...", "identity":"...", "amount":123, "txHash":"...", "tick": ... } }
```

On the webhook you: **verify the HMAC**, **dedupe by `(txHash, identity)`** (idempotent — one
transaction can pay several of your deposit addresses, so each recipient is a separate credit
event with the same `txHash` but a different `identity`), then
**credit the user** in your ledger. Never credit before the webhook — it only
fires once the deposit is final and agreed by ≥ your policy's number of sources.

You can also poll `GET /v1/deposits` instead of (or in addition to) webhooks.

**How detection scales.** By default the gateway discovers deposits via **Bob
WebSocket transfer subscriptions** (`QG_DEPOSIT_MODE=auto|subscription`): one
subscription per Bob node, filtered server-side by your watched identities, with
`LogId`-based gap-free resume across reconnects/restarts. Multiple Bobs give
redundancy — the same transfer from several Bobs is **deduped by (tx hash, recipient)**, and
a single promote loop credits it once. This scales to very large address sets
(push, not per-address polling). `QG_DEPOSIT_MODE=polling` falls back to
per-address scanning for tiny deployments. Crediting always passes the finality
+ multi-source verification gate regardless of mode.

## 3. Consolidate deposits to the hot wallet (sweep)

Deposited funds sit on the per-user address until swept. Either:
- enable auto-sweep (credited deposits move to the hot wallet automatically), or
- `POST /v1/sweeps {"userId":"..."}` yourself on your own schedule.

A sweep is **tracked**: the call returns `202` with a durable job id, and runs in
the background (signed with the user's derived deposit seed, confirmed like any
other transfer).

```
POST /v1/sweeps {"userId":"..."}
  → 202, { "id":"<jobId>", "from":"QUBIC...", "to":"<hot wallet>", "status":"queued" }

GET /v1/sweeps/{id}      → the job: { "id", "state", "amount", "finalHash", "finalTargetTick", "resends", "error", ... }
GET /v1/sweeps           → all sweep jobs
```

Poll `GET /v1/sweeps/{id}` for the outcome. `state` is one of:
`Queued` → `Running` → `Completed` (swept; `finalHash` is the proof) /
`Failed` / `NothingToSweep` (verified-zero balance — nothing to move) /
`BalanceUnavailable` (sources were down or disagreed — **safe to retry**) /
`Interrupted` (the gateway restarted mid-sweep; re-request — it is idempotent
against the address balance). Re-requesting a sweep is always safe.

## 4. Withdrawals (money out)

Do your own checks first (balance, limits, AML, 2FA), **debit your ledger**,
then hand the gateway a stable idempotency key:

```
POST /v1/withdrawals
  { "idempotencyKey":"<stable-unique-id>", "toIdentity":"QUBIC...", "amount":123 }
  → 202, record with state "Pending"
```

- **Idempotent:** retrying the same key never double-pays — it returns the
  existing record. Use your internal withdrawal id as the key.
- The gateway chooses the target tick, broadcasts across sources, and
  **auto-resends with a fresh tick** if it misses. Ticks are final, so at most
  one attempt ever lands — you never juggle multiple tx hashes.
- **Underfunded:** by default a withdrawal larger than the hot-wallet balance is
  accepted and the chain settles it as `failed` (included, `moneyFlew=false`) — it
  is **not** retried (a `failed`/included tx is terminal; only a *miss* resends).
  Set `QG_REJECT_UNDERFUNDED=true` to instead reject it up front with **`422`** when
  the balance is quorum-verified short (advisory — an unverifiable balance still
  passes through to the chain).

Settlement arrives as a webhook (or poll `GET /v1/withdrawals/{key}`):

```
X-Qubic-Event: withdrawal.confirmed   (or withdrawal.failed / withdrawal.expired)
{ "data":{ "idempotencyKey":"...", "txHash":"<the one real hash>", "state":"Confirmed", "resends":N } }
```

- `confirmed` → mark settled; store the single `txHash` as proof.
- `failed` (included but no money moved) / `expired` (never landed after max
  resends) → **credit the user back** and flag for review.

## 5. Reconciliation

The gateway is authoritative on chain state, you on balances. Periodically:
- sum your ledger's user balances and compare to on-chain truth via
  `GET /v1/balances/{identity}` (hot wallet + any unswept deposit addresses);
- every `deposit.credited` and `withdrawal.confirmed` maps 1:1 to one on-chain
  `txHash`, so your ledger movements and chain movements line up by hash.

`GET /health` is your readiness probe — wire it into your monitoring. It returns
`200` only when all three hold, and `503` (with the offending dimension) otherwise:
- **source agreement** — the verification sources are in quorum (credits/sends are
  refused while they are not);
- **monitor liveness** — the deposit monitor loop is still running (`monitor.progressing`);
- **discovery** — in subscription mode, at least one Bob stream is connected
  (`monitor.discoveryHealthy`), so new deposits are actually being observed.

## 6. Verifying a webhook (example)

```python
import hmac, hashlib
def valid(raw_body: bytes, signature_header: str, secret: str) -> bool:
    expected = hmac.new(secret.encode(), raw_body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected, signature_header)
```

Always verify against the **raw** request body, before JSON parsing.

## 7. Security checklist

- **Hot key — seedless mode:** run the gateway with **no** `QG_HOT_SEED` /
  `QG_MASTER_SECRET` and set `QG_SIGNER_URL` to a separate **signer service**
  (`src/Qubic.Gateway.Signer`) that holds the seeds (ideally HSM-backed). The
  gateway orchestrates and broadcasts but never sees a seed. The signer's
  authority is bounded in depth:
  - It **requires `QG_SIGNER_KEY`** and refuses to start without it — there is **no**
    unauthenticated mode for the seed-holder (network isolation is never the only barrier).
  - It runs on an **`internal: true`** network (no host port is *not* isolation — any
    container sharing a normal network reaches it); the gateway is dual-homed.
  - **Deposit-role sweeps may only target the hot wallet** — a leaked key cannot redirect a
    user's deposit elsewhere.
  - Optional **`QG_SIGN_MAX_AMOUNT`** caps the amount any single signature may move.

  `docker-compose.seedless.yml` makes `QG_SIGNER_KEY` and `QG_API_KEY` mandatory. Note:
  remote-signed transactions broadcast via the Bob sources (keep at least one `QG_BOB_URL`),
  since the RPC client cannot relay pre-signed raw bytes.
- **Minimise the hot float:** a hot signer is intrinsically "key-holder can sign" — the
  controls above shrink the blast radius but do not remove it. Keep the hot-wallet balance
  low, monitor its outflows out-of-band, and use an HSM/threshold scheme for larger
  operations.
- **Master secret:** keep in a vault; it can regenerate every deposit address.
- **Network:** the API binds to loopback by default — front it with a TLS proxy
  and keep it on a private network. Whenever a hot wallet is live the gateway
  **refuses to start without `QG_API_KEY`** (opt out only on a trusted network
  with `QG_ALLOW_NO_AUTH=true`).
- **Webhooks:** verify the HMAC and dedupe by id / (tx hash, recipient); make handlers
  idempotent (a webhook may be retried).
- **Finality policy:** keep ≥ 2 sources (`QG_MIN_SOURCES`) so a single lagging
  or forked endpoint can never cause a false credit. If you run your **own** Bob
  node you can instead set `QG_AUTHORITATIVE_URL` to make it the sole source of
  truth (public sources become broadcast-only) — a single-node trust model with a
  `wait`/`quorum` fallback; see the README's *Authoritative mode*.

## API quick reference

| Method | Path | Purpose |
|---|---|---|
| GET | `/health` | readiness: source agreement + monitor liveness + discovery |
| GET | `/v1/tick` | agreed head, effective target offset |
| POST | `/v1/deposit-addresses` | derive + watch a user's deposit address |
| GET | `/v1/deposits` | observed deposits |
| POST | `/v1/sweeps` | start a tracked sweep → `202` + job id |
| GET | `/v1/sweeps` | all sweep jobs |
| GET | `/v1/sweeps/{id}` | one sweep job's state |
| POST | `/v1/withdrawals` | enqueue a withdrawal (idempotent) |
| GET | `/v1/withdrawals/{key}` | withdrawal state |
| GET | `/v1/balances/{identity}` | multi-source verified balance |

Events: `deposit.credited`, `withdrawal.confirmed`, `withdrawal.failed`,
`withdrawal.expired`.
