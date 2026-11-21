using System.Net.Http.Json;
using Qubic.Core.Entities;
using Qubic.Gateway.Core;

namespace Qubic.Gateway.Host;

/// <summary>
/// Seedless signer: delegates signing to the remote signer service. The gateway
/// never sees the seed — it sends (destination, amount, tick) and receives the
/// signed wire bytes, which it broadcasts via Bob.
/// </summary>
public sealed class RemoteSigner : ISigner
{
    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _role;      // "hot" or "deposit"
    private readonly string? _userId;   // for deposit (sweep) signing

    public QubicIdentity SourceIdentity { get; }

    public RemoteSigner(HttpClient http, string signerUrl, string role, string? userId, QubicIdentity source)
    {
        _http = http;
        _url = signerUrl.TrimEnd('/');
        _role = role;
        _userId = userId;
        SourceIdentity = source;
    }

    public async Task<SignedTx> SignTransferAsync(QubicIdentity destination, long amount, uint tick, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync($"{_url}/sign",
            new { role = _role, userId = _userId, destination = destination.Identity, amount, tick }, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var r = await resp.Content.ReadFromJsonAsync<SignResponse>(cancellationToken: ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Empty response from signer service.");
        return new SignedTx(r.hash, Convert.FromBase64String(r.rawBase64), null); // raw-only → broadcasts via Bob
    }

    private sealed record SignResponse(string hash, string rawBase64);
}

/// <summary>Seedless deposit-address provider: asks the signer service for identities (no seed returned).</summary>
public sealed class RemoteAddressProvider : IDepositAddressProvider
{
    private readonly HttpClient _http;
    private readonly string _url;
    public bool HasSeeds => false;

    public RemoteAddressProvider(HttpClient http, string signerUrl) { _http = http; _url = signerUrl.TrimEnd('/'); }

    public async Task<DepositAddress> DeriveAsync(string userId, CancellationToken ct)
    {
        var r = await _http.GetFromJsonAsync<IdResponse>($"{_url}/identity/deposit/{Uri.EscapeDataString(userId)}", ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Empty response from signer service.");
        return new DepositAddress(userId, Seed: "", QubicIdentity.FromIdentity(r.identity)); // no seed — sweeps signed remotely
    }

    private sealed record IdResponse(string userId, string identity);
}
