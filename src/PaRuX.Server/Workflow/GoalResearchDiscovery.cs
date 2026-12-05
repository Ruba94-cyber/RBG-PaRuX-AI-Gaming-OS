using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

internal sealed class InvalidGoalResearchRequestException(string message) : InvalidOperationException(message);

/// <summary>One desktop-approved search. Returns leads only; never fetches a lead,
/// runs a model, saves a workflow or grants a worker permission.</summary>
internal static class GoalResearchDiscovery
{
    internal const int MaximumPhraseCharacters = 240;
    private const int MaxProviderResults = 12;
    private const int MaxLeads = 6;

    internal static async Task<GoalResearchDiscoveryResult> SearchAsync(GoalResearchDiscoveryRequest? request,
        Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        CancellationToken ct)
    {
        if (request is not { ConfirmPublicSearch: true })
            throw new InvalidGoalResearchRequestException("Review and confirm this public search first.");
        string phrase = ValidatePhrase(request.SearchPhrase);
        if (!TryNormalizeHost(request.ApprovedHost, out string host))
            throw new InvalidGoalResearchRequestException("Enter the approved public hostname only, without a scheme, port or path.");

        ct.ThrowIfCancellationRequested();
        // Search results from providers that ignore site: are still filtered by
        // exact host below. The private goal and local documents never enter this call.
        List<WebSearchResult> matches = await search(phrase + " site:" + host, MaxProviderResults, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var leads = new List<GoalResearchLead>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (WebSearchResult item in matches.Take(MaxProviderResults))
        {
            ct.ThrowIfCancellationRequested();
            if (!TryParseApprovedUrl(item?.Url, host, out Uri? uri) || uri is null) continue;
            string canonical = new UriBuilder(uri) { Fragment = string.Empty }.Uri.AbsoluteUri;
            if (!seen.Add(canonical)) continue;
            leads.Add(new GoalResearchLead(Bound(item.Title, 160), canonical, Bound(item.Snippet, 400)));
            if (leads.Count == MaxLeads) break;
        }
        return new GoalResearchDiscoveryResult(host, DateTimeOffset.UtcNow, leads);
    }

    internal static string ValidatePhrase(string? phrase)
    {
        if (phrase is not { Length: > 0 and <= MaximumPhraseCharacters }
            || string.IsNullOrWhiteSpace(phrase) || phrase.Any(char.IsControl) || phrase != phrase.Trim())
            throw new InvalidGoalResearchRequestException("Enter a short public search phrase without control characters or outer spaces.");
        return phrase;
    }

    internal static Uri ApprovePage(GoalResearchPageRequest? request)
    {
        if (request is not { ConfirmPageRead: true }
            || !TryNormalizeHost(request.ApprovedHost, out string host)
            || !TryParseApprovedUrl(request.Url, host, out Uri? uri) || uri is null
            || uri.Fragment.Length != 0 || !string.Equals(uri.AbsoluteUri, request.Url, StringComparison.Ordinal))
            throw new InvalidGoalResearchRequestException("Review and confirm one exact HTTPS link from the approved domain before reading it.");
        return uri;
    }

    private static bool TryParseApprovedUrl(string? url, string host, out Uri? uri)
    {
        uri = null;
        return url is { Length: > 0 and <= 2048 } && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
            && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryNormalizeHost(string? raw, out string host)
    {
        host = string.Empty;
        if (raw is not { Length: > 0 and <= 253 } || Uri.CheckHostName(raw) != UriHostNameType.Dns
            || raw.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            return false;
        string[] labels = raw.Split('.');
        if (labels.Length < 2 || labels.Any(label => label.Length is < 1 or > 63
                || label[0] == '-' || label[^1] == '-')
            || !labels[^1].All(char.IsAsciiLetter))
            return false;
        string canonical = raw.ToLowerInvariant();
        if (labels[^1].Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || labels[^1].Equals("local", StringComparison.OrdinalIgnoreCase)
            || labels[^1].Equals("internal", StringComparison.OrdinalIgnoreCase)
            || canonical == "home.arpa" || canonical.EndsWith(".home.arpa", StringComparison.Ordinal))
            return false;
        host = canonical;
        return true;
    }

    private static string Bound(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        int length = Math.Min(value.Length, max);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }
}
