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
            DiscoveryCohorts = ["trending"], PublisherDownloads = downloads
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
}
