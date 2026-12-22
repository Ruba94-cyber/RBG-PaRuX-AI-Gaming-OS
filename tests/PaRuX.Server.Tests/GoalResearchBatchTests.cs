using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchBatchTests
{
    [Theory]
    [InlineData(true, "library.local", 2)]
    [InlineData(true, "ONE.example.com", 2)]
    [InlineData(false, "second.example.com", 2)]
    [InlineData(true, "second.example.com", 7)]
    public async Task Invalid_scope_or_missing_confirmation_never_partially_searches(bool approved, string nextHost, int limit)
    {
        int searches = 0;
        var scope = new GoalResearchScope("report design trends", ["one.example.com", nextHost], limit);
        await Assert.ThrowsAsync<InvalidGoalResearchRequestException>(() =>
            GoalResearchBatch.RunAsync(new(scope, approved), (_, _, _) =>
            {
                searches++; return Task.FromResult(new List<WebSearchResult>());
            }, ReadFixture, default));
        Assert.Equal(0, searches);
    }

    [Fact]
    public async Task One_approval_reads_distinct_candidates_across_hosts_without_a_callback_for_further_approval()
    {
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 3);
        List<string> requests = [];
        GoalResearchBatchResult report = await GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
        {
            string host = phrase.Split("site:")[1];
            Assert.Equal("report design trends site:" + host, phrase);
            return Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = "https://not-approved.example.com/story" },
                new() { Url = $"https://{host}/first" },
                new() { Url = $"https://{host}/second" }
            });
        }, (page, _) =>
        {
            Assert.True(page.ConfirmPageRead);
            requests.Add(page.Url);
            return Task.FromResult(new GoalResearchPage(page.Url, "Fixture", page.Url.EndsWith("/first")
                ? "The same reported event." : "A different observation.", false, DateTimeOffset.UtcNow));
        }, default);

        Assert.Equal(new[]
        {
            "https://one.example.com/first", "https://second.example.com/first", "https://one.example.com/second"
        }.AsEnumerable(), requests);
        Assert.Equal(3, report.AttemptedPages);
        Assert.Equal(2, report.Pages.Count);
        Assert.Equal(1, report.DuplicateExcerpts);
    }

    [Fact]
    public async Task Cancellation_stops_the_batch_without_reading_further_pages()
    {
        using var stop = new CancellationTokenSource();
        var scope = new GoalResearchScope("report design trends", ["one.example.com"], 4);
        int reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GoalResearchBatch.RunAsync(new(scope, true),
            (_, _, _) => Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = "https://one.example.com/first" }, new() { Url = "https://one.example.com/second" }
            }), (page, ct) =>
            {
                reads++;
                stop.Cancel();
                return ReadFixture(page, ct);
            }, stop.Token));
        Assert.Equal(1, reads);
    }

    private const string Report = "The museum tested dimensional printing with archival objects under a revised " +
        "preservation standard. The conservation team used lightweight replica supports to display damaged artifacts " +
        "without glue. Independent assessors checked surface marks and collected weight measurements for every mount " +
        "before recording results in their laboratory notes and placing the originals back into storage.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Syndicated_copy_from_a_different_host_is_not_added_as_another_excerpt(bool shorterFirst)
    {
        string syndicated = "Press archive syndicated report. " + Report.ToUpperInvariant().Replace('.', '!') +
            " The publisher adds a longer description of their archives and supporting organizations.";
        var result = shorterFirst ? await CollectPair(Report, syndicated) : await CollectPair(syndicated, Report);
        Assert.Equal(2, result.AttemptedPages);
        Assert.Equal(1, result.DuplicateExcerpts);
        Assert.Equal(0, result.UnreadablePages);
        Assert.Equal(shorterFirst ? Report : syndicated, Assert.Single(result.Pages).Excerpt);
    }

    [Theory]
    [InlineData("2026-11-26", "2026-10-01", "second.example.com")]
    [InlineData("2026-10-01", "2026-11-26", "one.example.com")]
    [InlineData(null, "2026-10-01", "second.example.com")]
    [InlineData("2026-10-01", "2026-12-31", "one.example.com")]
    [InlineData("2026-10-04", "2026-10-04", "one.example.com")]
    public async Task Syndicated_observations_keep_the_earliest_valid_declared_source(
        string? firstDate, string? secondDate, string expectedHost)
    {
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 2);
        var fetched = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        GoalResearchBatchResult report = await GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
            Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = $"https://{phrase.Split("site:")[1]}/story" }
            }), (request, _) =>
        {
            bool first = request.ApprovedHost == "one.example.com";
            string? date = first ? firstDate : secondDate;
            string excerpt = first ? Report : "Reprinted report. " + Report.ToUpperInvariant();
            return Task.FromResult(new GoalResearchPage(request.Url, request.ApprovedHost, excerpt, false, fetched,
                date == null ? null : new GoalResearchDeclaredPublication(date, "date")));
        }, default);

        Assert.Equal(1, report.DuplicateExcerpts);
        GoalResearchPage representative = Assert.Single(report.Pages);
        Assert.Equal($"https://{expectedHost}/story", representative.Url);
        Assert.Equal(expectedHost, representative.Title);
        Assert.Equal(expectedHost == "one.example.com" ? firstDate : secondDate,
            representative.DeclaredPublication!.Value);
        Assert.Equal(expectedHost == "one.example.com" ? Report : "Reprinted report. " + Report.ToUpperInvariant(),
            representative.Excerpt);
    }

    [Fact]
    public async Task Short_canonically_equivalent_copies_are_counted_once_without_rewriting_the_evidence()
    {
        const string first = "Café fixtures improved visibility in the field trial.";
        // The second host uses decomposed text, different casing and wrapping.
        const string second = "CAFE\u0301 FIXTURES IMPROVED\nVISIBILITY IN THE FIELD TRIAL.";
        var result = await CollectPair(first, second);
        Assert.Equal(1, result.DuplicateExcerpts);
        Assert.Equal(first, Assert.Single(result.Pages).Excerpt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Short_quote_typography_reprint_does_not_make_an_older_observation_recent(bool olderFirst)
    {
        const string older = "The trial’s “stable growth” claim was measured at −3%.";
        const string later = "The trial's \"stable growth\" claim was measured at −3%.";
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 2);
        var fetched = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var result = await GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
            Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = $"https://{phrase.Split("site:")[1]}/story" }
            }), (request, _) =>
        {
            bool old = (request.ApprovedHost == "one.example.com") == olderFirst;
            return Task.FromResult(new GoalResearchPage(request.Url, request.ApprovedHost, old ? older : later, false, fetched,
                new GoalResearchDeclaredPublication(old ? "2026-10-01" : "2026-11-26", "date")));
        }, default);

        Assert.Equal(1, result.DuplicateExcerpts);
        var kept = Assert.Single(result.Pages);
        Assert.Equal(older, kept.Excerpt);
        Assert.Equal(olderFirst ? "https://one.example.com/story" : "https://second.example.com/story", kept.Url);
        Assert.Equal("2026-10-01", kept.DeclaredPublication!.Value);
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
            throw new InvalidOperationException("No fresh evidence; no model may be called."));
        var draft = await pipeline.RunAsync(new GoalResearchDraftRecipe(1, "Local fixture task", 1),
            result, fetched.AddMinutes(1), default);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, draft.Outcome);
    }

    [Theory]
    [InlineData("−3%", "+3%", false)]
    [InlineData("+3%", "−3%", false)]
    [InlineData("3%", "4%", false)]
    [InlineData("+3% then −2% then +3%", "+3% then −2% then −2%", false)]
    [InlineData("−3% and −3%", "- 3 % and - 3 %", true)]
    [InlineData("1,200%", "1.200%", false)]
    [InlineData("approximately stable", "+3%", false)]
    [InlineData("−3%", "- 3 %", true)]
    [InlineData("+3%", "+3%", true)]
    public async Task Long_syndication_heuristic_never_suppresses_distinct_numeric_observations(
        string oldValue, string newValue, bool duplicate)
    {
        string oldReport = Report + " The later measurement for the same cohort was " + oldValue + ".";
        string newReport = "An archived report is quoted here. " + Report
            + " The later measurement for the same cohort was " + newValue + ".";
        var fetched = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 2);
        var collected = await GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
            Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = $"https://{phrase.Split("site:")[1]}/story" }
            }), (request, _) =>
        {
            bool old = request.ApprovedHost == "one.example.com";
            return Task.FromResult(new GoalResearchPage(request.Url, request.ApprovedHost,
                old ? oldReport : newReport, false, fetched,
                new GoalResearchDeclaredPublication(old ? "2026-10-01" : "2026-11-26", "date")));
        }, default);

        Assert.Equal(duplicate ? 1 : 0, collected.DuplicateExcerpts);
        Assert.Equal(duplicate ? 1 : 2, collected.Pages.Count);
        Assert.Equal(oldReport, collected.Pages[0].Excerpt);
        Assert.Equal("2026-10-01", collected.Pages[0].DeclaredPublication!.Value);
        if (!duplicate)
        {
            Assert.Equal("https://second.example.com/story", collected.Pages[1].Url);
            Assert.Equal(newReport, collected.Pages[1].Excerpt);
            Assert.Equal("2026-11-26", collected.Pages[1].DeclaredPublication!.Value);
        }

        int extractionCalls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, prompt, _) =>
        {
            extractionCalls++;
            Assert.Equal(GoalResearchStage.ExtractEvidence, stage);
            using JsonDocument document = JsonDocument.Parse(prompt);
            string[] passages = document.RootElement.GetProperty("passages").EnumerateArray()
                .Select(item => item.GetProperty("text").GetString()!).ToArray();
            Assert.Contains("The later measurement for the same cohort was " + newValue + ".", passages);
            Assert.DoesNotContain("The later measurement for the same cohort was " + oldValue + ".", passages);
            Assert.DoesNotContain("The museum tested dimensional printing with archival objects under a revised preservation standard.", passages);
            return Task.FromResult<GoalResearchStageOutput?>(null);
        });
        var observed = await pipeline.RunAsync(new GoalResearchDraftRecipe(1, "Local fixture task", 1),
            collected, fetched.AddMinutes(1), default);
        Assert.Equal(duplicate ? GoalResearchDraftOutcome.NoEvidence : GoalResearchDraftOutcome.ModelUnavailable, observed.Outcome);
        Assert.Equal(duplicate ? 0 : 1, extractionCalls);
    }

    [Theory]
    [InlineData("The printed frame met the reviewed acceptance standard.", "The printed frame did not meet the reviewed acceptance standard.", false, false)]
    [InlineData("The printed frame never held the full weight in testing.", "The printed frame held the full weight in testing.", true, false)]
    [InlineData("Il telaio ha superato la prova locale.", "Il telaio non ha superato la prova locale.", false, false)]
    [InlineData("Il telaio non ha mai superato la prova locale.", "Il telaio ha superato la prova locale.", true, false)]
    [InlineData("The local group did not approve the frame but accepted the mount.", "The local group did approve the frame but did not accept the mount.", false, false)]
    [InlineData("The printed frame did not meet the reviewed acceptance standard.", "The printed frame did not meet the reviewed acceptance standard!", true, true)]
    [InlineData("The printed frame met the reviewed acceptance standard.", "The printed frame didn’t meet the reviewed acceptance standard.", false, false)]
    [InlineData("The printed frame didn't meet the reviewed acceptance standard.", "The printed frame met the reviewed acceptance standard.", true, false)]
    [InlineData("The printed frame didn’t meet the reviewed acceptance standard.", "The printed frame didn't meet the reviewed acceptance standard!", true, true)]
    public async Task Fuzzy_reprints_preserve_changed_explicit_negation_and_exact_recent_evidence(
        string olderClaim, string recentClaim, bool recentFirst, bool duplicate)
    {
        string olderExcerpt = Report + " " + olderClaim;
        string recentExcerpt = "Another publisher presents the findings. " + Report.ToUpperInvariant() + " " + recentClaim;
        var fetched = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 2);
        int reads = 0;
        var collected = await GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
            Task.FromResult(new List<WebSearchResult> { new() { Url = $"https://{phrase.Split("site:")[1]}/story" } }),
            (request, _) =>
            {
                reads++;
                bool recent = (request.ApprovedHost == "one.example.com") == recentFirst;
                return Task.FromResult(new GoalResearchPage(request.Url, "Fixture", recent ? recentExcerpt : olderExcerpt,
                    false, fetched, new GoalResearchDeclaredPublication(recent ? "2026-11-26" : "2026-10-01", "date")));
            }, default);
        Assert.Equal(2, reads);
        int calls = 0;
        int sourceIndex = recentFirst ? 1 : 2;
        var result = await new GoalResearchDraftPipeline((stage, _, _, prompt, _) =>
        {
            calls++;
            Assert.False(duplicate);
            if (stage == GoalResearchStage.ExtractEvidence)
            {
                using var json = JsonDocument.Parse(prompt);
                var passages = json.RootElement.GetProperty("passages").EnumerateArray().ToArray();
                var claim = Assert.Single(passages.Where(row => row.GetProperty("text").GetString() == recentClaim));
                Assert.Equal(sourceIndex, claim.GetProperty("page").GetInt32());
                Assert.All(passages, row => Assert.Equal(sourceIndex, row.GetProperty("page").GetInt32()));
                return Task.FromResult<GoalResearchStageOutput?>(new(
                    "[" + claim.GetProperty("id").GetInt32() + "]", "evidence.gguf", "fast", false, "text-vulkan"));
            }

            Assert.Equal(GoalResearchStage.SynthesizeDraft, stage);
            return Task.FromResult<GoalResearchStageOutput?>(new(
                """[{"idea":"Review the design with a sample.","uncertainty":"The report does not measure popularity.","evidence":[1]}]""",
                "draft.gguf", "reasoning", false, "text-vulkan"));
        }).RunAsync(new GoalResearchDraftRecipe(1, "Local fixture task", 1), collected, fetched.AddMinutes(1), default);
        Assert.Equal(duplicate ? GoalResearchDraftOutcome.NoEvidence : GoalResearchDraftOutcome.Ready, result.Outcome);
        Assert.Equal(duplicate ? 0 : 2, calls);
        Assert.Equal(duplicate ? 1 : 0, collected.DuplicateExcerpts);
        Assert.Equal(duplicate ? 1 : 2, collected.Pages.Count);
        if (duplicate) Assert.Equal(olderExcerpt, Assert.Single(collected.Pages).Excerpt);
        if (!duplicate) Assert.Equal(new GoalResearchDraftQuote(sourceIndex, recentClaim), Assert.Single(result.Draft!.Evidence));
    }

    [Fact]
    public async Task Canonical_comparison_does_not_strip_accents_or_punctuation_from_distinct_sources()
    {
        var accents = await CollectPair("The Café trial was successful.", "The Cafe trial was successful.");
        Assert.Equal(0, accents.DuplicateExcerpts);
        var punctuation = await CollectPair("The field trial was successful.", "The field trial was successful?");
        Assert.Equal(0, punctuation.DuplicateExcerpts);
        var signs = await CollectPair("The trial’s “stable growth” claim was measured at −3%.",
            "The trial's \"stable growth\" claim was measured at +3%.");
        Assert.Equal(0, signs.DuplicateExcerpts);
    }

    [Fact]
    public async Task Independent_detail_with_a_short_shared_quote_remains_in_the_collection()
    {
        var result = await CollectPair(Report, "The conservation team used lightweight replica supports to display " +
            "damaged artifacts without glue. Separately, a regional university trial recorded the opposite effect " +
            "for heavy replicas. Their survey measured the response of print operators across twelve distinct studios " +
            "and listed environmental differences in the appendix.");
        Assert.Equal(0, result.DuplicateExcerpts);
        Assert.Equal(2, result.Pages.Count);
    }

    [Fact]
    public async Task Low_information_repeated_boilerplate_does_not_turn_different_excerpts_into_copies()
    {
        string footer = string.Concat(Enumerable.Repeat(" Read the report and contact the editor for corrections.", 40));
        var result = await CollectPair("The publisher found more accessible designs." + footer,
            "The laboratory reported stress fractures in all tested prints." + footer);
        Assert.Equal(0, result.DuplicateExcerpts);
        Assert.Equal(2, result.Pages.Count);
    }

    private static Task<GoalResearchBatchResult> CollectPair(string first, string second)
    {
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 2);
        return GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
            Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = $"https://{phrase.Split("site:")[1]}/story" }
            }), (page, _) =>
                Task.FromResult(new GoalResearchPage(page.Url, "Fixture",
                    page.ApprovedHost == "one.example.com" ? first : second, false, DateTimeOffset.UtcNow)), default);
    }

    private static Task<GoalResearchPage> ReadFixture(GoalResearchPageRequest page, CancellationToken ct) =>
        Task.FromResult(new GoalResearchPage(page.Url, "Fixture", "The page described one release.", false, DateTimeOffset.UtcNow));
}
