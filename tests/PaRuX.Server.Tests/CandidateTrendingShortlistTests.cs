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
        DeclaredLicense = "MIT", LastSeenUtc = Now, DiscoveryCohorts = ["trending"], TrendingFeedPosition = 1, TrendingFeedRevision = new('b', 40), PublicUngatedVerified = true
    };

    private static ModelDiscoveryCatalog Catalogue(ModelDiscoveryCandidate row) =>
        new() { LastSuccessUtc = Now, Candidates = [row] };

    [Theory]
    [InlineData("weights/DRAFT/candidate.gguf", false)]
    [InlineData("weights/mtp/candidate.gguf", false)]
    [InlineData("weights/candidate-draft-head.gguf", false)]
    [InlineData("weights/candidate-mmproj.gguf", false)]
    [InlineData("weights/candidate-00001-of-00002.gguf", false)]
    [InlineData("weights/drafting/candidate.gguf", true)]
    [InlineData("weights/candidate.gguf", true)]
    public void Exact_current_publisher_identity_is_not_primary_text_file_eligibility(string path, bool accepted)
    {
        ModelDiscoveryCandidate row = Row();
        row.RepoFilePath = path;
        var pick = Pick with
        {
            ManagedFileName = path.Split('/')[^1],
            ReviewedPublisherSha256 = row.DeclaredSha256,
            ReviewedPublisherSizeBytes = row.DeclaredSizeBytes
        };
        Assert.Equal(accepted, CandidateTrendingShortlist.Capture(Catalogue(row), [pick], Now) is not null);
    }

    [Theory]
    [InlineData("feature-extraction", false)]
    [InlineData("sentence-similarity", false)]
    [InlineData("text-ranking", false)]
    [InlineData("text-generation", true)]
    [InlineData("text2text-generation", true)]
    [InlineData("conversational", true)]
    [InlineData("future-task", true)]
    [InlineData(null, true)]
    public void Official_publisher_task_is_negative_evidence_only(string? pipeline, bool admitted)
    {
        ModelDiscoveryCandidate row = Row();
        ModelDiscoveryCatalog catalog = Catalogue(row);
        Assert.NotNull(CandidateTrendingShortlist.Capture(catalog, [Pick], Now));
        // A metadata correction need not alter the exact publisher revision or bytes.
        row.DeclaredPipelineTag = pipeline;
        Assert.Equal(admitted, CandidateTrendingShortlist.Capture(catalog, [Pick], Now) is not null);
        Assert.Same(row, Assert.Single(catalog.Candidates));
    }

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
    [InlineData("same", true)]
    [InlineData("different-pipeline", false)]
    [InlineData("different-architecture", false)]
    [InlineData("different-feed-position", false)]
    [InlineData("different-tag", false)]
    [InlineData("reordered-tags", true)]
    public void Exact_trending_pin_does_not_make_changed_publisher_metadata_current(string change, bool expected)
    {
        var row = Row();
        row.DeclaredPipelineTag = "text-generation";
        row.DeclaredArchitecture = "fixture-v1";
        row.TrendingFeedPosition = 3;
        row.DeclaredTags = ["chat", "gguf"];
        var catalogue = Catalogue(row);
        var witness = Assert.IsType<CandidateTrendingShortlist>(
            CandidateTrendingShortlist.Capture(catalogue, [Pick], Now));
        switch (change)
        {
            case "different-pipeline": row.DeclaredPipelineTag = "text2text-generation"; break;
            case "different-architecture": row.DeclaredArchitecture = "fixture-v2"; break;
            case "different-feed-position": row.TrendingFeedPosition = 4; break;
            case "different-tag": row.DeclaredTags.Add("different-capability"); break;
            case "reordered-tags": row.DeclaredTags.Reverse(); break;
        }
        var observed = Assert.IsType<CandidateTrendingShortlist>(
            CandidateTrendingShortlist.Capture(catalogue, [Pick], Now));
        Assert.Equal(expected, witness.SameAs(observed));
    }

    [Fact]
    public void Losing_verified_public_access_retires_the_same_publisher_pin()
    {
        var row = Row();
        var catalogue = Catalogue(row);
        var witness = Assert.IsType<CandidateTrendingShortlist>(
            CandidateTrendingShortlist.Capture(catalogue, [Pick], Now));
        // A corrected observation can keep the same timestamp and exact file.
        // Lost access evidence still retires this public cohort review.
        row.PublicUngatedVerified = false;
        Assert.False(witness.SameAs(CandidateTrendingShortlist.Capture(catalogue, [Pick], Now)));
        Assert.Same(row, Assert.Single(catalogue.Candidates));
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("size")]
    public void The_current_cohort_cannot_be_captured_for_a_previously_reviewed_publisher_pin(string change)
    {
        ModelDiscoveryCandidate row = Row();
        var pick = Pick with { ReviewedPublisherSha256 = row.DeclaredSha256, ReviewedPublisherSizeBytes = row.DeclaredSizeBytes };
        var catalogue = Catalogue(row);
        Assert.NotNull(CandidateTrendingShortlist.Capture(catalogue, [pick], Now));

        if (change == "digest") row.DeclaredSha256 = new string('d', 64);
        else row.DeclaredSizeBytes++;
        Assert.Null(CandidateTrendingShortlist.Capture(catalogue, [pick], Now));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("provider", false)]
    [InlineData("key", false)]
    [InlineData("repository", false)]
    [InlineData("revision", false)]
    [InlineData("path", false)]
    [InlineData("digest", false)]
    [InlineData("size", false)]
    public void Measurement_identity_must_match_the_observed_trending_pin(string field, bool expected)
    {
        var row = Row();
        var witness = Assert.IsType<CandidateTrendingShortlist>(CandidateTrendingShortlist.Capture(Catalogue(row), [Pick], Now));
        var identity = new CandidateEvidenceIdentity
        {
            Provider = row.Provider, CandidateKey = row.Key, RepoId = row.RepoId, Revision = row.Revision,
            RepoFilePath = row.RepoFilePath!, LocalSha256 = row.DeclaredSha256!, SizeBytes = row.DeclaredSizeBytes!.Value
        };
        switch (field)
        {
            case "provider": identity.Provider = "other"; break;
            case "key": identity.CandidateKey = new string('d', 64); break;
            case "repository": identity.RepoId = "fixture/alternate-model"; break;
            case "revision": identity.Revision = new string('e', 40); break;
            case "path": identity.RepoFilePath = "alternate/candidate.gguf"; break;
            case "digest": identity.LocalSha256 = new string('f', 64); break;
            case "size": identity.SizeBytes++; break;
        }
        Assert.Equal(expected, witness.Attests(identity));
    }

    [Theory]
    [InlineData("trending", false)]
    [InlineData("popular", true)]
    [InlineData("new", true)]
    [InlineData(null, true)]
    public void Only_known_incompleteness_of_trending_refuses_its_independent_measurement_witness(
        string? incomplete, bool admitted)
    {
        var row = Row();
        var catalog = Catalogue(row);
        catalog.LastBroadSuccessUtc = Now;
        catalog.UnavailableBroadCohorts = [];
        catalog.IncompleteBroadRepositoryCohorts = incomplete is null ? [] : [incomplete];
        Assert.Equal(admitted, CandidateTrendingShortlist.Capture(catalog, [Pick], Now) is not null);
        Assert.Equal(Now, ModelDiscoveryObservation.CandidateMetadataUtc(catalog, row, Now));
        Assert.Equal("active", row.Disposition);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different")]
    public void Legacy_or_changed_revision_observation_cannot_authorize_current_shortlist(string revision)
    {
        var row = Row();
        var catalogue = Catalogue(row);
        catalogue.LastBroadSuccessUtc = Now;
        catalogue.UnavailableBroadCohorts = [];
        catalogue.IncompleteBroadRepositoryCohorts = [];
        row.TrendingFeedRevision = revision == "missing" ? null : new string('d', 40);
        Assert.Null(CandidateTrendingShortlist.Capture(catalogue, [Pick], Now));
        Assert.Equal(Now, ModelDiscoveryObservation.CandidateMetadataUtc(catalogue, row, Now));
    }

    [Theory]
    [InlineData("prior-refresh")]
    [InlineData("failed-refresh")]
    [InlineData("no-trending")]
    [InlineData("unfiltered")]
    [InlineData("unknown-licence")]
    [InlineData("unverified-access")]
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
            case "unverified-access": row.PublicUngatedVerified = false; break;
            case "duplicate": catalog.Candidates.Add(Row()); break;
        }

        Assert.Null(CandidateTrendingShortlist.Capture(catalog, [Pick], Now));
    }
}
