using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelCandidatePagingTests
{
    [Fact]
    public void Every_active_candidate_is_reachable_without_a_filter_and_pages_are_bounded()
    {
        ModelDiscoveryCandidate[] rows = Rows(111);
        var paging = new ModelCandidatePaging();
        var first = paging.Build(rows.Reverse(), "", ModelCohortFilter.All);
        paging.Move(1);
        var second = paging.Build(rows.Reverse(), "", ModelCohortFilter.All);
        paging.Move(1);
        var third = paging.Build(rows.Reverse(), "", ModelCohortFilter.All);

        Assert.Equal((1, 50, false, true), (first.First, first.Last, first.CanGoBack, first.CanGoNext));
        Assert.Equal((51, 100, true, true), (second.First, second.Last, second.CanGoBack, second.CanGoNext));
        Assert.Equal((101, 111, true, false), (third.First, third.Last, third.CanGoBack, third.CanGoNext));
        Assert.Equal(rows, first.Items.Concat(second.Items).Concat(third.Items));
        paging.Move(-1);
        Assert.Equal(second.Items, paging.Build(rows, "", ModelCohortFilter.All).Items);
    }

    [Fact]
    public void Refresh_clamps_latest_page_and_cohort_or_effective_text_change_resets_to_first()
    {
        var paging = new ModelCandidatePaging();
        ModelDiscoveryCandidate[] rows = Rows(112);
        foreach (var row in rows) row.DiscoveryCohorts = ["trending"];
        rows[1].Disposition = "ignored";
        rows[3].DiscoveryCohorts = ["recently_updated"];
        Assert.Equal(111, paging.Build(rows, "GGUF", ModelCohortFilter.All).MatchingCount);
        paging.Move(1);
        paging.Move(1);
        Assert.Equal(101, paging.Build(rows, " gguf ", ModelCohortFilter.All).First);
        var clamped = paging.Build(rows[..61], "gguf", ModelCohortFilter.All);
        Assert.Equal((51, 60), (clamped.First, clamped.Last));

        var trending = paging.Build(rows, "gguf", ModelCohortFilter.Trending);
        Assert.Equal(1, trending.First);
        Assert.Equal(110, trending.MatchingCount);
        Assert.Equal(111, trending.AllActive.Length); // Pending notices are not filtered/paged.
        Assert.All(trending.Items, row => Assert.Contains("trending", row.DiscoveryCohorts));
        paging.Move(1);
        Assert.Equal(51, paging.Build(rows, "GGUF", ModelCohortFilter.Trending).First);
        Assert.Equal(1, paging.Build(rows, "catalog", ModelCohortFilter.Trending).First);
        var empty = paging.Build(rows, "no match", ModelCohortFilter.Trending);
        Assert.Equal((0, 0, false, false), (empty.First, empty.Last, empty.CanGoBack, empty.CanGoNext));
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("legacy-rank", false)]
    [InlineData("wrong-revision", false)]
    [InlineData("expired", false)]
    [InlineData("failed", false)]
    [InlineData("exact-only", false)]
    [InlineData("display-stale", false)]
    public void Trending_pages_use_only_current_publisher_positions(string scenario, bool ranked)
    {
        var rows = Rows(54);
        DateTime observed = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        foreach (var row in rows)
        {
            row.DiscoveryCohorts = ["trending"];
            row.LastSeenUtc = observed;
            row.Revision = new('a', 40);
            row.TrendingFeedRevision = scenario switch
            {
                "legacy-rank" => null,
                "wrong-revision" => new string('b', 40),
                _ => row.Revision
            };
        }
        rows[52].TrendingFeedPosition = 1;
        rows[53].TrendingFeedPosition = 2;
        rows[51].TrendingFeedPosition = 1; // Different files may share a publisher rank.
        rows[50].TrendingFeedPosition = 1;
        rows[50].LastSeenUtc = observed.AddMinutes(-1);
        rows[49].TrendingFeedPosition = 1;
        rows[49].Provider = "other";
        rows[48].TrendingFeedPosition = ModelDiscoveryCandidate.MaximumTrendingFeedPosition + 1;
        var catalog = new ModelDiscoveryCatalog
        {
            Candidates = rows.ToList(), LastSuccessUtc = observed,
            LastBroadSuccessUtc = scenario == "exact-only" ? null : observed,
            BroadRefreshFailed = scenario == "failed"
        };
        DateTime now = observed.AddHours(scenario == "expired" ? 25 : 1);
        var paging = new ModelCandidatePaging();
        ModelCandidatePaging.Page Read(ModelCohortFilter filter) =>
            paging.Build(rows.Reverse(), "", filter, scenario == "display-stale" ? null : catalog, now);

        var first = Read(ModelCohortFilter.Trending);
        Assert.Equal(ranked ? new[] { rows[51], rows[52], rows[53], rows[0] } : rows[..4], first.Items[..4]);
        Assert.Equal(rows, first.AllActive);
        paging.Move(1);
        var second = Read(ModelCohortFilter.Trending);
        Assert.Equal(rows.Length, first.Items.Concat(second.Items).Distinct().Count());
        Assert.Equal(rows[..4], Read(ModelCohortFilter.All).Items[..4]);
    }

    [Fact]
    public void Catalogue_terms_can_match_across_repository_and_file_inside_the_selected_cohort()
    {
        var rows = Rows(4);
        rows[0].RepoId = rows[1].RepoId = rows[2].RepoId = "owner/Orchid";
        rows[0].RepoFilePath = rows[2].RepoFilePath = rows[3].RepoFilePath = "weights/Orchid-Q4_K_M.gguf";
        rows[0].DiscoveryCohorts = rows[1].DiscoveryCohorts = rows[3].DiscoveryCohorts = ["trending"];
        rows[2].DiscoveryCohorts = ["recently_updated"];
        var page = new ModelCandidatePaging().Build(rows, " OWNER/ORCHID  q4_k_m ", ModelCohortFilter.Trending);
        Assert.Same(rows[0], Assert.Single(page.Items));
        Assert.Equal(4, page.AllActive.Length);
    }

    [Fact]
    public void Unavailable_history_uses_the_same_term_filter_without_restoring_candidate_actions()
    {
        var row = Rows(1)[0];
        row.Disposition = "stale";
        row.PublicUngatedVerified = true;
        row.DiscoveryCohorts = row.UnavailableCohortHistory = ["trending"];
        row.LastSeenUtc = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        var catalog = new ModelDiscoveryCatalog { Candidates = [row], LastSuccessUtc = row.LastSeenUtc };
        var match = Assert.Single(ModelCandidatePaging.ReadHistorical(
            catalog, "catalog-000  model-000.gguf", ModelCohortFilter.Trending, row.LastSeenUtc));
        Assert.Equal(row.RepoFilePath, match.FilePath);
        Assert.Empty(new ModelCandidatePaging().Build(catalog.Candidates, "catalog-000 model-000.gguf",
            ModelCohortFilter.Trending).Items);
    }

    [Fact]
    public void Same_repository_and_file_rows_use_the_pinned_identity_to_break_page_boundary_ties()
    {
        ModelDiscoveryCandidate[] rows = Rows(52);
        foreach (var row in rows)
        {
            row.RepoId = "owner/cohort";
            row.RepoFilePath = "model.gguf";
        }
        // Equivalent app labels can have distinct exact revisions and providers.
        rows[0].Revision = "a";
        rows[1].Provider = "other";
        rows[2].RepoFilePath = "Model.gguf";
        var paging = new ModelCandidatePaging();
        var first = paging.Build(rows.Reverse(), "", ModelCohortFilter.All);
        Assert.Same(rows[2], first.Items[0]);
        Assert.Same(rows[0], first.Items[1]);
        paging.Move(1);
        var second = paging.Build(rows, "", ModelCohortFilter.All);
        Assert.Equal(new[] { rows[51], rows[1] }, second.Items);
        Assert.Equal(52, first.Items.Concat(second.Items).Select(row => row.Key).Distinct().Count());
    }

    [Fact]
    public void Shortlist_can_find_a_pinned_candidate_beyond_the_page_without_leaving_the_cohort()
    {
        ModelDiscoveryCandidate[] rows = Rows(60);
        foreach (var row in rows) row.DiscoveryCohorts = ["trending"];
        rows[57].DiscoveryCohorts = ["recently_updated"];
        rows[58].Disposition = "ignored";
        rows[59].RepoFilePath = "unmatched.bin";
        // Match by the file label, not the repository, and exclude rows that are no longer active.
        var page = new ModelCandidatePaging().Build(rows, ".gguf", ModelCohortFilter.Trending);
        Assert.Equal(50, page.Items.Length);
        Assert.Equal(57, page.Matching.Count);
        Assert.DoesNotContain(rows[55], page.Items);
        Assert.Contains(rows[55], page.Matching);
        Assert.DoesNotContain(rows[57], page.Matching);
        Assert.DoesNotContain(rows[58], page.Matching);
        Assert.DoesNotContain(rows[59], page.Matching);
    }

    [Fact]
    public void Windows_shortlist_tracks_full_matching_scope_and_does_not_dispatch_until_explicit_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
        Assert.Contains("page.Matching.Select", view);
        Assert.Contains("!_candidateMatchingKeys.SequenceEqual(matchingKeys", view);
        Assert.Contains("CompareCandidateUtilityAsync(candidate.Key, matchingCandidateKeys, trendingShortlist)", view);
        Assert.Contains("options.SelectedItem = choiceInvalidated ? null : noSecond", view);
        Assert.Contains("if (await dialog.ShowAsync() != ContentDialogResult.Primary || !isCurrent()) return null", view);
        Assert.Contains("scope?.MatchesCurrent(ReadMeasuredShortlistReceipt) == true", view);
        Assert.Contains("ReadMeasuredShortlistAsync(requests, reviewedCore, ct, trendingShortlist)", view);
    }

    [Fact]
    public void Shortlist_uses_only_the_reviewed_running_core_and_never_dispatches_a_fallback_speed_read()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string view = File.ReadAllText(Path.Combine(app, "Views", "ModelHubView.cs"));
        int viewStart = view.IndexOf("private async Task CompareCandidateUtilityAsync(", StringComparison.Ordinal);
        Assert.True(viewStart >= 0);
        int viewEnd = view.IndexOf("#if DEBUG", viewStart, StringComparison.Ordinal);
        Assert.True(viewEnd > viewStart);
        string review = view[viewStart..viewEnd];
        Assert.Contains("TryGetShortlistInventoryPeer() == reviewedCore", review);
        Assert.Contains("ReadMeasuredShortlistAsync(requests, reviewedCore, ct, trendingShortlist)", review);
        Assert.DoesNotContain("ReadVerifiedCandidateSpeedAsync", review);

        string client = File.ReadAllText(Path.Combine(app, "Services", "ModelDownloadClient.cs"));
        int start = client.IndexOf("internal async Task<CandidateMeasuredShortlistRead> ReadMeasuredShortlistAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = client.IndexOf("ReadRunningCandidateRecommendationStatusAsync", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string read = client[start..end];
        int before = read.IndexOf("TryReadReviewedCoreIdentity() != reviewedCore", StringComparison.Ordinal);
        int send = read.IndexOf("MediaCheckpointsClient.SendReviewedAsync", StringComparison.Ordinal);
        int after = read.IndexOf("TryReadReviewedCoreIdentity() == reviewedCore", StringComparison.Ordinal);
        Assert.True(before >= 0 && send > before && after > send);
        Assert.Contains("maximumResponseBytes: 16 * 1024", read);
        Assert.DoesNotContain("EnsureRunningAsync", read);
        Assert.DoesNotContain("verified-speed", read);
    }

    [Theory]
    [InlineData("active_reference_unavailable", true)]
    [InlineData("policy_not_configured", true)]
    [InlineData("comparison_core_changed", false)]
    [InlineData("quality_insufficient_runs", false)]
    public void Typed_no_winner_never_invents_speed_and_limits_separate_check_guidance(string reason, bool guidance)
    {
        var exact = new CandidateUtilityComparisonRequest(new string('e', 64), "model.gguf")
        {
            ReviewedPublisherSha256 = new string('f', 64), ReviewedPublisherSizeBytes = 512
        };
        var refusal = new CandidateMeasuredShortlistRead("NoWinner", reason, [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(refusal, [exact], DateTimeOffset.UtcNow, false);
        Assert.StartsWith("No winner.", text);
        Assert.DoesNotContain("tok/s", text);
        Assert.Equal(guidance, text.Contains("choose Check measured speed", StringComparison.Ordinal));
        var inconsistent = refusal with { ReviewCandidateKey = exact.CandidateKey };
        Assert.DoesNotContain("Check measured speed",
            ModelDiscoverPolicy.MeasuredShortlistText(inconsistent, [exact], DateTimeOffset.UtcNow, false));
    }

    [Fact]
    public void Read_only_shortlist_without_a_job_still_requires_a_current_exact_publisher_observation()
    {
        DateTime observed = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        var target = new DiscoverSpeedTarget(new string('e', 64), new("model.gguf", @"C:\managed\model.gguf", 512, observed),
            "publisher/model", new string('a', 40), "models/model.gguf", "synthetic", new string('f', 64));
        var pin = new GeneralChatCandidateReview(target, observed, "apache-2.0", "verified", "apache-2.0",
            observed, false, false, null);
        var current = new DiscoverMeasuredReviewReceipt(target, null, null) { PinnedObservation = pin };
        DiscoverMeasuredReviewReceipt Read(string _) => current;
        Assert.Null(DiscoverMeasuredShortlistScope.Capture([target], Read));
        var prepared = Assert.IsType<DiscoverMeasuredShortlistScope>(
            DiscoverMeasuredShortlistScope.Capture([target], Read, allowWithoutJob: true));
        Assert.True(prepared.MatchesCurrent(Read));
        current = current with { PinnedObservation = pin with { CandidateObservedUtc = observed.AddTicks(1) } };
        Assert.False(prepared.MatchesCurrent(Read));
        current = current with { PinnedObservation = null };
        Assert.Null(DiscoverMeasuredShortlistScope.Capture([target], Read, allowWithoutJob: true));
    }

    private static ModelDiscoveryCandidate[] Rows(int count) =>
        Enumerable.Range(0, count).Select(i => new ModelDiscoveryCandidate
        {
            Key = i.ToString("x64"),
            RepoId = $"owner/catalog-{i:D3}",
            RepoFilePath = $"models/model-{i:D3}.gguf",
            Revision = "b"
        }).ToArray();
}
