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
    private const string BrowserSessionsPath = "/api/v1/web/access/sessions";
    private const int MaximumBrowserSessionResponseBytes = 48 * 1024;

    internal enum BrowserSessionSignOutOutcome { SignedOut, Stale, Unavailable }
    internal enum BrowserSessionRestrictionOutcome { Restricted, Stale, Unavailable }

    internal sealed class BrowserSessionRow(string handle, DateTime issuedUtc, DateTime lastSeenUtc,
        string? effectiveRole = null, string? restrictionRevision = null)
    {
        internal string Handle { get; } = handle;
        internal DateTime IssuedUtc { get; } = issuedUtc;
        internal DateTime LastSeenUtc { get; } = lastSeenUtc;
        internal string? EffectiveRole { get; } = effectiveRole;
        internal string? RestrictionRevision { get; } = restrictionRevision;

        internal bool CanRestrictTo(string targetRole) => IsCanonicalSessionValue(RestrictionRevision)
            && ((EffectiveRole == "operator" && targetRole is "viewer" or "blocked")
                || (EffectiveRole == "viewer" && targetRole == "blocked"));

    }

    internal sealed class BrowserSessionsOffer(ServerBootstrap bootstrap, BrowserSessionRow[] rows)
    {
        private int _claimed;
        internal string Endpoint { get; } = bootstrap.Endpoint;
        internal string Token { get; } = bootstrap.Token;
        private int ProcessId { get; } = bootstrap.ProcessId;
        private DateTime StartedUtc { get; } = bootstrap.StartedUtc;

        internal bool Matches(ServerBootstrap current) => current.ProcessId == ProcessId
            && current.StartedUtc == StartedUtc && string.Equals(current.Endpoint, Endpoint, StringComparison.Ordinal)
            && string.Equals(current.Token, Token, StringComparison.Ordinal);

        internal IReadOnlyList<BrowserSessionRow> Rows { get; } = Array.AsReadOnly((BrowserSessionRow[])rows.Clone());

        internal bool TryClaim(BrowserSessionRow row)
        {
            foreach (BrowserSessionRow offered in Rows)
            {
                if (ReferenceEquals(offered, row))
                    return Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
            }
            return false;
        }
    }

    internal async Task<BrowserSessionsOffer?> ReadBrowserSessionsAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken readToken = limit.Token;
        try
        {
            // An observation must not start or restart Core. Keep the same authenticated
            // bootstrap with the rows so a subsequent confirmation cannot acquire another token.
            ServerBootstrap? bootstrap = await PaRuXServerController.Current
                .TryGetAuthenticatedRunningAsync(readToken).ConfigureAwait(false);
            if (bootstrap is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                bootstrap.Endpoint.TrimEnd('/') + BrowserSessionsPath + "?includeRole=1");
            request.Headers.Add(PaRuXHeaders.Token, bootstrap.Token);
            using HttpResponseMessage response = await Http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, readToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;

            await response.Content.LoadIntoBufferAsync(MaximumBrowserSessionResponseBytes, readToken).ConfigureAwait(false);
            using var content = await response.Content.ReadAsStreamAsync(readToken).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(content,
                new JsonDocumentOptions { MaxDepth = 5 }, readToken).ConfigureAwait(false);
            BrowserSessionRow[]? rows = ParseBrowserSessionRows(document.RootElement);
            return rows is null ? null : new BrowserSessionsOffer(bootstrap, rows);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; } // Never surface a response body or transport details.
    }

    internal async Task<BrowserSessionSignOutOutcome> SignOutBrowserSessionAsync(
        BrowserSessionsOffer offer, BrowserSessionRow row, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!offer.TryClaim(row)) return BrowserSessionSignOutOutcome.Unavailable;
        try
        {
            ServerBootstrap? current = await PaRuXServerController.Current
                .TryGetAuthenticatedRunningAsync(ct).ConfigureAwait(false);
            if (current is null || !offer.Matches(current)) return BrowserSessionSignOutOutcome.Unavailable;
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post,
                offer.Endpoint.TrimEnd('/') + BrowserSessionsPath + "/revoke");
            request.Headers.Add(PaRuXHeaders.Token, offer.Token);
            request.Content = JsonContent.Create(new WebBrowserSessionRevocationRequest { ManagementHandle = row.Handle });
            using HttpResponseMessage response = await Http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => BrowserSessionSignOutOutcome.SignedOut,
                HttpStatusCode.NotFound => BrowserSessionSignOutOutcome.Stale,
                _ => BrowserSessionSignOutOutcome.Unavailable
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return BrowserSessionSignOutOutcome.Unavailable; }
    }

    internal async Task<BrowserSessionRestrictionOutcome> RestrictBrowserSessionAsync(
        BrowserSessionsOffer offer, BrowserSessionRow row, string targetRole, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!row.CanRestrictTo(targetRole) || !offer.TryClaim(row)) return BrowserSessionRestrictionOutcome.Unavailable;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken requestToken = limit.Token;
        try
        {
            ServerBootstrap? current = await PaRuXServerController.Current
                .TryGetAuthenticatedRunningAsync(requestToken).ConfigureAwait(false);
            if (current is null || !offer.Matches(current)) return BrowserSessionRestrictionOutcome.Unavailable;
            requestToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post,
                offer.Endpoint.TrimEnd('/') + BrowserSessionsPath + "/restrict");
            request.Headers.Add(PaRuXHeaders.Token, offer.Token);
            request.Content = JsonContent.Create(new WebBrowserSessionRestrictionRequest
            {
                ManagementHandle = row.Handle,
                ExpectedRole = row.EffectiveRole!,
                RestrictionRevision = row.RestrictionRevision!,
                TargetRole = targetRole
            });
            using HttpResponseMessage response = await Http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => BrowserSessionRestrictionOutcome.Restricted,
                HttpStatusCode.NotFound or HttpStatusCode.Conflict => BrowserSessionRestrictionOutcome.Stale,
                _ => BrowserSessionRestrictionOutcome.Unavailable
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return BrowserSessionRestrictionOutcome.Unavailable; }
    }

    internal async Task<WebAccessStatus?> RefreshWebAccessForBrowserOfferAsync(
        BrowserSessionsOffer offer, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken readToken = limit.Token;
        try
        {
            ServerBootstrap? current = await PaRuXServerController.Current
                .TryGetAuthenticatedRunningAsync(readToken).ConfigureAwait(false);
            if (current is null || !offer.Matches(current)) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, offer.Endpoint.TrimEnd('/') + "/api/v1/web/access");
            request.Headers.Add(PaRuXHeaders.Token, offer.Token);
            using HttpResponseMessage response = await Http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, readToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            await response.Content.LoadIntoBufferAsync(8192, readToken).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<WebAccessStatus>(JsonOptions, readToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    internal static BrowserSessionRow[]? ParseBrowserSessionRows(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var properties = root.EnumerateObject();
        if (!properties.MoveNext() || properties.Current.Name != "sessions") return null;
        JsonElement list = properties.Current.Value;
        if (properties.MoveNext() || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() > WebBrowserSessionInventory.MaximumSessions) return null;

        var rows = new List<BrowserSessionRow>(list.GetArrayLength());
        var handles = new HashSet<string>(StringComparer.Ordinal);
        // No distinguishable display data means the owner cannot safely select one of the rows.
        var times = new HashSet<(DateTime, DateTime)>();
        foreach (JsonElement element in list.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) return null;
            string? handle = null, role = null, revision = null;
            DateTime issued = default, lastSeen = default;
            int fields = 0;
            foreach (JsonProperty property in element.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "managementHandle" when (fields & 1) == 0 && property.Value.ValueKind == JsonValueKind.String:
                        handle = property.Value.GetString();
                        fields |= 1;
                        break;
                    case "issuedUtc" when (fields & 2) == 0 && property.Value.ValueKind == JsonValueKind.String
                                                        && property.Value.TryGetDateTime(out issued):
                        fields |= 2;
                        break;
                    case "lastSeenUtc" when (fields & 4) == 0 && property.Value.ValueKind == JsonValueKind.String
                                                           && property.Value.TryGetDateTime(out lastSeen):
                        fields |= 4;
                        break;
                    case "effectiveRole" when (fields & 8) == 0
                        && property.Value.ValueKind is JsonValueKind.Null or JsonValueKind.String:
                        role = property.Value.GetString();
                        fields |= 8;
                        break;
                    case "restrictionRevision" when (fields & 16) == 0
                        && property.Value.ValueKind is JsonValueKind.Null or JsonValueKind.String:
                        revision = property.Value.GetString();
                        fields |= 16;
                        break;
                    default:
                        return null;
                }
            }

            if ((fields & 7) != 7 || handle is null || !IsCanonicalSessionValue(handle) || !handles.Add(handle)
                || issued.Kind != DateTimeKind.Utc || lastSeen.Kind != DateTimeKind.Utc
                || issued == default || lastSeen < issued || !times.Add((issued, lastSeen))
                || role is not (null or "operator" or "viewer" or "blocked")
                || (revision is not null && (!IsCanonicalSessionValue(revision) || role is not ("operator" or "viewer"))))
                return null;
            rows.Add(new BrowserSessionRow(handle, issued, lastSeen, role, revision));
        }
        return rows.ToArray();
    }

    private static bool IsCanonicalSessionValue(string? value)
    {
        if (value is not { Length: 64 }) return false;
        foreach (char character in value)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
