using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;
using Observation = PaRuX.Server.ManagedProjectorAdvisory.Observation;

namespace PaRuX.Server.Tests;

public sealed class ManagedProjectorAdvisoryTests
{
    private const string Repo = "fixture/qwen3-vl";
    private static readonly string Revision = new('a', 40);
    private static readonly string OtherRevision = new('b', 40);
    private static readonly string Digest = new('d', 64);
    private const string Model = "qwen3-vl-8b-Q4_K_M.gguf";
    private const string Half = "mmproj-qwen3-vl-8b-F16.gguf";
    private const string Quant = "mmproj-qwen3-vl-8b-Q8_0.gguf";

    [Fact]
    public void One_verified_companion_from_the_same_source_is_advisory_even_when_other_candidates_rank_higher()
    {
        Assert.Equal(Quant, Match([Pin(Model)], [Pin(Half, "other/qwen3-vl"), Pin(Quant)]));
        Assert.Null(Match([Pin(Model)], [Pin(Quant), Pin(Half)]));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("different-repo")]
    [InlineData("different-revision")]
    [InlineData("different-family")]
    [InlineData("different-leaf")]
    [InlineData("changed-metadata")]
    [InlineData("historical-digest-mismatch")]
    [InlineData("historical-digest-unavailable")]
    public void A_pinned_model_is_not_paired_with_unrelated_unverified_or_changed_vault_files(string change)
    {
        Observation candidate = change switch
        {
            "unknown" => new(Half, null, false),
            "different-repo" => Pin(Half, "other/qwen3-vl"),
            "different-revision" => Pin(Half, revision: OtherRevision),
            "different-family" => Pin("mmproj-qwen3.8-27b-F16.gguf"),
            "different-leaf" => Pin(Half) with { Name = Quant },
            "changed-metadata" => Pin(Half) with { CurrentOrdinaryFile = false },
            "historical-digest-mismatch" => Pin(Half, computed: new string('c', 64)),
            _ => Pin(Half, verified: false)
        };
        Assert.Null(Match([Pin(Model)], [candidate]));
    }

    [Fact]
    public void A_stale_model_pin_does_not_reenable_legacy_guessing_but_unpinned_models_keep_advisory_ranking()
    {
        Assert.Null(Match([Pin(Model) with { CurrentOrdinaryFile = false }], [Pin(Half), new(Quant, null, false)]));
        Assert.Null(Match([Pin(Model, verified: false)], [Pin(Half)]));
        Assert.Equal(Half, Match([new(Model, null, false)], [new(Quant, null, false), new(Half, null, false)]));
    }

    [Fact]
    public void A_split_set_needs_a_complete_current_same_directory_pin_for_every_part()
    {
        const string first = "qwen3-vl-8b-Q4_K_M-00001-of-00002.gguf";
        const string second = "qwen3-vl-8b-Q4_K_M-00002-of-00002.gguf";
        Assert.Equal(Half, Match([Pin(first), Pin(second)], [Pin(Half)]));
        Assert.Null(Match([Pin(first), Pin(second)], [Pin(Half)], complete: false));
        Assert.Null(Match([Pin(first), Pin(second, revision: OtherRevision)], [Pin(Half)]));
        Assert.Null(Match([Pin(first), Pin(second, directory: "unrelated")], [Pin(Half)]));
        Assert.Null(Match([new(first, null, false), Pin(second)], [Pin(Half)]));
    }

    [Fact]
    public void Recorded_pair_is_distinct_from_the_same_name_legacy_guess()
    {
        Assert.Equal(Quant, ManagedProjectorAdvisory.Choose(VisionProjectorManifest.Default,
            [Pin(Model)], [Pin(Quant)], out bool observedRecordedPair));
        Assert.True(observedRecordedPair);
        Assert.Equal(Quant, ManagedProjectorAdvisory.Choose(VisionProjectorManifest.Default,
            [new(Model, null, false)], [new(Quant, null, false)], out observedRecordedPair));
        Assert.False(observedRecordedPair);
        Assert.Null(ManagedProjectorAdvisory.Choose(VisionProjectorManifest.Default,
            [Pin(Model)], [Pin(Quant), Pin(Half)], out observedRecordedPair));
        Assert.False(observedRecordedPair);
    }

    private static string? Match(Observation[] models, Observation[] projectors, bool complete = true) =>
        ManagedProjectorAdvisory.Choose(VisionProjectorManifest.Default, models, projectors, complete);

    private static Observation Pin(string file, string repo = Repo, string? revision = null, string directory = "gguf",
        string? computed = null, bool verified = true)
    {
        revision ??= Revision;
        string path = directory + "/" + file;
        return new(file, new ModelDownloadProvenance
        {
            RepoId = repo, Revision = revision, RepoFilePath = path,
            PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, path),
            SizeBytes = 100, IntegrityStatus = verified ? "verified" : "unavailable",
            ExpectedSha256 = verified ? Digest : null, ComputedSha256 = computed ?? Digest
        }, true);
    }
}
