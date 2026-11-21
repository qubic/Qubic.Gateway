using System.Net.Http.Json;
using Qubic.Core.Entities;
using Qubic.Rpc;
using Qubic.Rpc.Models;

namespace Qubic.Gateway.Core;

/// <summary>Chain source backed by the public HTTP RPC (Qubic.Rpc).</summary>
public sealed class RpcChainSource : IChainSource, IDisposable
{
    private readonly HttpClient _http;
    private readonly QubicRpcClient _rpc;
    public SourceKind Kind => SourceKind.Rpc;
    public string Name { get; }

    public RpcChainSource(string baseUrl, string? name = null)
    {
        _http = new HttpClient { BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/") };
        _rpc = new QubicRpcClient(_http, ownsHttpClient: false);
        Name = name ?? $"Rpc({Host(baseUrl)})";
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    public async Task<TickReading> GetTickAsync(CancellationToken ct)
    {
        try
        {
            var t = await _rpc.GetTickInfoAsync(ct).ConfigureAwait(false);
            return new TickReading(Kind, Name, t.Tick, t.Epoch, Live: true);
        }
        catch (Exception ex) { return new TickReading(Kind, Name, 0, 0, Live: false, ex.Message); }
    }

    public async Task<uint?> GetIndexedTickAsync(CancellationToken ct)
    {
        try
        {
            // The archive's last PROCESSED tick — lags the sync head; the correct
            // "has this source indexed through tick N" signal.
            var r = await _rpc.GetLastProcessedTickAsync(ct).ConfigureAwait(false);
            return r.TickNumber == 0 ? null : r.TickNumber;
        }
        catch { return null; }
    }

    public async Task<BalanceReading> GetBalanceAsync(QubicIdentity identity, CancellationToken ct)
    {
        try
        {
            var b = await _rpc.GetBalanceAsync(identity, ct).ConfigureAwait(false);
            return new BalanceReading(Kind, Name, b.Amount, b.IncomingCount, b.OutgoingCount, Live: true);
        }
        catch (Exception ex) { return new BalanceReading(Kind, Name, 0, 0, 0, Live: false, ex.Message); }
    }

    public async Task<TxStatusReading> GetTxStatusAsync(string txHash, CancellationToken ct)
    {
        try
        {
            var info = await _rpc.GetTransactionByHashAsync(txHash, ct).ConfigureAwait(false);
            if (info is null || string.IsNullOrEmpty(info.Hash))
                // Looked and it is not there: explicit absence, NOT ambiguous "pending".
                // Only this (from a quorum) may be treated as a miss.
                return new TxStatusReading(Kind, Name, TxState.NotFound, null, null, Live: true);
            // MoneyFlew is the authoritative success flag for a QU transfer.
            var state = info.MoneyFlew switch
            {
                true => TxState.Confirmed,
                false => TxState.Failed,
                _ => TxState.Pending
            };
            return new TxStatusReading(Kind, Name, state, info.MoneyFlew, info.TickNumber, Live: true);
        }
        catch (Exception ex) { return new TxStatusReading(Kind, Name, TxState.Pending, null, null, Live: false, ex.Message); }
    }

    // Qubic Archive Query API hard limits (archive-query-service v2): a single page
    // returns at most 1000 rows, the offset cannot exceed 10000, and hits.total is
    // ITSELF capped at 10000. A range with more than 10000 matching transfers therefore
    // cannot be read in a single linear pass — it must be split into narrower tick
    // sub-ranges, each of which reports fewer than the cap and is fully readable.
    private const uint MaxPageSize = 1000;        // server maximum `size`
    private const uint MaxReachableOffset = 10000;// server maximum `offset`
    private const uint TotalCap = 10000;          // hits.total is capped at this value
    // The identity-history range query REJECTS a range "of size 0 or 1" (per the archive
    // contract), i.e. any window with Lte - Gte <= 1. Such a narrow window is read instead
    // through the transactions-for-tick endpoint (one call per tick), so require at least
    // this span before using the range query.
    private const uint MinHistorySpan = 2;

    public Task<IReadOnlyList<IncomingTransfer>> GetIncomingTransfersAsync(QubicIdentity identity, uint fromTick, uint toTick, CancellationToken ct)
        => ReadTransfersAsync(identity, fromTick, toTick,
            fetchPage: async (lo, hi, offset, size, c) =>
            {
                var req = new TransactionsForIdentityRequest
                {
                    Identity = identity.Identity,
                    // Narrow server-side to transfers *into* this identity, within the tick window.
                    Filters = new TransactionFilters { Destination = identity.Identity },
                    Ranges = new TransactionRanges
                    {
                        TickNumber = new RangeFilter { Gte = lo.ToString(), Lte = hi.ToString() }
                    },
                    Pagination = new PaginationOptions { Offset = offset, Size = size }
                };
                var res = await _rpc.GetTransactionsForIdentityAsync(req, c).ConfigureAwait(false);
                return (res.Transactions ?? new(), res.Hits?.Total ?? 0u);
            },
            // A tick holds at most a protocol-bounded number of transactions, returned in one
            // unpaginated call; we filter to this identity locally.
            fetchTick: (tick, c) => _rpc.GetTransactionsForTickAsync(tick, c),
            ct);

    /// <summary>
    /// Read EVERY matching transfer in an identity-history range before returning — the
    /// archive paginates, and reading only the first page would silently drop transfers
    /// beyond it, after which the deposit monitor advances its cursor past them (a
    /// permanent miss). The archive's limits are respected throughout:
    ///   * page size is clamped to the server max (1000);
    ///   * a NARROW window (span &lt; 2, which the range query rejects as "size 0 or 1")
    ///     is read tick-by-tick via <paramref name="fetchTick"/> and filtered locally;
    ///   * a range whose reported total reaches the 10000 cap (so it may hold MORE than we
    ///     can page to) is BISECTED by tick and each half read fully — narrow halves fall
    ///     through to the per-tick path, so a split never emits a rejected range;
    ///   * an empty page before an EXACT (sub-cap) total is a truncated/inconsistent
    ///     response and THROWS, so the caller leaves the cursor put and retries rather than
    ///     banking an incomplete scan.
    /// Duplicate rows (from a split overlap or a re-served page) are dropped here by hash
    /// and again by the monitor's insert-if-absent. Pure (both fetches are injected) so the
    /// paging + range-splitting logic is unit-testable without the wire.
    /// </summary>
    internal static async Task<IReadOnlyList<IncomingTransfer>> ReadTransfersAsync(
        QubicIdentity identity, uint fromTick, uint toTick,
        Func<uint, uint, uint, uint, CancellationToken, Task<(IReadOnlyList<TransactionInfo> rows, uint total)>> fetchPage,
        Func<uint, CancellationToken, Task<IReadOnlyList<TransactionInfo>>> fetchTick,
        CancellationToken ct)
    {
        var list = new List<IncomingTransfer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await ReadRangeAsync(list, seen, identity, fromTick, toTick, fetchPage, fetchTick, ct).ConfigureAwait(false);
        return list;
    }

    private static void AddIfIncoming(List<IncomingTransfer> acc, HashSet<string> seen, QubicIdentity identity, TransactionInfo tx)
    {
        if (!string.Equals(tx.Destination, identity.Identity, StringComparison.Ordinal)) return; // not into this identity
        if (tx.MoneyFlew == false) return;                                   // ignore failed transfers
        if (!long.TryParse(tx.Amount, out var amount) || amount <= 0) return;
        if (seen.Add(tx.Hash))
            acc.Add(new IncomingTransfer(tx.Hash, tx.Source, tx.Destination, amount, tx.TickNumber));
    }

    private static async Task ReadRangeAsync(
        List<IncomingTransfer> acc, HashSet<string> seen, QubicIdentity identity,
        uint fromTick, uint toTick,
        Func<uint, uint, uint, uint, CancellationToken, Task<(IReadOnlyList<TransactionInfo> rows, uint total)>> fetchPage,
        Func<uint, CancellationToken, Task<IReadOnlyList<TransactionInfo>>> fetchTick,
        CancellationToken ct)
    {
        // Narrow window (1 or 2 ticks): the identity-history range query rejects it, so read
        // each tick individually. A tick's transaction set is protocol-bounded and returned
        // in one unpaginated call, so this is always complete and never meets the cap.
        if (toTick - fromTick < MinHistorySpan)
        {
            for (uint tick = fromTick; ; tick++)
            {
                var rows = await fetchTick(tick, ct).ConfigureAwait(false);
                if (rows is not null)
                    foreach (var tx in rows) AddIfIncoming(acc, seen, identity, tx);
                if (tick >= toTick) break; // inclusive; the break (not a loop condition) guards uint overflow
            }
            return;
        }

        uint offset = 0;
        uint total = uint.MaxValue; // until the first response reports it
        while (offset < total && offset < MaxReachableOffset)
        {
            var (rows, reportedTotal) = await fetchPage(fromTick, toTick, offset, MaxPageSize, ct).ConfigureAwait(false);
            total = reportedTotal;          // authoritative count of matching rows (capped at TotalCap)
            int n = rows?.Count ?? 0;
            if (rows is not null)
                foreach (var tx in rows) AddIfIncoming(acc, seen, identity, tx);

            if (n == 0)
            {
                // An empty page before an EXACT total (below the cap, so trustworthy) means
                // the server returned fewer rows than it claims exist — an incomplete read.
                // Fail so the scan is NOT treated as covering the range.
                if (total < TotalCap && offset < total)
                    throw new InvalidOperationException(
                        $"Archive returned an empty page at offset {offset} but reports {total} matching transfers for " +
                        $"{identity.Identity} in [{fromTick},{toTick}] — incomplete result; refusing to treat the range as scanned.");
                break; // genuinely exhausted (offset >= total), or at/over the cap
            }
            offset += (uint)n; // advance by rows actually returned (handles a server clamping size)
        }

        // If the total is pinned at the cap, or we hit the max reachable offset, there may
        // be more rows we cannot linearly reach — bisect the tick range and read each half.
        // (span >= MinHistorySpan >= 2 here, so fromTick < toTick and bisection makes progress;
        // halves that become narrow are handled by the per-tick path above.)
        bool capReached = total >= TotalCap || offset >= MaxReachableOffset;
        if (!capReached) return;

        uint mid = fromTick + (toTick - fromTick) / 2;
        await ReadRangeAsync(acc, seen, identity, fromTick, mid, fetchPage, fetchTick, ct).ConfigureAwait(false);
        await ReadRangeAsync(acc, seen, identity, mid + 1, toTick, fetchPage, fetchTick, ct).ConfigureAwait(false);
    }

    public async Task<string> BroadcastAsync(SignedTx signed, CancellationToken ct)
    {
        // Broadcast the signed wire bytes directly (base64), the same bytes the
        // typed client would send. This works for BOTH locally and remotely
        // (seedless) signed transactions, so RPC can relay a remote-signed tx too.
        var payload = new { encodedTransaction = Convert.ToBase64String(signed.Raw) };
        using var resp = await _http.PostAsJsonAsync("/live/v1/broadcast-transaction", payload, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return signed.Hash;
    }

    public void Dispose() { _rpc.Dispose(); _http.Dispose(); }
}
