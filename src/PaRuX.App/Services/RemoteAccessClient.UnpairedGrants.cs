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
    private const string UnpairedGrantsPath = "/api/v2/roles/unpaired-grants";
    private static readonly JsonSerializerOptions UnpairedGrantJson = new(JsonSerializerDefaults.Web)
    { AllowDuplicateProperties = false, MaxDepth = 6 };

    internal enum UnpairedGrantOutcome { Blocked, Stale, Unconfirmed }

    internal sealed class UnpairedGrantReview(ServerBootstrap bootstrap, CorporateUnpairedGrantOffers offers)
    {
        internal string Endpoint { get; } = bootstrap.Endpoint;
        internal string Token { get; } = bootstrap.Token;
        private int ProcessId { get; } = bootstrap.ProcessId;
        private DateTime StartedUtc { get; } = bootstrap.StartedUtc;
        internal string RegistryRevision { get; } = offers.RegistryRevision;
        internal IReadOnlyList<CorporateUnpairedGrantOffer> Rows { get; } =
            Array.AsReadOnly((CorporateUnpairedGrantOffer[])offers.Rows.Clone());
        private int _claimed;

        internal bool Matches(ServerBootstrap current) => current.ProcessId == ProcessId && current.StartedUtc == StartedUtc
            && current.Endpoint == Endpoint && current.Token == Token;

        internal bool TryClaim(CorporateUnpairedGrantOffer selected)
        {
            foreach (var reviewed in Rows)
                if (ReferenceEquals(reviewed, selected))
                    return Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
            return false;
        }
    }

    internal async Task<UnpairedGrantReview?> ReadUnpairedGrantOffersAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken read = timeout.Token;
        try
        {
            var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(read).ConfigureAwait(false);
            if (bootstrap is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') + UnpairedGrantsPath);
            request.Headers.Add(PaRuXHeaders.Token, bootstrap.Token);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, read).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            await response.Content.LoadIntoBufferAsync(128 * 1024, read).ConfigureAwait(false);
            var offers = await response.Content.ReadFromJsonAsync<CorporateUnpairedGrantOffers>(UnpairedGrantJson, read).ConfigureAwait(false);
            return offers?.IsValid() == true ? new(bootstrap, offers) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    internal async Task<UnpairedGrantOutcome> BlockUnpairedGrantAsync(
        UnpairedGrantReview review, CorporateUnpairedGrantOffer selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!review.TryClaim(selected)) return UnpairedGrantOutcome.Unconfirmed;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken operation = timeout.Token;
        try
        {
            var current = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(operation).ConfigureAwait(false);
            if (current is null || !review.Matches(current)) return UnpairedGrantOutcome.Stale;
            operation.ThrowIfCancellationRequested();
            var approved = new CorporateUnpairedGrantBlockRequest(review.RegistryRevision, selected.RuleRevision, selected.SavedRole);
            using var request = new HttpRequestMessage(HttpMethod.Post, review.Endpoint.TrimEnd('/') + UnpairedGrantsPath + "/block");
            request.Headers.Add(PaRuXHeaders.Token, review.Token);
            request.Content = JsonContent.Create(approved);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, operation).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict) return UnpairedGrantOutcome.Stale;
            if (response.StatusCode != HttpStatusCode.OK) return UnpairedGrantOutcome.Unconfirmed;
            await response.Content.LoadIntoBufferAsync(1024, operation).ConfigureAwait(false);
            var receipt = await response.Content.ReadFromJsonAsync<CorporateUnpairedGrantBlockReceipt>(UnpairedGrantJson, operation).ConfigureAwait(false);
            return receipt?.Matches(approved) == true ? UnpairedGrantOutcome.Blocked : UnpairedGrantOutcome.Unconfirmed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return UnpairedGrantOutcome.Unconfirmed; }
    }
}
