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
        Assert.Contains("ReadMeasuredShortlistAsync(requests, ct, trendingShortlist)", view);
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
