using Qubic.Core.Entities;
using Qubic.Gateway.Core;
using Qubic.Gateway.Host;
using Serilog;

// --- Container HEALTHCHECK mode ----------------------------------------------
// `qubic-gateway --healthcheck` probes /health and exits 0/1. Lets a shell-less
// chiseled image define a HEALTHCHECK without curl/wget.
if (args.Length > 0 && args[0] == "--healthcheck")
{
    try
    {
        var url = (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://127.0.0.1:8080")
            .Split(';')[0].Replace("+", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1");
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        var resp = await hc.GetAsync($"{url.TrimEnd('/')}/health");
        return (int)resp.StatusCode == 200 ? 0 : 1;
    }
    catch { return 1; }
}

// --- Serilog bootstrap (Console always; a rolling daily file when QG_LOG_FILE is set).
// See AuditLogger: the file sink must NOT use shared:true (it silently wrote nothing under
// the chiseled read-only container), and SelfLog is wired so a broken sink is never silent.
var logFile = Environment.GetEnvironmentVariable("QG_LOG_FILE");
Log.Logger = Qubic.Gateway.AuditLogger.Create(logFile);

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Host.UseSerilog();
    // Cap request bodies: all gateway requests are small JSON, so a tight limit rejects an
    // oversized userId / idempotency key before it is hashed and stored (SEC-007/017).
    builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);
    builder.Services.AddHttpClient();
    // Do NOT auto-follow redirects on ANY outbound client. A redirecting or compromised endpoint
    // (a chain source, the webhook receiver, or the signer) could otherwise bounce a request to
    // another host and .NET would forward custom headers — including X-Signer-Key — or the signed
    // webhook body to the redirect target. Fail on a 3xx instead of leaking (SEC-020).
    builder.Services.ConfigureHttpClientDefaults(b =>
        b.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }));
    builder.Services.ConfigureHttpJsonOptions(o =>
        o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

    // --- Config from environment ---------------------------------------------
    var cfg = builder.Configuration;
    string? S(string k) => string.IsNullOrWhiteSpace(cfg[k]) ? null : cfg[k];
    var bobEnv = S("QG_BOB_URL");  // comma-separated; unset => two public Bobs; "none" => RPC only
    IReadOnlyList<string> bobUrls =
        bobEnv is null ? GatewayConfig.DefaultBobUrls
        : bobEnv.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? Array.Empty<string>()
        : bobEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var gwConfig = new GatewayConfig
    {
        RpcUrl = S("QG_RPC_URL") ?? "https://rpc.qubic.org",
        BobUrls = bobUrls,
        MasterDepositSecret = S("QG_MASTER_SECRET"),
        MinAgreeingSources = int.TryParse(S("QG_MIN_SOURCES"), out var ms) ? ms : Math.Min(2, 1 + bobUrls.Count),
        // How close (in ticks) sources must be to count as agreeing on the head. Raised to 10
        // (from the historical 3) so small inter-node drift — common under load and at epoch
        // rollover — no longer collapses the quorum. Affects tick TARGETING only, never credit/
        // settlement verification (those require exact agreement). 0 would demand an exact match.
        TickAgreementTolerance = uint.TryParse(S("QG_TICK_TOLERANCE"), out var tt) ? tt : 10,
        DepositMode = Enum.TryParse<DepositDetectionMode>(S("QG_DEPOSIT_MODE"), ignoreCase: true, out var dm) ? dm : DepositDetectionMode.Auto,
        AutoTickOffset = !string.Equals(S("QG_AUTO_TICK_OFFSET"), "false", StringComparison.OrdinalIgnoreCase),
        AutoTargetLeadSeconds = double.TryParse(S("QG_AUTO_LEAD_SECONDS"), out var ls) ? ls : 10,
        TickOffset = uint.TryParse(S("QG_TICK_OFFSET"), out var to) ? to : 8,
        AutoResend = !string.Equals(S("QG_AUTO_RESEND"), "false", StringComparison.OrdinalIgnoreCase),
        MaxResends = int.TryParse(S("QG_MAX_RESENDS"), out var mr) ? mr : 10,
        RejectUnderfundedWithdrawals = string.Equals(S("QG_REJECT_UNDERFUNDED"), "true", StringComparison.OrdinalIgnoreCase),
        // Robustness knobs (0.0.3): coalesce concurrent tick reads (b1) and park a
        // rate-limited source instead of hammering it (b2). 0 disables either.
        TickCacheTtl = int.TryParse(S("QG_TICK_CACHE_MS"), out var tc) ? TimeSpan.FromMilliseconds(tc) : TimeSpan.FromMilliseconds(900),
        SourceCooldown = int.TryParse(S("QG_SOURCE_COOLDOWN_SECONDS"), out var sc) ? TimeSpan.FromSeconds(sc) : TimeSpan.FromSeconds(5),
        // Authoritative mode: an own, trusted Bob as the sole source of truth while healthy.
        AuthoritativeUrl = S("QG_AUTHORITATIVE_URL"),
        AuthoritativeFallback = string.Equals(S("QG_AUTHORITATIVE_FALLBACK"), "quorum", StringComparison.OrdinalIgnoreCase)
            ? AuthoritativeFallbackMode.Quorum : AuthoritativeFallbackMode.Wait,
        AuthoritativeMaxStaleness = int.TryParse(S("QG_AUTHORITATIVE_MAX_STALENESS_SECONDS"), out var ast) ? TimeSpan.FromSeconds(ast) : TimeSpan.FromSeconds(15),
        // Direct core-peer broadcast (native protocol). Explicit QG_PEERS wins; else
        // bootstrap from QG_PEER_DNS (default corenet.qubic.li) and use QG_PEER_COUNT.
        PeerEndpoints = S("QG_PEERS") is { } pe && pe.Trim().Length > 0
            ? pe.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>(),
        PeerBootstrapDns = S("QG_PEER_DNS") ?? "corenet.qubic.li",
        PeerBroadcastCount = int.TryParse(S("QG_PEER_COUNT"), out var pc) ? pc : 3,
    };
    gwConfig.Validate();

    // Refuse to start with a webhook URL but no (or a too-short) signing secret: events would be
    // signed with a publicly-computable key, so receivers couldn't tell genuine events from forged
    // ones. Mirrors the mandatory-QG_API_KEY guard (SEC-005).
    if (WebhookSecretPolicy.Validate(S("QG_WEBHOOK_URL"), S("QG_WEBHOOK_SECRET")) is { } whErr)
        throw new InvalidOperationException("Refusing to start: " + whErr);

    // Loudly warn on legal-but-risky configuration (e.g. a single-source quorum) so a fund-safety
    // downgrade can't happen silently (SEC-011).
    foreach (var warn in gwConfig.SafetyWarnings())
        Log.Warning("CONFIG WARNING: {Warning}", warn);

    var hotSeed = S("QG_HOT_SEED");
    var statePath = S("QG_STATE_FILE") ?? "/data/gateway.db";

    // --- signing mode: local seed, seedless (remote signer), or disabled ------
    var signerUrl = S("QG_SIGNER_URL");
    var seedless = signerUrl is not null && hotSeed is null;
    ISigner hotSigner;
    Qubic.Gateway.Core.IDepositAddressProvider? addrProvider = null;
    Func<Qubic.Gateway.Core.DepositAddress, ISigner>? sweepFactory = null;

    if (seedless)
    {
        // No auto-redirect: the signer key travels in a header, so a redirecting signer endpoint
        // must NOT receive it on a follow-up to another host; also bound the response size (SEC-020).
        var signerHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 1 * 1024 * 1024
        };
        if (S("QG_SIGNER_KEY") is { } sk) signerHttp.DefaultRequestHeaders.Add("X-Signer-Key", sk);
        var baseUrl = signerUrl!.TrimEnd('/');

        QubicIdentity hotId = default;
        for (int attempt = 1; ; attempt++)
        {
            try { var r = await signerHttp.GetFromJsonAsync<HotId>($"{baseUrl}/identity/hot"); hotId = QubicIdentity.FromIdentity(r!.identity); break; }
            catch (Exception ex) when (attempt < 30) { Log.Warning("Waiting for signer service ({Attempt}/30): {Msg}", attempt, ex.Message); await Task.Delay(2000); }
        }
        hotSigner = new RemoteSigner(signerHttp, baseUrl, "hot", null, hotId);
        addrProvider = new RemoteAddressProvider(signerHttp, baseUrl);
        sweepFactory = addr => new RemoteSigner(signerHttp, baseUrl, "deposit", addr.UserId, addr.Identity);
        Log.Information("SEEDLESS mode: signing delegated to {Url}; hot wallet {Hot}", baseUrl, hotId.Identity);
    }
    else
    {
        hotSigner = hotSeed is null ? new DisabledSigner() : new SeedSigner(hotSeed);
    }

    builder.Services.AddSingleton(gwConfig);
    builder.Services.AddSingleton<IStateStore>(_ => new SqliteStateStore(statePath));
    builder.Services.AddSingleton<ISigner>(hotSigner);
    builder.Services.AddSingleton<WebhookDispatcher>();
    builder.Services.AddSingleton(sp => new GatewayEngine(
        sp.GetRequiredService<GatewayConfig>(),
        sp.GetRequiredService<ISigner>(),
        sp.GetRequiredService<IStateStore>(),
        sp.GetRequiredService<ILoggerFactory>(),
        sources: null,
        addressProvider: addrProvider,
        sweepSignerFactory: sweepFactory));
    builder.Services.AddHostedService<EngineRunner>();
    builder.Services.AddHostedService<WebhookOutboxPump>();

    var app = builder.Build();
    app.UseSerilogRequestLogging();

    // --- API key auth on /v1/* -----------------------------------------------
    var apiKey = S("QG_API_KEY");

    // Refuse to start fund-moving without authentication. If a hot wallet is configured
    // (local seed or a remote signer), the /v1 endpoints can submit real withdrawals and
    // sweeps; running them with no API key exposes signing authority to anyone who can
    // reach the port. Require QG_API_KEY, or an explicit, documented opt-out.
    var canMoveFunds = hotSigner is not DisabledSigner;
    // A master secret (even with no hot wallet) also exposes a sensitive API: anyone who reaches
    // the port can register deposit addresses and read deposit history (#8.3). Require a key then too.
    var hasMasterSecret = !string.IsNullOrWhiteSpace(gwConfig.MasterDepositSecret);
    var requiresAuth = canMoveFunds || hasMasterSecret;
    var allowNoAuth = string.Equals(S("QG_ALLOW_NO_AUTH"), "true", StringComparison.OrdinalIgnoreCase);
    if (requiresAuth && apiKey is null && !allowNoAuth)
        throw new InvalidOperationException(
            "Refusing to start: " +
            (canMoveFunds ? "a hot wallet is configured (withdrawals/sweeps are live)"
                          : "a deposit master secret is configured (deposit addresses can be registered and history read)") +
            " but QG_API_KEY is not set. Set QG_API_KEY to protect the /v1 API, or set QG_ALLOW_NO_AUTH=true to run without it (NOT recommended).");
    if (requiresAuth && apiKey is null && allowNoAuth)
        Log.Warning("QG_ALLOW_NO_AUTH=true: the /v1 API is running WITHOUT authentication");
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/v1") && apiKey is not null)
        {
            // Constant-time compare so the key can't be recovered by timing a wrong guess (SEC-015).
            if (!SecretComparer.Equals(ctx.Request.Headers["X-API-Key"].ToString(), apiKey))
            {
                app.Logger.LogWarning("Unauthorized {Method} {Path} from {IP}", ctx.Request.Method, ctx.Request.Path, ctx.Connection.RemoteIpAddress);
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { error = "invalid or missing X-API-Key" });
                return;
            }
        }
        await next();
    });

    var engine = app.Services.GetRequiredService<GatewayEngine>();

    // --- Health (open) --------------------------------------------------------
    app.MapGet("/health", async (CancellationToken ct) =>
    {
        // Prefer the consensus the background loop keeps fresh (~3s) so this endpoint
        // is cheap — but only while it's actually FRESH. If the monitor has stalled or
        // exited, the cached value would otherwise let /health report "healthy" forever
        // off a stale read; so once it ages past the staleness window we force a bounded
        // live read (which also self-heals Last), and degrade if even that can't agree.
        var c = engine.Tick.IsLastFresh(TimeSpan.FromSeconds(30)) ? engine.Tick.Last : null;
        if (c is null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            try { c = await engine.Tick.GetConsensusAsync(cts.Token); }
            catch { c = new TickConsensus(0, 0, 0, false, Array.Empty<TickReading>()); }
        }

        // Chain connectivity is necessary but NOT sufficient: the deposit monitor loop can
        // die (an escaped exception, or a hang) while tick reads still succeed, leaving
        // /health green forever as deposits silently stop. Treat a monitor that hasn't
        // completed a loop iteration within several poll intervals as a readiness failure.
        var monitorWindow = TimeSpan.FromSeconds(Math.Max(30, gwConfig.DepositPollInterval.TotalSeconds * 5));
        var monitorProgressing = engine.Deposits.IsProgressing(monitorWindow);
        var monitorAgeSec = (DateTime.UtcNow - engine.Deposits.LastProgressUtc).TotalSeconds;
        // In subscription mode the promote loop's heartbeat is independent of the Bob streams,
        // so a loop that keeps ticking while every stream is down would still look alive. Gate
        // readiness on discovery being up (≥1 stream subscribed) as a separate dimension.
        var discoveryHealthy = engine.Deposits.IsDiscoveryHealthy();

        // InAgreement already means "enough sources agreed per the EFFECTIVE policy": the
        // verifier's authority gate resolves the threshold (quorum MinAgreeingSources, or 1
        // in pure-authoritative mode), so bestCount>=threshold is the readiness condition.
        // A separate `LiveSources >= MinAgreeingSources` clause would be redundant in quorum
        // mode (InAgreement implies it) and WRONG in authoritative mode, where a healthy
        // 1-of-1 decision reports LiveSources=1 < the default 2 and would peg /health at 503.
        var chainOk = c.InAgreement;
        var healthy = chainOk && monitorProgressing && discoveryHealthy;
        return Results.Json(new
        {
            status = healthy ? "healthy" : "degraded",
            agreedTick = c.AgreedTick,
            epoch = c.Epoch,
            inAgreement = c.InAgreement,
            monitor = new
            {
                progressing = monitorProgressing,
                discoveryHealthy,
                subscriptionMode = engine.Deposits.UsesSubscriptionDiscovery,
                lastProgressUtc = engine.Deposits.LastProgressUtc,
                ageSeconds = Math.Round(monitorAgeSec, 1)
            },
            sources = c.Readings.Select(r => new { source = r.Name, kind = r.Source.ToString(), live = r.Live, tick = r.Tick, error = r.Error }),
            policy = gwConfig.AuthoritativeEnabled
                ? $"authoritative (1 source when healthy, else {gwConfig.MinAgreeingSources}-of-{engine.Sources.Count})"
                : $"{gwConfig.MinAgreeingSources}-of-{engine.Sources.Count}"
        }, statusCode: healthy ? 200 : 503);
    });

    // --- Tick -----------------------------------------------------------------
    app.MapGet("/v1/tick", async (CancellationToken ct) =>
    {
        var c = await engine.Tick.GetConsensusAsync(ct);
        var (offset, mode) = engine.Tick.PreviewOffset();
        return Results.Ok(new { agreedTick = c.AgreedTick, epoch = c.Epoch, inAgreement = c.InAgreement,
            targetOffset = offset, offsetMode = mode, autoOffset = engine.Tick.AutoOffset,
            estimatedTickMs = engine.Tick.EstimatedTickMs,
            sources = c.Readings.Select(r => new { source = r.Name, kind = r.Source.ToString(), live = r.Live, tick = r.Tick }) });
    });

    // --- Deposit addresses ----------------------------------------------------
    app.MapPost("/v1/deposit-addresses", async (CreateAddressReq req, CancellationToken ct) =>
    {
        if (engine.Addresses is null) return Results.Problem("deposit addresses disabled (set QG_MASTER_SECRET or QG_SIGNER_URL)", statusCode: 503);
        if (InputLimits.ValidateUserId(req.UserId) is { } err) return Results.BadRequest(new { error = err });
        var a = await engine.Addresses.DeriveAsync(req.UserId, ct);
        await engine.Deposits.WatchAsync(a, ct);
        return Results.Ok(new { userId = a.UserId, identity = a.Identity.Identity });
    });

    app.MapGet("/v1/deposits", async (IStateStore store, CancellationToken ct) =>
        Results.Ok(await store.GetDepositsAsync(ct)));

    // Sweep a user's deposit address into the hot wallet (deposit → hot leg). The sweep
    // runs in the background (off the request token) but is TRACKED: a durable SweepRecord
    // is persisted before the task starts and updated with the outcome, so a caller can
    // poll GET /v1/sweeps/{id} to distinguish queued/running from completed/failed, and a
    // restart marks an in-flight job Interrupted instead of leaving it a silent no-op.
    app.MapPost("/v1/sweeps", async (SweepReq req, IStateStore store, CancellationToken ct) =>
    {
        if (engine.Sweeps is null || engine.Addresses is null)
            return Results.Problem("sweeps disabled (need deposit addresses + a signer)", statusCode: 503);
        if (InputLimits.ValidateUserId(req.UserId) is { } err) return Results.BadRequest(new { error = err });
        var addr = await engine.Addresses.DeriveAsync(req.UserId, ct);
        // One sweep per address at a time (M2): a sweep drains the whole balance, so a concurrent
        // second sweep of the same address would redundantly re-drain. Claim the address now; the
        // job's finally releases it. Reject (409) rather than queue a doomed duplicate.
        if (!engine.TryBeginSweep(addr.Identity.Identity))
            return Results.Conflict(new { error = "a sweep for this address is already in progress", userId = req.UserId, identity = addr.Identity.Identity });
        var job = new SweepRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = req.UserId,
            FromIdentity = addr.Identity.Identity,
            ToIdentity = engine.HotWallet.Identity,
            State = SweepState.Queued
        };
        try { await store.UpsertSweepAsync(job, CancellationToken.None); }
        catch { engine.EndSweep(addr.Identity.Identity); throw; }   // never leak the claim if we can't enqueue
        _ = Task.Run(() => RunSweepJobAsync(engine, store, job, addr, app.Logger));
        return Results.Accepted($"/v1/sweeps/{job.Id}",
            new { id = job.Id, userId = req.UserId, from = addr.Identity.Identity, to = job.ToIdentity, status = "queued" });
    });

    app.MapGet("/v1/sweeps", async (IStateStore store, CancellationToken ct) =>
        Results.Ok(await store.GetSweepsAsync(ct)));

    app.MapGet("/v1/sweeps/{id}", async (string id, IStateStore store, CancellationToken ct) =>
        await store.GetSweepAsync(id, ct) is { } s ? Results.Ok(s) : Results.NotFound(new { error = "unknown sweep id" }));

    // --- Withdrawals ----------------------------------------------------------
    app.MapPost("/v1/withdrawals", async (WithdrawReq req, CancellationToken ct) =>
    {
        // Deposit-only deployment (no hot wallet / signer): refuse BEFORE claiming the idempotency
        // key or starting work (#8.1). Otherwise the key is claimed and the record settles Failed
        // via the detached signer throw, emitting a spurious withdrawal.failed.
        if (!canMoveFunds) return Results.Problem("withdrawals are disabled: no hot wallet or signer is configured", statusCode: 503);
        if (InputLimits.ValidateIdempotencyKey(req.IdempotencyKey) is { } kErr) return Results.BadRequest(new { error = kErr });
        if (!QubicIdentity.TryParse(req.ToIdentity ?? "", out _)) return Results.BadRequest(new { error = "invalid toIdentity" });
        if (InputLimits.ValidateAmount(req.Amount) is { } aErr) return Results.BadRequest(new { error = aErr });
        try
        {
            var rec = await engine.Withdrawals.WithdrawAsync(req.IdempotencyKey, req.ToIdentity!, req.Amount, ct);
            return Results.Accepted($"/v1/withdrawals/{rec.IdempotencyKey}", rec);
        }
        // Fail-fast underfunding guard (QG_REJECT_UNDERFUNDED): the hot wallet can't cover it —
        // 422 Unprocessable Entity (the request is well-formed but can't be acted on right now).
        catch (InsufficientBalanceException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity); }
        // Reusing an idempotency key for a DIFFERENT amount/destination: a client
        // conflict, not a server fault — 409 (the basic args are pre-validated above).
        catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
        catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 503); }
    });

    app.MapGet("/v1/withdrawals/{key}", async (string key, IStateStore store, CancellationToken ct) =>
        await store.GetWithdrawalAsync(key, ct) is { } w ? Results.Ok(w) : Results.NotFound());

    app.MapGet("/v1/withdrawals", async (IStateStore store, CancellationToken ct) =>
        Results.Ok(await store.GetWithdrawalsAsync(ct)));

    // --- Balances (verified) --------------------------------------------------
    app.MapGet("/v1/balances/{identity}", async (string identity, CancellationToken ct) =>
    {
        if (!QubicIdentity.TryParse(identity, out var id)) return Results.BadRequest(new { error = "invalid identity" });
        var v = await engine.Verifier.VerifyBalanceAsync(id, ct);
        return Results.Ok(new { identity, amount = v.Amount, verified = v.Accepted, agreeing = v.Agreeing, liveSources = v.LiveSources,
            sources = v.Readings.Select(r => new { source = r.Name, kind = r.Source.ToString(), live = r.Live, amount = r.Amount }) });
    });

    Log.Information("Qubic.Gateway starting. rpc={Rpc} bobs={Bobs} policy={Policy} signer={Signer} logFile={LogFile}",
        gwConfig.RpcUrl, gwConfig.BobUrls.Count == 0 ? "(none)" : string.Join(",", gwConfig.BobUrls),
        $"{gwConfig.MinAgreeingSources}-of-{engine.Sources.Count}",
        seedless ? "seedless (remote)" : hotSeed is null ? "disabled" : "local-seed", logFile ?? "(console only)");

    app.Run();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Qubic.Gateway terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

