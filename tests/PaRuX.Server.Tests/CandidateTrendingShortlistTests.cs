using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateTrendingShortlistTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Key = new('a', 64);
    private static readonly CandidateUtilityComparisonRequest Pick = new(Key, "candidate.gguf");

    private static ModelDiscoveryCandidate Row() => new()
    {
        Key = Key, RepoId = "fixture/standard-model", Revision = new string('b', 40),
        RepoFilePath = "candidate.gguf", DeclaredSha256 = new string('c', 64), DeclaredSizeBytes = 1024,
        DeclaredLicense = "MIT", LastSeenUtc = Now, DiscoveryCohorts = ["trending"]
    };

    private static ModelDiscoveryCatalog Catalogue(ModelDiscoveryCandidate row) =>
        new() { LastSuccessUtc = Now, Candidates = [row] };

    [Fact]
    public void Fresh_standard_cohort_is_bound_to_the_exact_publisher_row()
    {
        var row = Row();
        var catalog = Catalogue(row);
        var witness = Assert.IsType<CandidateTrendingShortlist>(CandidateTrendingShortlist.Capture(catalog, [Pick], Now));
        Assert.True(witness.SameAs(CandidateTrendingShortlist.Capture(catalog, [Pick], Now)));
        row.DeclaredSha256 = new string('d', 64);
        Assert.False(witness.SameAs(CandidateTrendingShortlist.Capture(catalog, [Pick], Now)));
        Assert.Null(CandidateTrendingShortlist.Capture(catalog, [Pick with { ManagedFileName = "other.gguf" }], Now));
        Assert.Null(CandidateTrendingShortlist.Capture(catalog, [Pick], Now.AddHours(25)));
    }

    [Theory]
    [InlineData("prior-refresh")]
    [InlineData("failed-refresh")]
    [InlineData("no-trending")]
    [InlineData("unfiltered")]
    [InlineData("unknown-licence")]
    [InlineData("duplicate")]
    public void Stale_ambiguous_or_nonstandard_rows_never_attest_the_trending_shortlist(string kind)
    {
        var row = Row();
        var catalog = Catalogue(row);
        switch (kind)
        {
            case "prior-refresh": row.LastSeenUtc = Now.AddMinutes(-1); break;
            case "failed-refresh": catalog.LastErrorCode = "timeout"; break;
            case "no-trending": row.DiscoveryCohorts = ["popular"]; break;
            case "unfiltered": row.DeclaredTags = ["abliterated"]; break;
            case "unknown-licence": row.DeclaredLicense = null; break;
            case "duplicate": catalog.Candidates.Add(Row()); break;
        }

        Assert.Null(CandidateTrendingShortlist.Capture(catalog, [Pick], Now));
    }
}
