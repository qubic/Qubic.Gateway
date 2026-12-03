<!--
  Docker Hub listing copy for qubiccore/gateway.
  - "Short description" field (≤100 chars): use the line under SHORT DESCRIPTION.
  - "Overview" field (Markdown): paste everything under FULL OVERVIEW.
-->

## SHORT DESCRIPTION  (≤100 chars)

Deposits & withdrawals for Qubic — a hardened, self-hostable gateway. No on-chain code to write.

<!-- alternates:
Self-hostable Qubic deposit/withdrawal gateway: multi-source verified, auto-resend, seedless-ready.
Run Qubic deposits & withdrawals in one container — tick targeting and verification handled for you.
-->

---

## FULL OVERVIEW  (Markdown)

# Qubic.Gateway

**Programmatic deposits & withdrawals for [Qubic](https://qubic.org), in one container.**

`qubiccore/gateway` is a self-hostable hot-wallet service that handles the
chain-specific hard parts of a Qubic integration — tick targeting, auto-resend,
and multi-source verification — so you write **no on-chain code**. Exchanges,
custodians, PSPs and payout systems talk to it over a small REST + webhook API.

It is built entirely on the public Qubic NuGet packages, and ships as a
hardened, non-root, read-only container.

> **Not a ledger.** The gateway is a *chain adapter*: authoritative over on-chain
> state, transaction execution and idempotency — never over user balances. You
> keep your own ledger of record and reconcile against the gateway's events.

## Run it

You run the gateway with **Docker Compose**. Grab `docker-compose.yml` and
`.env.example` from the repo, then:

```bash
cp .env.example .env            # fill in QG_API_KEY, QG_HOT_SEED, QG_MASTER_SECRET
docker compose pull             # pull qubiccore/gateway + qubiccore/gateway-websim
docker compose up -d

curl -s localhost:8085/health | jq     # tick consensus across RPC + 2 Bobs
```

`.env` is the only file you edit. With nothing set beyond the secrets it runs
against mainnet `rpc.qubic.org` **plus** the two public Bob nodes
(`bobnet.qubic.li`, `bob.qubic.global`) — three sources, **2-of-3** agreement —
out of the box. The compose stack also brings up the web simulator; a seedless
variant (gateway holds no secrets, a separate signer does) ships as
`docker-compose.seedless.yml`.

## Why it exists — what it gets right

- **Target-tick model, not a mempool.** A Qubic tx executes *at* a chosen tick or
  is dropped. The gateway resends with a fresh tick; because ticks are **final**,
  a missed tx can never land later, so resending can't double-spend.
- **No memo field.** Each user gets a unique deposit identity, derived
  deterministically from one master secret.
- **No single-RPC trust.** Every credit/settlement is cross-verified across
  independent sources (RPC + Bob nodes); one lagging or forked node can't cause a
  false credit or block a healthy majority.
- **Idempotent withdrawals, HMAC-signed webhooks, full structured audit log**
  (console + optional rolling file) of every decision and action.
- **Seedless option.** Run the gateway holding no secrets, with a separate
  (HSM-backable) signer service that only signs.
- **Independently audited** (**QG-SEC-2026-001**): shutdown-safe withdrawals (no
  double-credit on restart), tick-progression-gated tracking (waits out epoch
  halts), constant-time secret comparison, and a mandatory webhook secret.

## Image tags

| Tag | What |
|---|---|
| `qubiccore/gateway:latest` | latest release |
| `qubiccore/gateway:<x.y.z>` | a specific pinned release |
| `qubiccore/gateway-websim` | web simulator (demo dashboard) |
| `qubiccore/gateway-signer` | remote signer for seedless mode |

Each release is published as both `:<x.y.z>` and `:latest`. Pin the version tag
(not `:latest`) in production for reproducible deploys. See the
[GitHub releases](https://github.com/qubic/Qubic.Gateway/releases) for versions.

## Key configuration

| Var | Meaning |
|---|---|
| `QG_RPC_URL` | RPC endpoint (default `https://rpc.qubic.org`) |
| `QG_BOB_URL` | Bob endpoints, comma-separated (empty → the two public Bobs; `none` → RPC-only) |
| `QG_HOT_SEED` | hot-wallet seed; required for withdrawals (omit for deposit-only) |
| `QG_MASTER_SECRET` | secret for deriving per-user deposit addresses |
| `QG_API_KEY` | key clients send as `X-API-Key` on `/v1/*`; required when a hot wallet is configured (opt out with `QG_ALLOW_NO_AUTH=true`) |
| `QG_WEBHOOK_URL` / `QG_WEBHOOK_SECRET` | event delivery + HMAC key |
| `QG_SIGNER_URL` / `QG_SIGNER_KEY` | run seedless against a remote signer; `QG_SIGNER_KEY` is required (the signer refuses to start without it) |
| `QG_LOG_FILE` | also write the audit log to a rolling daily file |

Hardened by default: chiseled non-root image (UID 1654, no shell), read-only root
filesystem with state on the `/data` volume, all Linux capabilities dropped,
`no-new-privileges`, built-in healthcheck. Bind it to loopback and front it with
a TLS proxy.

**Source, full docs & integration guide:** https://github.com/qubic/Qubic.Gateway