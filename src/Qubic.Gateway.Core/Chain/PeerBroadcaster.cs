using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qubic.Network;

namespace Qubic.Gateway.Core;

/// <summary>
/// Broadcasts a signed transaction DIRECTLY to a core peer over the native Qubic
/// protocol (TCP, default port 21841), independent of any RPC/Bob gateway. Adding
/// a few of these gives the best propagation coverage: a tx reaches the computors
/// even if every HTTP gateway is unhealthy.
///
/// The TCP connection is opened lazily and REUSED across broadcasts; on any error
/// it is torn down so the next broadcast reconnects. One instance == one peer.
/// </summary>
public sealed class PeerBroadcaster : ITxBroadcaster, IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly int _timeoutMs;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private QubicNodeClient? _client;

    public string Name { get; }

    public PeerBroadcaster(string host, int port = 21841, int timeoutMs = 10000, ILogger? log = null)
    {
        _host = host;
        _port = port;
        _timeoutMs = timeoutMs;
        _log = log ?? NullLogger.Instance;
        Name = $"Peer({host}:{port})";
    }

    /// <summary>Open (or verify) the connection ahead of time so the first broadcast isn't slowed by the TCP handshake. Best-effort.</summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        try { await EnsureConnectedAsync(ct).ConfigureAwait(false); _log.LogInformation("Peer {Name}: connected (broadcast target)", Name); }
        catch (Exception ex) { _log.LogWarning("Peer {Name}: initial connect failed ({Msg}); will retry on first broadcast", Name, ex.Message); }
    }

    public async Task BroadcastAsync(SignedTx signed, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var client = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            // dejavu = 0: the receiving core node stamps a FRESH random dejavu and
            // floods the tx onward. Sending 0 (rather than a fixed value) to each of
            // our entry peers means every peer starts its own independent flood, so
            // downstream message-level dedup can't collapse our redundant paths — the
            // widest propagation. (Explicit, not relying on the overload default.)
            await client.BroadcastRawTransactionAsync(signed.Raw, 0u, ct).ConfigureAwait(false);
        }
        catch
        {
            await ResetAsync().ConfigureAwait(false); // force a fresh connection next time
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<QubicNodeClient> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_client is { IsConnected: true }) return _client;
        await ResetAsync().ConfigureAwait(false);
        var client = new QubicNodeClient(_host, _port, _timeoutMs);
        await client.ConnectAsync(ct).ConfigureAwait(false);
        _client = client;
        return client;
    }

    private async Task ResetAsync()
    {
        if (_client is not null)
        {
            try { await _client.DisposeAsync().ConfigureAwait(false); } catch { /* best-effort */ }
            _client = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>
    /// Build the core-peer broadcast set from config: explicit <see cref="GatewayConfig.PeerEndpoints"/>
    /// when given, otherwise bootstrap from <see cref="GatewayConfig.PeerBootstrapDns"/>'s A records.
    /// At most <see cref="GatewayConfig.PeerBroadcastCount"/> peers (shuffled). Never throws — a
    /// DNS/resolve failure logs and returns what it has (possibly empty); peers only augment coverage.
    /// </summary>
    public static async Task<IReadOnlyList<PeerBroadcaster>> ResolveAsync(GatewayConfig cfg, ILoggerFactory lf, CancellationToken ct)
    {
        if (cfg.PeerBroadcastCount <= 0) return Array.Empty<PeerBroadcaster>();
        var log = lf.CreateLogger("PeerBootstrap");
        var endpoints = new List<(string host, int port)>();

        if (cfg.PeerEndpoints.Count > 0)
        {
            foreach (var e in cfg.PeerEndpoints)
                if (ParseEndpoint(e, cfg.PeerPort) is { } ep) endpoints.Add(ep);
            log.LogInformation("Core-peer broadcast: {Count} explicit endpoint(s) configured", endpoints.Count);
        }
        else if (!string.IsNullOrWhiteSpace(cfg.PeerBootstrapDns) &&
                 !string.Equals(cfg.PeerBootstrapDns, "none", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(cfg.PeerBootstrapDns!, ct).ConfigureAwait(false);
                var ipv4 = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                                .Select(a => a.ToString()).Distinct().ToList();
                foreach (var ip in ipv4) endpoints.Add((ip, cfg.PeerPort));
                log.LogInformation("Core-peer broadcast: bootstrap {Dns} resolved {Count} IPv4 peer(s)", cfg.PeerBootstrapDns, ipv4.Count);
            }
            catch (Exception ex)
            {
                log.LogWarning("Core-peer broadcast: DNS bootstrap {Dns} failed ({Msg}); continuing with RPC/Bob only", cfg.PeerBootstrapDns, ex.Message);
            }
        }

        // Shuffle and cap, so we spread across the resolved set rather than always the first few.
        var chosen = endpoints.OrderBy(_ => Guid.NewGuid()).Take(cfg.PeerBroadcastCount).ToList();
        return chosen.Select(e => new PeerBroadcaster(e.host, e.port, log: lf.CreateLogger<PeerBroadcaster>())).ToList();
    }

    /// <summary>
    /// Parse a "host" or "host:port" endpoint (IPv4/hostname). Returns null for a
    /// blank/garbage entry. Default port is the Qubic core peer port, 21841.
    /// </summary>
    public static (string host, int port)? ParseEndpoint(string entry, int defaultPort = 21841)
    {
        if (string.IsNullOrWhiteSpace(entry)) return null;
        var s = entry.Trim();
        var idx = s.LastIndexOf(':');
        if (idx <= 0) return (s, defaultPort);
        var host = s[..idx];
        var portStr = s[(idx + 1)..];
        if (string.IsNullOrWhiteSpace(host)) return null;
        return int.TryParse(portStr, out var p) && p is > 0 and <= 65535 ? (host, p) : (host, defaultPort);
    }
}
