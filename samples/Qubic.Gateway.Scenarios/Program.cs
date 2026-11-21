using Microsoft.Extensions.Logging;
using Qubic.Core;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Qubic.Gateway.Scenarios;

// Console logger with UTC timestamps so Core's decision logs are fully stamped.
using var loggerFactory = LoggerFactory.Create(b => b
    .SetMinimumLevel(LogLevel.Information)
    .AddSimpleConsole(o => { o.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff' '"; o.UseUtcTimestamp = true; o.SingleLine = true; }));

var rpcUrl = Environment.GetEnvironmentVariable("QG_RPC_URL") ?? "https://rpc.qubic.org";
var which = args.Length > 0 ? args[0] : "all";

if (which is "agree" or "all") await Agreement();
if (which is "disagree" or "all") await Disagreement();
if (which is "resend" or "all") await Resend(loggerFactory);

// ---------------------------------------------------------------------------
// 1 & 2: multi-source agreement / disagreement, using the REAL RPC + a second
// source we control. Shows the safety property: when sources disagree, the
// gateway refuses to target a tick or verify a balance.
// ---------------------------------------------------------------------------
async Task Agreement()
{
    Console.WriteLine("\n=== Scenario 1: sources AGREE (real RPC + synced second source) ===");
    var rpc = new RpcChainSource(rpcUrl);
    var fake = new FakeChainSource(SourceKind.Bob);
    var cfg = new GatewayConfig { RpcUrl = rpcUrl, BobUrls = Array.Empty<string>(), MinAgreeingSources = 2, TickAgreementTolerance = 3 };
    var verifier = new MultiSourceVerifier(new IChainSource[] { rpc, fake }, cfg);

    var real = await rpc.GetTickAsync(default);
    fake.Tick = real.Tick;                  // second source in sync
    fake.Balance = 250_000_000;

    var c = await verifier.GetTickAsync(default);
    Print(c);
    var tp = new TickProvider(verifier, cfg);
    Console.WriteLine($"  target tick resolves to {await tp.NextTargetTickAsync(default)}  (withdrawals CAN proceed)");
}

async Task Disagreement()
{
    Console.WriteLine("\n=== Scenario 2: sources DISAGREE (second source lags 100 ticks) ===");
    var rpc = new RpcChainSource(rpcUrl);
    var fake = new FakeChainSource(SourceKind.Bob);
    var cfg = new GatewayConfig { RpcUrl = rpcUrl, BobUrls = Array.Empty<string>(), MinAgreeingSources = 2, TickAgreementTolerance = 3 };
    var verifier = new MultiSourceVerifier(new IChainSource[] { rpc, fake }, cfg);

    var real = await rpc.GetTickAsync(default);
    fake.Tick = real.Tick - 100;            // lagging / forked endpoint
    var c = await verifier.GetTickAsync(default);
    Print(c);
    var tp = new TickProvider(verifier, cfg);
    try { await tp.NextTargetTickAsync(default); Console.WriteLine("  (unexpected) target resolved"); }
    catch (InvalidOperationException ex) { Console.WriteLine($"  REFUSED to target a tick: {ex.Message}"); }

    fake.Balance = 999;                      // disagree on balance too
    var bal = await verifier.VerifyBalanceAsync(QubicIdentity.FromSeed(QubicSeed.Generate()), default);
    Console.WriteLine($"  balance verified={bal.Accepted}  (credit withheld while sources disagree)");
}

void Print(TickConsensus c)
{
    foreach (var r in c.Readings)
        Console.WriteLine($"    {r.Source,-4} {(r.Live ? $"tick {r.Tick}" : "down")}");
    Console.WriteLine($"    => agreed {c.AgreedTick}  inAgreement={c.InAgreement}");
}

// ---------------------------------------------------------------------------
// 3: auto-resend. Two controlled sources. The first broadcast is never seen and
// its tick passes (a miss) → resend with a fresh tick; the second broadcast is
// made visible → confirmed. Watch ResendCount go 0 → 1 and the audit log.
// ---------------------------------------------------------------------------
async Task Resend(ILoggerFactory lf)
{
    Console.WriteLine("\n=== Scenario 3: auto-resend on a missed tick (deterministic) ===");
    var a = new FakeChainSource(SourceKind.Rpc) { Tick = 1000, Balance = 1_000_000 };
    var b = new FakeChainSource(SourceKind.Bob) { Tick = 1000, Balance = 1_000_000 };
    var cfg = new GatewayConfig
    {
        RpcUrl = "fake", BobUrls = Array.Empty<string>(), MinAgreeingSources = 2, TickAgreementTolerance = 3,
        TickOffset = 5, ExpiryGraceTicks = 2, AutoResend = true, MaxResends = 3,
        TrackPollInterval = TimeSpan.FromMilliseconds(300)
    };
    var verifier = new MultiSourceVerifier(new IChainSource[] { a, b }, cfg);
    var tp = new TickProvider(verifier, cfg, lf.CreateLogger<TickProvider>());
    var signer = new Qubic.Gateway.Core.SeedSigner(QubicSeed.Generate());  // offline signing is fine for the fakes
    var submitter = new TransactionSubmitter(verifier, tp, signer, cfg, lf.CreateLogger<TransactionSubmitter>());
    var dest = QubicIdentity.FromSeed(QubicSeed.Generate());

    // Chain simulator: advance ticks; make the SECOND broadcast confirm (first is never seen → missed).
    using var cts = new CancellationTokenSource();
    var sim = Task.Run(async () =>
    {
        bool confirmed = false;
        while (!cts.IsCancellationRequested)
        {
            await Task.Delay(150);
            a.Tick += 2; b.Tick += 2;
            if (!confirmed)
            {
                SignedTx? second = null;
                lock (a.Broadcasts) if (a.Broadcasts.Count >= 2) second = a.Broadcasts[1];
                if (second is not null)
                {
                    a.SetTx(second.Hash, TxState.Confirmed);
                    b.SetTx(second.Hash, TxState.Confirmed);
                    confirmed = true;
                }
            }
        }
    });

    var result = await submitter.SendAndConfirmAsync(dest, 1, p =>
        Console.WriteLine($"    [{p.Phase,-9}] attempt {p.Attempt} target {p.TargetTick} — {p.Detail}"), cts.Token);
    cts.Cancel();
    Console.WriteLine($"  => {result.State} after {result.Resends} resend(s); {result.AllHashes.Count} tx hash(es) tried");
}
