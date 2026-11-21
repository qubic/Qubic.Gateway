using Qubic.Core;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;

// ----------------------------------------------------------------------------
// Qubic.Gateway.Signer — the ONLY process that holds secrets in seedless mode.
// It derives identities and SIGNS transactions; it never broadcasts, never talks
// to the chain, and has no ledger. Run it isolated / HSM-backed / on a private
// network. The gateway calls it over HTTP.
// ----------------------------------------------------------------------------

string? Env(string k) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : null;

// Container HEALTHCHECK mode: probes /healthz (unauthenticated).
if (args.Length > 0 && args[0] == "--healthcheck")
{
    try
    {
        var url = (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://127.0.0.1:8080")
            .Split(';')[0].Replace("+", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1").TrimEnd('/');
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        return (int)(await hc.GetAsync(url + "/healthz")).StatusCode == 200 ? 0 : 1;
    }
    catch { return 1; }
}

var hotSeed = Env("QG_HOT_SEED") ?? throw new InvalidOperationException("QG_HOT_SEED is required.");
if (!QubicSeed.IsValid(hotSeed)) throw new InvalidOperationException("QG_HOT_SEED is not a valid 55-letter seed.");
var master = Env("QG_MASTER_SECRET");
var apiKey = Env("QG_SIGNER_KEY");   // shared secret the gateway must present (X-Signer-Key)

// Refuse to start unauthenticated. This process holds the hot seed (and, when a master
// secret is set, every deposit seed) and will sign fund-moving transactions for anyone
// who can reach it. Running on a private network is necessary but NOT sufficient — a key
// is the second, independent barrier, exactly as the gateway now requires QG_API_KEY.
var allowNoAuth = string.Equals(Env("QG_ALLOW_NO_AUTH"), "true", StringComparison.OrdinalIgnoreCase);
if (apiKey is null && !allowNoAuth)
    throw new InvalidOperationException(
        "Refusing to start: the signer holds the hot seed and signs fund-moving transactions, but QG_SIGNER_KEY is not set. " +
        "Set QG_SIGNER_KEY (the shared secret the gateway presents as the X-Signer-Key header), or set QG_ALLOW_NO_AUTH=true " +
        "to run without it on a trusted, isolated private network (NOT recommended).");

var builder = new TransactionBuilder();
var hotIdentity = QubicIdentity.FromSeed(hotSeed);
var addrMgr = string.IsNullOrWhiteSpace(master) ? null : new DepositAddressManager(master!);

var app = WebApplication.CreateBuilder(args).Build();

// Simple shared-secret guard (in addition to running on a private network).
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/healthz")) { await next(); return; }
    if (apiKey is not null && ctx.Request.Headers["X-Signer-Key"] != apiKey)
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next();
});

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/identity/hot", () => Results.Ok(new { identity = hotIdentity.Identity }));

app.MapGet("/identity/deposit/{userId}", (string userId) =>
    addrMgr is null
        ? Results.Problem("no master secret configured", statusCode: 503)
        : Results.Ok(new { userId, identity = addrMgr.Derive(userId).Identity.Identity }));

app.MapPost("/sign", (SignReq req) =>
{
    string seed; QubicIdentity source;
    if (req.Role == "hot") { seed = hotSeed; source = hotIdentity; }
    else if (req.Role == "deposit")
    {
        if (addrMgr is null) return Results.Problem("no master secret configured", statusCode: 503);
        if (string.IsNullOrWhiteSpace(req.UserId)) return Results.BadRequest(new { error = "userId required for deposit role" });
        var a = addrMgr.Derive(req.UserId);
        seed = a.Seed; source = a.Identity;
    }
    else return Results.BadRequest(new { error = "role must be 'hot' or 'deposit'" });

    if (!QubicIdentity.TryParse(req.Destination, out var dest)) return Results.BadRequest(new { error = "invalid destination" });
    if (req.Amount <= 0) return Results.BadRequest(new { error = "amount must be positive" });

    var tx = builder.CreateTransfer(source, dest, req.Amount, req.Tick);
    builder.Sign(tx, seed);   // the seed never leaves this process
    return Results.Ok(new { hash = tx.TransactionHash, rawBase64 = Convert.ToBase64String(tx.GetRawBytes()) });
});

app.Run();
return 0;

record SignReq(string Role, string? UserId, string Destination, long Amount, uint Tick);
