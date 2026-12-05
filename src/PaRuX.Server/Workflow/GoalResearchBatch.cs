using PaRuX.Contracts;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server.Workflow;

/// <summary>Bounded read-only source collection. The caller must own approval for the scope.
/// Model output, page text and search results cannot expand it.</summary>
internal static class GoalResearchBatch
{
    internal const int MaximumHosts = 3;
    internal const int MaximumPages = 6;

    internal static async Task<GoalResearchBatchResult> RunAsync(GoalResearchBatchRequest? request,
        Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>> read,
        CancellationToken ct)
    {
        if (request is not { ConfirmScopedRead: true })
            throw new InvalidGoalResearchRequestException("Review the public research scope before starting.");
        return await CollectAsync(ValidateScope(request.Scope), search, read, ct).ConfigureAwait(false);
    }

    internal static Task<GoalResearchBatchResult> RunApprovedAsync(GoalResearchScopeApproval approval,
        Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>> read, CancellationToken ct) =>
        CollectAsync(ValidateScope(approval.Scope), search, read, ct);

    private static async Task<GoalResearchBatchResult> CollectAsync(GoalResearchScope scope,
        Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>> read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        int unavailable = 0;
        var queues = new List<(string Host, Queue<GoalResearchLead> Leads)>();
        foreach (string host in scope.ApprovedHosts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var leads = await GoalResearchDiscovery.SearchAsync(new(scope.SearchPhrase, host, true), search, ct).ConfigureAwait(false);
                queues.Add((host, new Queue<GoalResearchLead>(leads.Leads)));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { unavailable++; }
            catch (Exception ex) when (IsReadFailure(ex)) { unavailable++; }
        }

        int attempted = 0, unreadable = 0, duplicate = 0;
        var pages = new List<GoalResearchPage>();
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        // Alternate hosts while there are candidates; several top links from
        // one domain should not consume the whole budget before trying another.
        while (attempted < scope.MaxPages && queues.Any(queue => queue.Leads.Count != 0))
        {
            foreach (var queue in queues)
            {
                ct.ThrowIfCancellationRequested();
                if (attempted >= scope.MaxPages) break;
                if (!queue.Leads.TryDequeue(out var lead)) continue;
                attempted++;
                try
                {
                    var pageRequest = new GoalResearchPageRequest(queue.Host, lead.Url, true);
                    Uri expected = GoalResearchDiscovery.ApprovePage(pageRequest);
                    GoalResearchPage page = await read(pageRequest, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (page.Url != expected.AbsoluteUri || page.Excerpt is not { Length: > 0 and <= GoalResearchPageTransport.MaximumExcerptCharacters }
                        || string.IsNullOrWhiteSpace(page.Excerpt))
                    {
                        unreadable++;
                        continue;
                    }
                    string comparisonText = string.Join(' ', page.Excerpt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(comparisonText)));
                    if (fingerprints.Add(fingerprint)) pages.Add(page); else duplicate++;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { unreadable++; }
                catch (Exception ex) when (IsReadFailure(ex)) { unreadable++; }
            }
        }
        ct.ThrowIfCancellationRequested();
        return new GoalResearchBatchResult(pages, attempted, duplicate, unavailable, unreadable);
    }

    internal static GoalResearchScope ValidateScope(GoalResearchScope? scope)
    {
        if (scope is null || scope.ApprovedHosts is not { Count: > 0 and <= MaximumHosts }
            || scope.MaxPages is < 1 or > MaximumPages)
            throw new InvalidGoalResearchRequestException("Review the public research scope and its page limit before starting.");
        string phrase = GoalResearchDiscovery.ValidatePhrase(scope.SearchPhrase);
        // Detach from caller-owned collections before any public dispatch.
        var hosts = new List<string>(MaximumHosts);
        foreach (string value in scope.ApprovedHosts)
        {
            if (hosts.Count >= MaximumHosts || !GoalResearchDiscovery.TryNormalizeHost(value, out string host) || hosts.Contains(host))
                throw new InvalidGoalResearchRequestException("Enter distinct approved public hostnames.");
            hosts.Add(host);
        }
        if (hosts.Count == 0) throw new InvalidGoalResearchRequestException("Choose an approved public hostname.");
        return new GoalResearchScope(phrase, hosts.AsReadOnly(), scope.MaxPages);
    }

    private static bool IsReadFailure(Exception error) =>
        error is not (InternetAccessDisabledException or InvalidGoalResearchRequestException)
            && error is HttpRequestException or IOException or InvalidOperationException or InvalidDataException;
}
