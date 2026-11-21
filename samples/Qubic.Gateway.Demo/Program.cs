using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Qubic.Gateway.Demo;

// ----------------------------------------------------------------------------
// Qubic.Gateway demo — a minimal, readable walk-through of the deposit and
// withdrawal flow an exchange needs, built on the Core engine. Everything is
// configured through environment variables so it mirrors the hosted gateway.
// ----------------------------------------------------------------------------

string Env(string k, string? d = null) => Environment.GetEnvironmentVariable(k) ?? d ?? "";

var rpcUrl = Env("QG_RPC_URL", "https://rpc.qubic.org");
var bobEnv = Env("QG_BOB_URL");                 // comma-separated; empty => the two public Bobs; "none" => RPC only
var hotSeed = Env("QG_HOT_SEED");               // optional (needed for withdraw/sweep)
var masterSecret = Env("QG_MASTER_SECRET");     // optional (needed for deposit addresses)
var stateFile = Env("QG_STATE_FILE", "./gateway-state.json");

IReadOnlyList<string> bobUrls =
    string.IsNullOrWhiteSpace(bobEnv) ? GatewayConfig.DefaultBobUrls
    : bobEnv.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? Array.Empty<string>()
    : bobEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var sourceCount = 1 + bobUrls.Count;

var config = new GatewayConfig
{
    RpcUrl = rpcUrl,
    BobUrls = bobUrls,
    MasterDepositSecret = string.IsNullOrWhiteSpace(masterSecret) ? null : masterSecret,
    MinAgreeingSources = int.TryParse(Env("QG_MIN_SOURCES"), out var ms) ? ms : Math.Min(2, sourceCount),
};

var store = new JsonFileStateStore(stateFile);
ISigner signer = string.IsNullOrWhiteSpace(hotSeed) ? new NullSigner() : new SeedSigner(hotSeed);
await using var engine = new GatewayEngine(config, signer, store);

