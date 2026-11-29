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

// The signer holds the hot seed (and, with a master secret, every deposit seed) and will
// sign fund-moving transactions for anyone who can reach it. Authentication is MANDATORY —
// there is no unauthenticated mode for the seed-holder (a private network is necessary but
// not sufficient: any other container on it would otherwise sign at will).
var apiKey = Env("QG_SIGNER_KEY") ?? throw new InvalidOperationException(
    "Refusing to start: the signer holds the hot seed and signs fund-moving transactions, so QG_SIGNER_KEY is " +
    "mandatory. Set it to the shared secret the gateway presents as the X-Signer-Key header. (There is no " +
    "QG_ALLOW_NO_AUTH escape hatch for the signer — the seed-holder is never run unauthenticated.)");

// Optional per-signature amount ceiling: the signer refuses to sign a single transfer above
// this, capping the drain one request can cause. 0/unset = no ceiling.
var maxSignAmount = long.TryParse(Env("QG_SIGN_MAX_AMOUNT"), out var msa) && msa > 0 ? msa : 0;

var builder = new TransactionBuilder();
var hotIdentity = QubicIdentity.FromSeed(hotSeed);
var addrMgr = string.IsNullOrWhiteSpace(master) ? null : new DepositAddressManager(master!);

var signerBuilder = WebApplication.CreateBuilder(args);
// Cap request bodies: every signer payload is tiny (role/userId/destination/amount/tick), so a
// small limit rejects an oversized userId before it is K12-hashed and allocated (SEC-007/017).
signerBuilder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 32 * 1024);
var app = signerBuilder.Build();

// Shared-secret guard (in addition to running on a private network). /healthz is the only
// open endpoint (container healthcheck; it reveals nothing — just {status:ok}); every other
// endpoint requires the key.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/healthz")) { await next(); return; }
    // Constant-time compare so the key cannot be recovered by timing a wrong guess (SEC-015).
    if (!SecretComparer.Equals(ctx.Request.Headers["X-Signer-Key"].ToString(), apiKey))
    {
        app.Logger.LogWarning("Signer: unauthorized {Method} {Path} from {IP}",
            ctx.Request.Method, ctx.Request.Path, ctx.Connection.RemoteIpAddress);
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next();
});

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/identity/hot", () => Results.Ok(new { identity = hotIdentity.Identity }));

app.MapGet("/identity/deposit/{userId}", (string userId, HttpContext ctx) =>
{
    if (InputLimits.ValidateUserId(userId) is { } err) return Results.BadRequest(new { error = err });
    app.Logger.LogInformation("Signer: derive deposit identity user={User} caller={IP}", userId, ctx.Connection.RemoteIpAddress);
    return addrMgr is null
        ? Results.Problem("no master secret configured", statusCode: 503)
        : Results.Ok(new { userId, identity = addrMgr.Derive(userId).Identity.Identity });
});

app.MapPost("/sign", (SignReq req, HttpContext ctx) =>
{
    SignRole role;
    string seed; QubicIdentity source;
    if (req.Role == "hot") { role = SignRole.Hot; seed = hotSeed; source = hotIdentity; }
    else if (req.Role == "deposit")
    {
        if (addrMgr is null) return Results.Problem("no master secret configured", statusCode: 503);
        if (InputLimits.ValidateUserId(req.UserId) is { } uErr) return Results.BadRequest(new { error = uErr });
        var a = addrMgr.Derive(req.UserId!);
        role = SignRole.Deposit; seed = a.Seed; source = a.Identity;
    }
    else return Results.BadRequest(new { error = "role must be 'hot' or 'deposit'" });

    if (!QubicIdentity.TryParse(req.Destination, out var dest)) return Results.BadRequest(new { error = "invalid destination" });

    // AUDIT: record every signing request, authorized or not, with its caller.
    app.Logger.LogInformation("Signer: /sign role={Role} user={User} source={Source} dest={Dest} amount={Amount} tick={Tick} caller={IP}",
        req.Role, req.UserId, source.Identity, req.Destination, req.Amount, req.Tick, ctx.Connection.RemoteIpAddress);

    // Bind the signing authority: a sweep may only target the hot wallet, and an optional
    // ceiling caps per-request amount. This bounds what a leaked key / compromised gateway
    // can do even though it can authenticate.
    var auth = SignAuthorizationPolicy.Authorize(role, hotIdentity.Identity, req.Destination, req.Amount, maxSignAmount);
    if (!auth.Allowed)
    {
        app.Logger.LogWarning("Signer: REFUSED role={Role} dest={Dest} amount={Amount} — {Reason}", req.Role, req.Destination, req.Amount, auth.Denial);
        return Results.Json(new { error = auth.Denial }, statusCode: StatusCodes.Status403Forbidden);
    }

    var tx = builder.CreateTransfer(source, dest, req.Amount, req.Tick);
    builder.Sign(tx, seed);   // the seed never leaves this process
    return Results.Ok(new { hash = tx.TransactionHash, rawBase64 = Convert.ToBase64String(tx.GetRawBytes()) });
});

app.Run();
return 0;

record SignReq(string Role, string? UserId, string Destination, long Amount, uint Tick);