// Runs a tracked sweep to completion, updating its durable record at each step so a
// caller polling GET /v1/sweeps/{id} always sees an accurate status. The verified
// balance is read here (not inside SweepAllAsync) so the exact amount being swept is
// recorded on the job, and the signed attempt's hash+tick are persisted BEFORE broadcast
// (via onAttemptPrepared) so a restart after broadcast can reconcile the on-chain outcome
// instead of leaving an Interrupted job with no transaction handle.
static async Task RunSweepJobAsync(GatewayEngine engine, IStateStore store, SweepRecord job, DepositAddress addr, Microsoft.Extensions.Logging.ILogger logger)
{
    try
    {
        job.State = SweepState.Running;
        await store.UpsertSweepAsync(job, CancellationToken.None);

        // Capture the tick the swept balance is read as-of — BEFORE the balance read, so it is a
        // conservative lower bound. Completed-sweep linking (issue M3) stamps only deposits that
        // settled at or before this tick, never ones that arrive while the sweep is in flight.
        var asOf = await engine.Verifier.GetTickAsync(CancellationToken.None);
        uint sweptAsOfTick = asOf.InAgreement ? asOf.AgreedTick : 0u;

        var bal = await engine.Verifier.VerifyBalanceAsync(addr.Identity, CancellationToken.None);
        switch (SweepPreflightClassifier.Classify(bal.Accepted, bal.Amount))
        {
            case SweepPreflight.BalanceUnavailable:
                // Sources down or in disagreement — NOT a verified zero. Terminal for this
                // job, but a distinct status so the caller knows it is safe to retry.
                job.State = SweepState.BalanceUnavailable;
                job.Error = "balance could not be quorum-verified (sources unavailable or in disagreement); safe to retry later";
                return;
            case SweepPreflight.NothingToSweep:
                job.State = SweepState.NothingToSweep;
                return;
        }

        job.Amount = bal.Amount;
        await store.UpsertSweepAsync(job, CancellationToken.None);

        var result = await engine.Sweeps!.SweepAsync(addr, bal.Amount, onProgress: null, ct: CancellationToken.None,
            onAttemptPrepared: async (hash, tick, attempt) =>
            {
                // Persisted BEFORE this attempt is broadcast: if the gateway restarts after
                // the transfer settled, the job already carries the hash+tick to reconcile.
                job.FinalHash = hash;
                job.FinalTargetTick = tick;
                job.Resends = attempt;
                await store.UpsertSweepAsync(job, CancellationToken.None);
            });
        job.FinalHash = result.FinalHash;
        job.FinalTargetTick = result.FinalTargetTick;
        job.Resends = result.Resends;
        if (result.State == TxState.Confirmed)
        {
            job.State = SweepState.Completed;
            // Link the sweep back to the credited deposits it moved so GET /v1/deposits
            // reports their SweepTxHash and Swept state instead of a stale Credited/null (issue #9).
            await SweepDepositLinker.LinkCompletedSweepAsync(store, addr.Identity.Identity, job.FinalHash, sweptAsOfTick, CancellationToken.None);
        }
        else { job.State = SweepState.Failed; job.Error = $"sweep ended in state {result.State}"; }
    }
    catch (Exception ex)
    {
        job.State = SweepState.Failed;
        job.Error = ex.Message;
        logger.LogError(ex, "Sweep job {Id} for {User} failed", job.Id, job.UserId);
    }
    finally
    {
        engine.EndSweep(addr.Identity.Identity);   // release the per-address claim (M2)
        job.ResolvedUtc = DateTime.UtcNow;
        try { await store.UpsertSweepAsync(job, CancellationToken.None); } catch { /* best-effort final persist */ }
    }
}

record CreateAddressReq(string UserId);
record WithdrawReq(string IdempotencyKey, string? ToIdentity, long Amount);
record SweepReq(string UserId);
record HotId(string identity);