var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    switch (cmd)
    {
        case "whoami": await WhoAmI(); break;
        case "tick": await ShowTick(); break;
        case "balance": await ShowBalance(Arg(1, "identity")); break;
        case "address": await ShowAddress(Arg(1, "userId")); break;
        case "watch": await Watch(); break;
        case "withdraw": await Withdraw(Arg(1, "toIdentity"), long.Parse(Arg(2, "amount"))); break;
        case "status": await ShowStatus(); break;
        default: Help(); break;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

string Arg(int i, string name) => i < args.Length ? args[i] : throw new ArgumentException($"missing argument <{name}>");

void Banner()
{
    var bobs = bobUrls.Count == 0 ? "(none)" : string.Join(",", bobUrls.Select(u => new Uri(u).Host));
    Console.WriteLine($"Qubic.Gateway demo  |  RPC={rpcUrl}  Bob={bobs}  policy={config.MinAgreeingSources}-of-{engine.Sources.Count}");
}

async Task WhoAmI()
{
    Banner();
    if (signer is NullSigner) throw new InvalidOperationException("set QG_HOT_SEED");
    var id = signer.SourceIdentity;
    Console.WriteLine($"  hot wallet identity: {id.Identity}");
    var v = await engine.Verifier.VerifyBalanceAsync(id, cts.Token);
    foreach (var r in v.Readings)
        Console.WriteLine($"    {r.Source,-4} {(r.Live ? $"{r.Amount} QU (in {r.IncomingCount} / out {r.OutgoingCount})" : $"DOWN ({r.Error})")}");
    Console.WriteLine($"  => {(v.Accepted ? $"VERIFIED {v.Amount} QU" : "NOT verified")}");
}

async Task ShowTick()
{
    Banner();
    var c = await engine.Tick.GetConsensusAsync(cts.Token);
    foreach (var r in c.Readings)
        Console.WriteLine($"  {r.Name,-22} {(r.Live ? $"tick {r.Tick}  epoch {r.Epoch}" : $"DOWN ({r.Error})")}");
    Console.WriteLine($"  => agreed head {c.AgreedTick}  (live {c.LiveSources}/{engine.Sources.Count}, {(c.InAgreement ? "IN AGREEMENT" : "NOT in agreement")})");
}

async Task ShowBalance(string id)
{
    Banner();
    if (!QubicIdentity.TryParse(id, out var identity)) throw new ArgumentException("invalid identity");
    var v = await engine.Verifier.VerifyBalanceAsync(identity, cts.Token);
    foreach (var r in v.Readings)
        Console.WriteLine($"  {r.Name,-22} {(r.Live ? $"{r.Amount} QU  (in {r.IncomingCount} / out {r.OutgoingCount})" : $"DOWN ({r.Error})")}");
    Console.WriteLine($"  => {(v.Accepted ? $"VERIFIED balance {v.Amount} QU ({v.Agreeing}/{v.LiveSources} agree)" : "NOT verified (sources disagree / insufficient sources)")}");
}

async Task ShowAddress(string userId)
{
    Banner();
    if (engine.Addresses is null) throw new InvalidOperationException("set QG_MASTER_SECRET to derive deposit addresses");
    var a = await engine.Addresses.DeriveAsync(userId, cts.Token);
    await engine.Deposits.WatchAsync(a, cts.Token);
    Console.WriteLine($"  user     {a.UserId}");
    Console.WriteLine($"  identity {a.Identity.Identity}");
    Console.WriteLine($"  (registered for deposit watching){(args.Contains("--show-seed") ? $"\n  seed     {a.Seed}" : "  — pass --show-seed to reveal the controlling seed")}");
}

async Task Watch()
{
    Banner();
    Console.WriteLine("watching for deposits (Ctrl+C to stop)…");
    engine.Deposits.OnDepositSeen += d =>
        Console.WriteLine($"  [seen]     {d.Amount} QU -> {d.UserId}  tick {d.Tick}  tx {Short(d.TxHash)} (awaiting finality)");
    engine.Deposits.OnDepositCredited += d =>
        Console.WriteLine($"  [CREDITED] {d.Amount} QU -> {d.UserId}  tx {Short(d.TxHash)}  (webhook would fire now)");
    await engine.StartAsync(cts.Token);
    try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
}

async Task Withdraw(string to, long amount)
{
    Banner();
    if (signer is NullSigner) throw new InvalidOperationException("set QG_HOT_SEED to sign withdrawals");
    Console.WriteLine($"  hot wallet {signer.SourceIdentity.Identity}");
    Console.WriteLine($"  sending    {amount} QU -> {to}");

    var key = args.FirstOrDefault(a => a.StartsWith("--key="))?["--key=".Length..] ?? Guid.NewGuid().ToString("N");
    Console.WriteLine($"  idem key   {key}\n");

    var done = new TaskCompletionSource();
    engine.Submitter.OnProgress += p =>
        Console.WriteLine($"  [{p.Phase,-9}] attempt {p.Attempt}  target tick {p.TargetTick}  {p.Detail}  tx {Short(p.Hash)}");
    engine.Withdrawals.OnStatusChanged += r =>
    {
        if (r.IdempotencyKey == key && r.ResolvedUtc is not null) done.TrySetResult();
    };

    var rec = await engine.Withdrawals.WithdrawAsync(key, to, amount, cts.Token);
    await Task.WhenAny(done.Task, Task.Delay(Timeout.Infinite, cts.Token));

    rec = await store.GetWithdrawalAsync(key, cts.Token) ?? rec;
    Console.WriteLine($"\n  => {rec.State}  final tx {Short(rec.FinalHash)}  resends {rec.Resends}{(rec.Error is null ? "" : $"  ({rec.Error})")}");
}

async Task ShowStatus()
{
    Banner();
    var deposits = await store.GetDepositsAsync(cts.Token);
    Console.WriteLine($"Deposits ({deposits.Count}):");
    foreach (var d in deposits.OrderBy(d => d.Tick))
        Console.WriteLine($"  {d.State,-8} {d.Amount,12} QU  user {d.UserId,-12} tick {d.Tick}  tx {Short(d.TxHash)}");
    var ws = await store.GetWithdrawalsAsync(cts.Token);
    Console.WriteLine($"Withdrawals ({ws.Count}):");
    foreach (var w in ws.OrderBy(w => w.CreatedUtc))
        Console.WriteLine($"  {w.State,-9} {w.Amount,12} QU  -> {Short(w.ToIdentity)}  resends {w.Resends}  key {w.IdempotencyKey[..Math.Min(8, w.IdempotencyKey.Length)]}");
}

static string Short(string? h) => string.IsNullOrEmpty(h) ? "(none)" : h.Length <= 14 ? h : $"{h[..8]}…{h[^4..]}";

void Help()
{
    Console.WriteLine("""
    Qubic.Gateway demo — deposit & withdrawal reference on the Core engine.

      tick                         show per-source tick + agreed head
      balance <identity>           multi-source verified balance
      address <userId>             derive & register a user's deposit identity
      watch                        run the deposit monitor (credits on finality)
      withdraw <toIdentity> <amt>  sign, broadcast, auto-resend, confirm
      status                       list known deposits & withdrawals

    Environment:
      QG_RPC_URL        RPC endpoint (default https://rpc.qubic.org)
      QG_BOB_URL        Bob node endpoint (second verification source)
      QG_HOT_SEED       hot-wallet seed (55 letters) — required for withdraw
      QG_MASTER_SECRET  secret for deriving per-user deposit seeds
      QG_MIN_SOURCES    sources that must agree before a credit (default 2 if Bob set)
      QG_STATE_FILE     state file path (default ./gateway-state.json)
    """);
}
