using PaRuX.Contracts;
using System.Text;
using System.Text.RegularExpressions;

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
        var excerpts = new List<ExcerptComparison>();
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
                    var comparison = ExcerptComparison.Create(page.Excerpt);
                    int matching = excerpts.FindIndex(previous => comparison.LooksCopiedFrom(previous));
                    if (matching >= 0)
                    {
                        duplicate++;
                        // Keep the earlier dated observation itself, never a later repost
                        // labeled with another page's date. The first excerpt stays the
                        // duplicate anchor so later replacements do not create fuzzy chains.
                        DateTimeOffset? observed = GoalResearchPublicationMetadata.LowerBoundUtc(page);
                        DateTimeOffset? retained = GoalResearchPublicationMetadata.LowerBoundUtc(pages[matching]);
                        if (observed is { } dated && (retained is null || dated < retained.Value))
                            pages[matching] = page;
                    }
                    else
                    {
                        excerpts.Add(comparison);
                        pages.Add(page);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { unreadable++; }
                catch (Exception ex) when (IsReadFailure(ex)) { unreadable++; }
            }
        }
        ct.ThrowIfCancellationRequested();
        return new GoalResearchBatchResult(pages, attempted, duplicate, unavailable, unreadable);
    }

    // This is a conservative suppression rule, not evidence that the excerpts
    // left over are independent. Compare only bounded text already fetched.
    private sealed record ExcerptComparison(string Text, HashSet<string> Sequences,
        IReadOnlyList<string> NumericObservations, IReadOnlyList<string> NegationContexts)
    {
        private const int WordsPerSequence = 5;
        private const int MinimumDistinctSequences = 24;
        private static readonly Regex NumericToken = new(
            @"(?:[+−\-] ?)?\p{Nd}+(?:[.,]\p{Nd}+)*(?: ?[%‰])?",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        internal static ExcerptComparison Create(string excerpt)
        {
            string comparisonText = string.Join(' ', excerpt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            // Canonical composition is comparison-only. Keep the chosen publisher's
            // original characters and timestamp on the returned evidence.
            try { comparisonText = comparisonText.Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { /* Unexpected ill-formed UTF-16: keep the original comparison text. */ }
            // A reprint may only swap quote styling. This also applies when the
            // excerpt is too short to admit the longer word-sequence comparison.
            // Keep quote boundaries and other punctuation, especially numeric signs.
            comparisonText = comparisonText.Replace('\u2018', '\'').Replace('\u2019', '\'')
                .Replace('\u201c', '"').Replace('\u201d', '"');
            var words = new List<string>();
            var word = new StringBuilder();
            var contractedNegationSlots = new HashSet<int>();
            int offset = 0;
            foreach (Rune rune in comparisonText.EnumerateRunes())
            {
                offset += rune.Utf16SequenceLength;
                if (Rune.IsLetterOrDigit(rune))
                    word.Append(Rune.ToLowerInvariant(rune).ToString());
                else if (word.Length > 0)
                {
                    // Anchor explicit n't without changing the existing word
                    // shingles. Apostrophe styling was normalized above.
                    if (rune.Value == 0x27 && word[^1] == 'n' && offset < comparisonText.Length
                        && comparisonText[offset] is ('t' or 'T')
                        && (!Rune.TryGetRuneAt(comparisonText, offset + 1, out Rune following) || !Rune.IsLetterOrDigit(following)))
                        contractedNegationSlots.Add(words.Count);
                    words.Add(word.ToString());
                    word.Clear();
                }
            }
            if (word.Length > 0) words.Add(word.ToString());
            var sequences = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i + WordsPerSequence <= words.Count; i++)
                sequences.Add(string.Join(" ", words.GetRange(i, WordsPerSequence)));
            // Word shingles are deliberately insensitive to presentation punctuation; that
            // also erases the sign of a measurement. Retain separately ordered numeric literals.
            // Treat typographic minus and spacing as equivalent, but never reinterpret locale,
            // strip signs or infer that different observations come from independent sources.
            string[] numbers = NumericToken.Matches(comparisonText).Select(match =>
                match.Value.Replace("−", "-", StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal))
                .ToArray();
            var negations = new List<string>();
            for (int i = 0; i < words.Count; i++)
            {
                if (!contractedNegationSlots.Contains(i) && words[i] is not ("not" or "never" or "non" or "mai"))
                    continue;
                int start = Math.Max(0, i - 2);
                int end = Math.Min(words.Count, i + 3);
                // Include the marker's relative slot: moving the same word within
                // the same short span can attach it to a different assertion.
                negations.Add((i - start).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ":" + string.Join(" ", words.GetRange(start, end - start)));
            }
            return new(comparisonText, sequences, numbers, negations);
        }

        internal bool LooksCopiedFrom(ExcerptComparison other)
        {
            if (string.Equals(Text, other.Text, StringComparison.OrdinalIgnoreCase)) return true;
            // Even overwhelming shared prose cannot make contradictory or additional
            // numeric observations redundant. Both exact pages retain their own dates.
            if (!NumericObservations.SequenceEqual(other.NumericObservations, StringComparer.Ordinal)
                || !NegationContexts.SequenceEqual(other.NegationContexts, StringComparer.Ordinal)) return false;
            // Deliberately only explicit tokens in bounded lexical contexts, not
            // a claim of contradiction or independent corroboration.

            var (shorter, longer) = Sequences.Count <= other.Sequences.Count
                ? (Sequences, other.Sequences)
                : (other.Sequences, Sequences);
            if (shorter.Count < MinimumDistinctSequences) return false;

            // At least 80% of the smaller set must appear verbatim, allowing
            // different headlines, attributions, or an excerpt boundary.
            return shorter.Count(longer.Contains) * 5 >= shorter.Count * 4;
        }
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
