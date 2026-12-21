using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SimpleTrendingReviewTests
{
    private static readonly DateTime Now = new(2026, 6, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://localhost:1234"),
        "fixture", 5, 6, 7, "fixture-image", "fixture-bootstrap");

    private static ModelDiscoveryCandidate Candidate(char character, long downloads = 0)
    {
        string key = new(character, 64);
        return new()
        {
            Key = key, RepoId = "fixture/model-" + character, Revision = new('f', 40),
            RepoFilePath = character + ".gguf", PinnedUrl = "pinned fixture " + character,
            DeclaredSha256 = key, DeclaredSizeBytes = 128,
            DeclaredLicense = "apache-2.0", PublicUngatedVerified = true, LastSeenUtc = Now,
            DiscoveryCohorts = ["trending"], TrendingFeedPosition = 1, TrendingFeedRevision = new('f', 40), PublisherDownloads = downloads
        };
    }

    private static GeneralChatCandidateReview Row(ModelDiscoveryCandidate c) =>
        new(new(c.Key, new(c.RepoFilePath, "fixture/" + c.RepoFilePath, 128, Now), c.RepoId,
            c.Revision, c.RepoFilePath, c.PinnedUrl, c.DeclaredSha256!), c.LastSeenUtc, c.DeclaredLicense,
            ModelLicenseMetadataStatus.Declared, c.DeclaredLicense, Now, false, false, null);

    private static (ModelDiscoveryCatalog Catalog, Dictionary<string, GeneralChatCandidateReview> Rows) Fixture()
    {
        var candidates = Enumerable.Range('a', 3).Select(x => Candidate((char)x, x)).ToList();
        return (new() { LastSuccessUtc = Now, LastBroadSuccessUtc = Now, Candidates = candidates },
            candidates.ToDictionary(c => c.Key, Row));
    }

    [Fact]
    public void A_legacy_trending_label_cannot_start_a_current_exact_review()
    {
        var (catalog, rows) = Fixture();
        foreach (var candidate in catalog.Candidates) candidate.TrendingFeedRevision = null;
        Assert.Null(SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Null(SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public async Task Other_installed_uses_exact_saved_measurements_without_treating_the_file_as_Trending()
    {
        var (catalog, rows) = Fixture();
        var candidate = catalog.Candidates[0];
        candidate.DiscoveryCohorts = ["new"];
        catalog.BroadRefreshFailed = true; // No usable Trending comparison.
        Assert.Null(SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        var options = Assert.IsType<SimpleTrendingReview>(SimpleTrendingReview.CaptureOtherInstalledOptions(
            catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.False(options.IsTrending);
        Assert.Equal(new[] { "fixture/model-a · a.gguf" }, options.Labels);
        var selected = Assert.IsType<SimpleTrendingReview>(options.Select([0]));
        Assert.False(selected.IsTrending);

        int reads = 0;
        var measured = Now.AddDays(-2);
        var summary = await selected.CompareAsync(true, () => selected.Matches(catalog, Now, rows.GetValueOrDefault),
            (requests, _) =>
            {
                reads++;
                var request = Assert.Single(requests);
                Assert.Equal(candidate.Key, request.CandidateKey);
                Assert.Equal("a.gguf", request.ManagedFileName);
                Assert.Equal(candidate.DeclaredSha256, request.ReviewedPublisherSha256);
                Assert.Equal(128L, request.ReviewedPublisherSizeBytes);
                return Task.FromResult(new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
                    [new(candidate.Key, false, 24, measured, true) { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(request) },
                     new(new string('f', 64), true, 12, measured, false)],
                    Now, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
                    CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, candidate.Key));
            }, false, default, utcNow: () => Now);
        Assert.Contains("24 tok/s", summary);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("non-trending", true)]
    [InlineData("exact-only", true)]
    [InlineData("boundary", true)]
    [InlineData("expired", false)]
    [InlineData("future", false)]
    [InlineData("unknown-cohort", false)]
    [InlineData("trending", false)]
    [InlineData("alias-sha", false)]
    [InlineData("duplicate-key", false)]
    [InlineData("unlisted", false)]
    [InlineData("ignored", false)]
    [InlineData("stale", false)]
    [InlineData("size", false)]
    [InlineData("missing-row", false)]
    [InlineData("nonstandard", false)]
    public void Other_installed_requires_a_current_exact_unambiguous_Standard_file(string condition, bool eligible)
    {
        var (catalog, rows) = Fixture();
        var candidate = catalog.Candidates[0];
        candidate.DiscoveryCohorts = ["new"];
        switch (condition)
        {
            case "exact-only": candidate.DiscoveryCohorts = []; break;
            case "boundary": candidate.LastSeenUtc = Now.AddHours(-24); break;
            case "expired": candidate.LastSeenUtc = Now.AddHours(-24).AddTicks(-1); break;
            case "future": candidate.LastSeenUtc = Now.AddTicks(1); break;
            case "unknown-cohort": candidate.DiscoveryCohorts = ["contradictory"]; break;
            case "trending": candidate.DiscoveryCohorts = ["new", "trending"]; break;
            case "alias-sha": catalog.Candidates[1].DeclaredSha256 = candidate.DeclaredSha256; break;
            case "duplicate-key": catalog.Candidates.Add(candidate); break;
            case "unlisted": candidate.PublicUngatedVerified = false; break;
            case "ignored": candidate.IgnoredUtc = Now; break;
            case "stale": candidate.Disposition = "stale"; break;
            case "size": candidate.DeclaredSizeBytes = 127; break;
            case "nonstandard": candidate.DeclaredPipelineTag = "feature-extraction"; break;
        }
        rows[candidate.Key] = Row(candidate);
        if (condition == "missing-row") rows.Remove(candidate.Key);
        Assert.Equal(eligible, SimpleTrendingReview.CaptureOtherInstalledOptions(
            catalog, Now, Peer, rows.GetValueOrDefault) is not null);
    }

    [Fact]
    public async Task Other_installed_cannot_publish_after_selection_changes_during_read()
    {
        var (catalog, rows) = Fixture();
        var candidate = catalog.Candidates[0];
        candidate.DiscoveryCohorts = ["recently_updated"];
        var options = Assert.IsType<SimpleTrendingReview>(SimpleTrendingReview.CaptureOtherInstalledOptions(
            catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Null(options.Select([]));
        Assert.Null(options.Select([0, 0]));
        var selected = Assert.IsType<SimpleTrendingReview>(options.Select([0]));
        int reads = 0;
        Task<CandidateMeasuredShortlistRead> Read(
            IReadOnlyList<CandidateUtilityComparisonRequest> requests, CancellationToken _)
        {
            reads++;
            candidate.DiscoveryCohorts = ["trending"];
            return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs",
                [], null, null, null, null));
        }
        bool IsCurrent() => selected.Matches(catalog, Now, rows.GetValueOrDefault);
        Assert.Null(await selected.CompareAsync(false, IsCurrent, Read, false, default));
        Assert.Null(await selected.CompareAsync(true, IsCurrent, Read, false, default));
        Assert.Equal(1, reads);
        Assert.False(IsCurrent());
    }

    [Theory]
    [InlineData("weights/text-draft-head.gguf")]
    [InlineData("weights/Draft/plain-name.gguf")]
    [InlineData("weights/MTP/plain-name.gguf")]
    [InlineData("weights/mmproj-model.gguf")]
    [InlineData("weights/model-Q4-00001-of-00002.gguf")]
    public void A_high_popularity_nonprimary_file_does_not_consume_a_current_trending_slot(string path)
    {
        var (catalog, rows) = Fixture();
        var unsuitable = Candidate('d', long.MaxValue);
        unsuitable.RepoFilePath = path;
        string leaf = path.Split('/')[^1];
        rows.Add(unsuitable.Key, Row(unsuitable) with
        {
            File = Row(unsuitable).File with { LocalFile = new(leaf, "fixture/" + leaf, 128, Now) }
        });
        catalog.Candidates.Add(unsuitable);
        var shortReview = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "fixture/model-c · c.gguf", "fixture/model-b · b.gguf" }, shortReview.Labels);
        var batch = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "fixture/model-c · c.gguf", "fixture/model-b · b.gguf", "fixture/model-a · a.gguf" }, batch.Labels);
    }

    [Fact]
    public async Task Simple_prefers_observed_trending_order_without_giving_it_selection_authority()
    {
        var (catalog, rows) = Fixture();
        catalog.Candidates[0].TrendingFeedPosition = 3;
        catalog.Candidates[0].PublisherDownloads = 1;
        catalog.Candidates[1].TrendingFeedPosition = 5;
        catalog.Candidates[1].PublisherDownloads = 100;
        catalog.Candidates[2].PublisherDownloads = long.MaxValue;
        catalog.Candidates[2].TrendingFeedPosition = null;
        catalog.Candidates[2].TrendingFeedRevision = null; // Legacy Trending row stays browseable, not rankable.
        var disallowed = Candidate('d');
        disallowed.TrendingFeedPosition = 1;
        disallowed.DeclaredPipelineTag = "feature-extraction";
        catalog.Candidates.Add(disallowed);
        rows.Add(disallowed.Key, Row(disallowed));

        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "fixture/model-a · a.gguf", "fixture/model-b · b.gguf" }, review.Labels);
        var batch = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "fixture/model-a · a.gguf", "fixture/model-b · b.gguf" }, batch.Labels);
        Assert.Null(batch.Select([2]));
        int reads = 0;
        var chosen = Assert.IsType<SimpleTrendingReview>(batch.Select([1, 0]));
        Assert.Contains("No winner", await chosen.CompareAsync(true, () => chosen.Matches(catalog, Now, rows.GetValueOrDefault),
            (requests, _) =>
            {
                reads++;
                Assert.Equal(new[] { "b.gguf", "a.gguf" }, requests.Select(row => row.ManagedFileName));
                return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs",
                    [], null, null, null, null));
            }, false, default));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ExplicitReadFreezesAtMostTwoExactPinsAndCannotRepeat()
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "fixture/model-c · c.gguf", "fixture/model-b · b.gguf" }, review.Labels);
        int calls = 0;
        Task<CandidateMeasuredShortlistRead> Read(IReadOnlyList<CandidateUtilityComparisonRequest> requests, CancellationToken _)
        {
            calls++;
            Assert.Equal(new[] { "c.gguf", "b.gguf" }, requests.Select(r => r.ManagedFileName));
            Assert.All(requests, r => { Assert.Equal(r.CandidateKey, r.ReviewedPublisherSha256); Assert.Equal(128L, r.ReviewedPublisherSizeBytes); });
            return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs",
                [], null, null, null, null));
        }

        Assert.Null(await review.CompareAsync(false, () => true, Read, false, default));
        Assert.Equal(0, calls);
        Assert.Contains("No winner", await review.CompareAsync(true, () => true, Read, false, default));
        Assert.Null(await review.CompareAsync(true, () => true, Read, false, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Batch_picker_offers_distinct_repositories_before_filling_with_variants()
    {
        var (catalog, rows) = Fixture();
        var leading = catalog.Candidates[0];
        leading.TrendingFeedPosition = 1;
        catalog.Candidates[1].TrendingFeedPosition = 2;
        catalog.Candidates[2].TrendingFeedPosition = 3;
        foreach (char entry in "123456")
        {
            var variant = Candidate(entry, 0);
            variant.RepoId = entry == '1' ? "FIXTURE/MODEL-A" : leading.RepoId;
            variant.TrendingFeedPosition = 1;
            catalog.Candidates.Add(variant);
            rows.Add(variant.Key, Row(variant));
        }

        var options = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "a.gguf", "b.gguf", "c.gguf", "1.gguf", "2.gguf", "3.gguf" },
            options.Labels.Select(label => label.Split(" · ")[1]));
        var selected = Assert.IsType<SimpleTrendingReview>(options.Select([2, 4]));
        Assert.Equal(new[] { "fixture/model-c · c.gguf", "fixture/model-a · 2.gguf" }, selected.Labels);
        Assert.True(selected.Matches(catalog, Now, rows.GetValueOrDefault));

        var defaultReview = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "fixture/model-a · a.gguf", "FIXTURE/MODEL-A · 1.gguf" }, defaultReview.Labels);
    }

    [Fact]
    public async Task Batch_options_admit_only_selected_files_and_keep_the_requested_order()
    {
        var (catalog, rows) = Fixture();
        foreach (char entry in "def")
        {
            var candidate = Candidate(entry, entry);
            catalog.Candidates.Add(candidate);
            rows.Add(candidate.Key, Row(candidate));
        }
        var extra = Candidate('0', 0);
        catalog.Candidates.Add(extra);
        rows.Add(extra.Key, Row(extra));

        var options = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        Assert.Equal(new[] { "f", "e", "d", "c", "b", "a" }.Select(c => $"fixture/model-{c} · {c}.gguf"),
            options.Labels);
        Assert.Null(options.Select([5, 5]));
        Assert.Null(options.Select([0, 1, 5]));
        Assert.Null(options.Select([6]));
        int reads = 0;
        Task<CandidateMeasuredShortlistRead> Read(IReadOnlyList<CandidateUtilityComparisonRequest> requests, CancellationToken _)
        {
            reads++;
            Assert.Equal(new[] { "a.gguf", "d.gguf" }, requests.Select(row => row.ManagedFileName));
            Assert.All(requests, row => Assert.Equal(row.CandidateKey, row.ReviewedPublisherSha256));
            return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs",
                [], null, null, null, null));
        }

        Assert.Null(await options.CompareAsync(true, () => true, Read, false, default));
        Assert.Equal(0, reads);
        var selected = Assert.IsType<SimpleTrendingReview>(options.Select([5, 2]));
        bool Owns() => selected.Matches(catalog, Now, rows.GetValueOrDefault);
        catalog.Candidates.Single(c => c.Key == new string('f', 64)).IgnoredUtc = Now;
        Assert.Contains("No winner", await selected.CompareAsync(true, Owns, Read, false, default));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("ambiguous-before", 0)]
    [InlineData("pin-before", 0)]
    [InlineData("ambiguous-during", 1)]
    [InlineData("pin-during", 1)]
    public async Task Previously_offered_third_file_cannot_rebind_to_ambiguous_or_replaced_evidence(
        string scenario, int expectedReads)
    {
        var (catalog, rows) = Fixture();
        var offered = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.CaptureBatchOptions(catalog, Now, Peer, rows.GetValueOrDefault));
        var selected = Assert.IsType<SimpleTrendingReview>(offered.Select([2]));
        ModelDiscoveryCandidate target = catalog.Candidates.Single(row => row.Key == selected.ReviewedAt(0)!.File.CandidateKey);
        void Change()
        {
            if (scenario.StartsWith("ambiguous", StringComparison.Ordinal)) catalog.Candidates.Add(target);
            else target.DeclaredSha256 = new('d', 64);
        }
        if (expectedReads == 0) Change();
        int reads = 0;
        var response = await selected.CompareAsync(true, () => selected.Matches(catalog, Now, rows.GetValueOrDefault),
            (_, _) =>
            {
                reads++;
                Change();
                return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs",
                    [], null, null, null, null));
            }, italian: false, default);
        Assert.Null(response);
        Assert.Equal(expectedReads, reads);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("not-trending")]
    [InlineData("private")]
    [InlineData("licence")]
    [InlineData("duplicate")]
    public void IneligibleCatalogueDoesNotOfferReview(string change)
    {
        var (catalog, rows) = Fixture();
        switch (change)
        {
            case "failed": catalog.BroadRefreshFailed = true; break;
            case "missing": catalog.LastBroadSuccessUtc = null; break;
            case "expired": catalog.LastBroadSuccessUtc = Now.AddDays(-2); break;
            case "not-trending": foreach (var c in catalog.Candidates) c.DiscoveryCohorts.Clear(); break;
            case "private": foreach (var c in catalog.Candidates) c.PublicUngatedVerified = false; break;
            case "licence": foreach (var c in catalog.Candidates) c.DeclaredLicense = "unknown"; break;
            case "duplicate": catalog.Candidates.AddRange(catalog.Candidates.ToArray()); break;
        }
        Assert.Null(SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedReviewSuppressesDispatchOrLateResult(bool duringRead)
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        bool Owns() => review.Matches(catalog, Now, rows.GetValueOrDefault);
        void Change() => rows[catalog.Candidates[2].Key] = rows[catalog.Candidates[2].Key] with
        {
            File = rows[catalog.Candidates[2].Key].File with { LocalFile = new("c.gguf", "other", 128, Now.AddSeconds(1)) }
        };
        int calls = 0;
        if (!duringRead) Change();
        Assert.Null(await review.CompareAsync(true, Owns, (_, _) =>
        {
            calls++;
            Change();
            return Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs", [], null, null, null, null));
        }, false, default));
        Assert.Equal(duringRead ? 1 : 0, calls);
    }

    [Theory]
    [InlineData("comparison_environment_not_exact", "comparison conditions do not match", false)]
    [InlineData("measurement_time_inconsistent", "inconsistent with the local clock", false)]
    [InlineData("comparison_environment_not_exact", "condizioni del confronto", true)]
    [InlineData("measurement_time_inconsistent", "orari delle misurazioni", true)]
    public async Task ExactEmptyNoWinnerExplainsUnavailableComparisonEvidence(string reason, string expected, bool italian)
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        string? message = await review.CompareAsync(true, () => true, (_, _) =>
            Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", reason, [], null, null, null, null)),
            italian, default, _ => throw new InvalidOperationException("No review allowed"));
        Assert.StartsWith(italian ? "Nessun vincitore." : "No winner.", message);
        Assert.Contains(expected, message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Current_scope_can_explain_environment_refusal_but_a_retired_review_cannot(bool retired, bool italian)
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        bool current = true;
        string? summary = await review.CompareAsync(true, () => current, async (requests, token) =>
        {
            Assert.NotEmpty(requests);
            Assert.All(requests, request => Assert.NotNull(request.ReviewedPublisherSha256));
            await Task.Yield();
            current = !retired;
            return new("NoWinner", "comparison_environment_not_exact", [], null, null, null, null)
            { EnvironmentDiagnostic = "runtime_dependencies_changed" };
        }, italian, default, _ => throw new InvalidOperationException("No review allowed"), requireAdmittedResult: true);
        if (retired) Assert.Null(summary);
        else
        {
            Assert.Contains(italian ? "file verificati del runtime" : "verified text runtime files differ", summary);
            Assert.DoesNotContain("tok/s", summary);
        }
    }

    [Theory]
    [InlineData("nonempty")]
    [InlineData("review key")]
    [InlineData("time receipt")]
    [InlineData("positive disposition")]
    public async Task ContradictoryNoWinnerDoesNotShowRowsOrGrantAuthority(string malformed)
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        var receipt = new CandidateMeasuredShortlistRead(
            malformed == "positive disposition" ? "ReviewOnly" : "NoWinner", "comparison_environment_not_exact",
            malformed == "nonempty" ? [new(catalog.Candidates[0].Key, true, 5, Now.AddSeconds(-1), false)] : [],
            malformed == "time receipt" ? Now : null, null, null,
            malformed == "review key" ? catalog.Candidates[0].Key : null);
        string? message = await review.CompareAsync(true, () => true, (_, _) => Task.FromResult(receipt),
            false, default, _ => throw new InvalidOperationException("No review allowed"));
        Assert.StartsWith("Comparison unavailable", message);
        Assert.DoesNotContain("No winner", message);
        Assert.DoesNotContain("5 tok/s", message);
    }

    [Fact]
    public async Task StaleReadIsNotPresentedAsNoWinner()
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        string? message = await review.CompareAsync(true, () => true, (_, _) =>
            Task.FromResult(new CandidateMeasuredShortlistRead("NoWinner", "trending_cohort_changed", [], null, null, null, null)),
            false, default);
        Assert.StartsWith("Comparison unavailable", message);
        Assert.DoesNotContain("No winner", message);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotCurrentTrendingCohortIsAlwaysUnconfirmed(bool contradictory)
    {
        var (catalog, rows) = Fixture();
        var review = Assert.IsType<SimpleTrendingReview>(
            SimpleTrendingReview.Capture(catalog, Now, Peer, rows.GetValueOrDefault));
        string key = catalog.Candidates[0].Key;
        var receipt = new CandidateMeasuredShortlistRead(
            contradictory ? "ReviewOnly" : "NoWinner", "not_current_trending_cohort",
            contradictory ? [new(key, true, 5, Now.AddSeconds(-1), false)] : [],
            contradictory ? Now : null, null, null, contradictory ? key : null);
        string? message = await review.CompareAsync(true, () => true, (_, _) => Task.FromResult(receipt),
            false, default, _ => throw new InvalidOperationException("No review allowed"));
        Assert.Equal("Comparison unavailable: evidence changed or could no longer be verified.", message);
    }

}
