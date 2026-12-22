using Qubic.Gateway.Core;

namespace Qubic.Gateway.Host;

/// <summary>
/// Durable webhook delivery. Settlement events are written to the transactional
/// outbox in the SAME store write as the state change that produced them (by the
/// deposit monitor and withdrawal service), each with a stable id. This pump
/// drains undelivered events, delivers them one attempt at a time via
/// <see cref="WebhookDispatcher"/>, and marks them delivered — so a crash, a
/// restart, or a long webhook outage can never silently lose an event. The
/// stable id lets the receiver dedup across redeliveries.
/// </summary>
public sealed class WebhookOutboxPump : IHostedService
{
    private readonly IStateStore _store;
    private readonly WebhookDispatcher _webhooks;
    private readonly ILogger<WebhookOutboxPump> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _interval;
    private Task? _loop;

    public WebhookOutboxPump(IStateStore store, WebhookDispatcher webhooks, IConfiguration cfg, ILogger<WebhookOutboxPump> log)
    {
        _store = store;
        _webhooks = webhooks;
        _log = log;
        _interval = TimeSpan.FromSeconds(int.TryParse(cfg["QG_WEBHOOK_POLL_SECONDS"], out var s) && s > 0 ? s : 3);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        _log.LogInformation("Webhook outbox pump started (interval {Interval}s, delivery {State})",
            _interval.TotalSeconds, _webhooks.Enabled ? "enabled" : "disabled (log-only drain)");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* expected on shutdown */ }
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pending = await _store.GetUndeliveredOutboxAsync(ct).ConfigureAwait(false);
                foreach (var e in pending)
                {
                    if (ct.IsCancellationRequested) break;
                    if (!_webhooks.Enabled)
                    {
                        // No webhook endpoint configured: drain so the outbox doesn't grow
                        // unbounded. The event is already in the audit log.
                        _log.LogDebug("Webhook {Type} id={Id} has no endpoint; draining from outbox", e.Type, e.Id);
                        await _store.MarkOutboxDeliveredAsync(e.Id, ct).ConfigureAwait(false);
                        continue;
                    }
                    // e.Attempts counts prior FAILURES, so this delivery is attempt #(Attempts + 1).
                    var ok = await _webhooks.TryDeliverAsync(e.Type, e.Id, e.PayloadJson, e.Attempts + 1, ct).ConfigureAwait(false);
                    if (ok) await _store.MarkOutboxDeliveredAsync(e.Id, ct).ConfigureAwait(false);
                    // else: record the failed attempt and leave it undelivered; retried on the next
                    // pump cycle (a fixed interval — NOT exponential backoff; a persistently failing
                    // endpoint is retried every cycle, by design, so a broken webhook stays loud).
                    // The counter lets operators see a struggling event.
                    else await _store.IncrementOutboxAttemptsAsync(e.Id, ct).ConfigureAwait(false);
                }
            }
            // Break ONLY when OUR worker token is cancelled (real shutdown). An OCE whose
            // token isn't ours — e.g. a webhook HTTP timeout bubbling up — must NOT stop
            // the pump, or all future events would stall until restart. Such an OCE falls
            // through to the generic handler, is logged, and the loop continues.
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Webhook outbox pump cycle error"); }

            try { await Task.Delay(_interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
}
