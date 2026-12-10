using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

public sealed partial class RemoteAccessClient
{
    private const string ExpiredPairingsPath = "/api/v2/remote/expired-pairings";
    private const int MaximumExpiredPairingsBody = 384 * 1024;
    private static readonly JsonSerializerOptions ExpiredPairingsJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        MaxDepth = 6
    };

    internal enum ExpiredPairingOutcome { Removed, Stale, Unconfirmed }

    internal sealed class ExpiredPairingsOffer
    {
        private readonly int _processId;
        private readonly DateTime _startedUtc;
        private int _claimed;

        internal ExpiredPairingsOffer(ServerBootstrap bootstrap, CorporateExpiredPairingInventory inventory)
        {
            _processId = bootstrap.ProcessId;
            _startedUtc = bootstrap.StartedUtc;
            Endpoint = bootstrap.Endpoint;
            Token = bootstrap.Token;
            Revision = inventory.Revision;
            Rows = Array.AsReadOnly((CorporateExpiredPairing[])inventory.Pairings.Clone());
        }

        internal string Revision { get; }
        internal IReadOnlyList<CorporateExpiredPairing> Rows { get; }
        internal string Endpoint { get; }
        internal string Token { get; }

        internal bool Matches(ServerBootstrap bootstrap) => bootstrap.ProcessId == _processId
            && bootstrap.StartedUtc == _startedUtc
            && string.Equals(bootstrap.Endpoint, Endpoint, StringComparison.Ordinal)
            && string.Equals(bootstrap.Token, Token, StringComparison.Ordinal);

        internal bool TryClaim(CorporateExpiredPairing row)
        {
            foreach (var displayed in Rows)
                if (ReferenceEquals(displayed, row))
                    return Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
            return false;
        }
    }

    internal static bool CanReviewExpiredPairings(CorporateExpiredPairingInventory? inventory)
    {
        if (inventory?.Pairings is not { Length: <= CorporateExpiredPairingInventory.MaxPairings } rows ||
            !CorporateExpiredPairingInventory.IsCanonicalIdentifier(inventory.Revision))
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row is null || !CorporateExpiredPairingInventory.IsCanonicalIdentifier(row.Id) || !seen.Add(row.Id) ||
                !CorporateExpiredPairingInventory.IsReviewableName(row.Name) ||
                row.CreatedUtc == default || row.CreatedUtc.Kind != DateTimeKind.Utc)
                return false;
        return true;
    }

    internal static bool ConfirmsExpiredPairingRemoval(CorporateExpiredPairingRemovalReceipt? receipt,
        ExpiredPairingsOffer offer, CorporateExpiredPairing row) =>
        receipt is not null && string.Equals(receipt.ReviewedRevision, offer.Revision, StringComparison.Ordinal)
        && string.Equals(receipt.RemovedId, row.Id, StringComparison.Ordinal);

    internal async Task<ExpiredPairingsOffer?> ReadExpiredPairingsAsync(CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(lifetime.Token).ConfigureAwait(false);
            if (bootstrap is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') + ExpiredPairingsPath);
            request.Headers.Add(PaRuXHeaders.Token, bootstrap.Token);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lifetime.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            await response.Content.LoadIntoBufferAsync(MaximumExpiredPairingsBody, lifetime.Token).ConfigureAwait(false);
            var inventory = await response.Content.ReadFromJsonAsync<CorporateExpiredPairingInventory>(ExpiredPairingsJson, lifetime.Token).ConfigureAwait(false);
            return CanReviewExpiredPairings(inventory) ? new(bootstrap, inventory!) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    internal async Task<ExpiredPairingOutcome> RemoveExpiredPairingAsync(
        ExpiredPairingsOffer offer, CorporateExpiredPairing row, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!offer.TryClaim(row)) return ExpiredPairingOutcome.Unconfirmed;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(lifetime.Token).ConfigureAwait(false);
            if (bootstrap is null || !offer.Matches(bootstrap)) return ExpiredPairingOutcome.Unconfirmed;
            lifetime.Token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, offer.Endpoint.TrimEnd('/') + ExpiredPairingsPath + "/remove");
            request.Headers.Add(PaRuXHeaders.Token, offer.Token);
            request.Content = JsonContent.Create(new CorporateExpiredPairingRemovalRequest(offer.Revision, row.Id));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lifetime.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict) return ExpiredPairingOutcome.Stale;
            if (response.StatusCode != HttpStatusCode.OK) return ExpiredPairingOutcome.Unconfirmed;
            await response.Content.LoadIntoBufferAsync(1024, lifetime.Token).ConfigureAwait(false);
            var receipt = await response.Content.ReadFromJsonAsync<CorporateExpiredPairingRemovalReceipt>(ExpiredPairingsJson, lifetime.Token).ConfigureAwait(false);
            return ConfirmsExpiredPairingRemoval(receipt, offer, row) ? ExpiredPairingOutcome.Removed : ExpiredPairingOutcome.Unconfirmed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return ExpiredPairingOutcome.Unconfirmed; }
    }
}
