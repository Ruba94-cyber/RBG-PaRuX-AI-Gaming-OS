using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MaintenanceCandidateRankerTests
{
    private const long GiB = 1L << 30;
    private static readonly DateTime Now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Comparable_installed_fit_is_scoped_to_the_same_lane(bool candidateAlternate, bool installedAlternate)
    {
        ModelDiscoveryCandidate candidate = Candidate("candidate.gguf",
            candidateAlternate ? ["abliterated"] : []);
        ManagedModelInfo installed = Installed(installedAlternate ? "local-abliterated.gguf" : "local.gguf");
        List<MaintenanceProposal> proposals = Rank(candidate, installed);
        if (candidateAlternate == installedAlternate)
            Assert.Empty(proposals);
        else
        {
            MaintenanceProposal proposal = Assert.Single(proposals);
            Assert.Equal(candidateAlternate ? ModelContentProfileIds.Uncensored : ModelContentProfileIds.Standard, proposal.Lane);
            Assert.Contains("in this lane", proposal.Reason);
        }
    }

    [Fact]
    public void Cosmetic_installed_alias_does_not_assert_coding_coverage()
    {
        ManagedModelInfo installed = Installed("local.gguf");
        installed.Alias = "Premium Coder";
        var proposal = Assert.Single(Rank(Candidate("candidate-coder.gguf", []), installed));
        Assert.Equal(ModelCapabilityIds.Coding, proposal.Capability);
    }

    [Fact]
    public void Publisher_capability_tags_are_used_without_promoting_popularity_to_local_quality()
    {
        var proposal = Assert.Single(Rank(Candidate("candidate.gguf", ["code"]), Installed("local.gguf")));
        Assert.Equal(ModelCapabilityIds.Coding, proposal.Capability);
        Assert.Contains("not a local quality or speed result", proposal.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Trending_notice_is_specific_to_the_exact_current_revision(bool matches)
    {
        var candidate = Candidate("candidate-coder.gguf", []);
        candidate.TrendingFeedRevision = matches ? candidate.Revision : new string('c', 40);
        var notice = Assert.Single(Rank(candidate, Installed("already.gguf")));
        Assert.Equal(matches, notice.Reason.Contains("Listed in Hugging Face Trending", StringComparison.Ordinal));
        Assert.Equal(candidate.Revision, notice.Revision);
        Assert.Equal(candidate.DeclaredSha256, notice.PublisherSha256);
    }

    [Fact]
    public void Exact_current_vision_text_weights_do_not_propose_a_projectorless_vision_upgrade()
    {
        var candidate = Candidate("candidate-vision.gguf", ["image-text-to-text"]);
        candidate.DeclaredPipelineTag = "image-text-to-text";
        Assert.Empty(Rank(candidate, Installed("already.gguf")));
    }

    [Fact]
    public void Improved_fit_is_still_proposed_against_an_exact_same_lane_capability()
    {
        ManagedModelInfo larger = Installed("local-coder.gguf");
        larger.SizeBytes = 18 * GiB;
        var proposal = Assert.Single(Rank(Candidate("candidate-coder.gguf", []), larger));
        Assert.Contains("better than the best installed", proposal.Reason);
    }

    [Theory]
    [InlineData("candidate.gguf", "feature-extraction")]
    [InlineData("candidate-coder.gguf", "sentence-similarity")]
    [InlineData("candidate-vision.gguf", "text-ranking")]
    [InlineData("candidate-embed.gguf", null)]
    [InlineData("candidate-reranker-coder.gguf", "text-generation")]
    public void A_pinned_non_chat_task_is_not_proposed_as_a_text_runtime_candidate(string file, string? pipeline)
    {
        ModelDiscoveryCandidate candidate = Candidate(file, []);
        candidate.DeclaredPipelineTag = pipeline;
        ManagedModelInfo incumbent = Installed("local.gguf");
        incumbent.SizeBytes = 18 * GiB;
        Assert.Empty(Rank(candidate, incumbent));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text-generation")]
    public void Known_text_or_unspecified_pipeline_does_not_remove_an_eligible_proposal(string? pipeline)
    {
        ModelDiscoveryCandidate candidate = Candidate("candidate-coder.gguf", []);
        candidate.DeclaredPipelineTag = pipeline;
        Assert.Equal(ModelCapabilityIds.Coding, Assert.Single(Rank(candidate, Installed("already.gguf"))).Capability);
    }

    [Fact]
    public void Whole_file_suggestion_retains_the_exact_publisher_observation()
    {
        ModelDiscoveryCandidate candidate = Candidate("q4/review-coder.gguf", []);
        var proposal = Assert.Single(Rank(candidate, Installed("already.gguf")));
        Assert.Equal(candidate.RepoFilePath, proposal.RepoFilePath);
        Assert.Equal(candidate.Revision, proposal.Revision);
        Assert.Equal(candidate.DeclaredSha256, proposal.PublisherSha256);
        Assert.Equal(candidate.DeclaredSizeBytes, proposal.SizeBytes);
        Assert.Equal(candidate.LastSeenUtc, proposal.PublisherObservedUtc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("aa")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void Maintenance_excludes_advisory_rows_without_an_exact_download_pin(string? digest)
    {
        ModelDiscoveryCandidate candidate = Candidate("candidate-coder.gguf", []);
        candidate.DeclaredSha256 = digest;
        Assert.Empty(Rank(candidate, Installed("already.gguf")));
    }

    [Fact]
    public void Higher_ranked_hashless_rows_cannot_crowd_out_an_actionable_candidate()
    {
        var pinned = Candidate("pinned-coder.gguf", []);
        pinned.Key = "z-pinned";
        pinned.DiscoveryCohorts = ["popular"];
        var observations = Enumerable.Range(0, MaintenanceCandidateRanker.MaxPerLaneCapability)
            .Select(i =>
            {
                var observed = Candidate($"observation-coder-{i}.gguf", []);
                observed.Key = $"observation-{i}";
                observed.DeclaredSha256 = null;
                return observed;
            }).Append(pinned).ToArray();
        var proposal = Assert.Single(Rank(observations, Installed("already.gguf")));
        Assert.Equal(pinned.Key, proposal.Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("other")]
    [InlineData("cc-by-nc-4.0")]
    [InlineData("MIT OR LicenseRef-custom")]
    public void Terms_requiring_manual_review_do_not_become_hardware_suggestions(string? license)
    {
        ModelDiscoveryCandidate candidate = Candidate("review-coder.gguf", []);
        candidate.DeclaredLicense = license;
        Assert.Empty(Rank(candidate, Installed("already.gguf")));
    }

    [Fact]
    public void Unknown_public_access_does_not_become_a_hardware_suggestion()
    {
        ModelDiscoveryCandidate candidate = Candidate("review-coder.gguf", []);
        candidate.PublicUngatedVerified = false;
        Assert.Empty(Rank(candidate, Installed("already.gguf")));
    }

    [Fact]
    public void Split_part_sizes_cannot_beat_an_installed_model_or_fill_the_single_file_cohort()
    {
        var rows = Enumerable.Range(1, MaintenanceCandidateRanker.MaxPerLaneCapability)
            .Select(i =>
            {
                var shard = Candidate($"q4/large-coder-{i:00000}-of-00005.gguf", []);
                shard.Key = $"shard-{i}";
                return shard;
            }).ToList();
        var single = Candidate("whole-coder.gguf", []);
        single.Key = "whole";
        single.DiscoveryCohorts = ["popular"];
        rows.Add(single);
        var incumbent = Installed("local-coder.gguf");
        incumbent.SizeBytes = 18 * GiB;
        var proposal = Assert.Single(Rank(rows, incumbent));
        Assert.Equal(single.Key, proposal.Key);
        Assert.Equal("FitsOnGpu", proposal.FitClass);
    }

    [Theory]
    [InlineData(false, null, null, "CpuOnly")]
    [InlineData(false, null, "text-cuda", "CpuOnly")]
    [InlineData(true, "dxgi_error", "text-cuda", "CpuOnly")]
    [InlineData(true, null, null, "CpuOnly")]
    [InlineData(true, null, "text-cuda", "FitsOnGpu")]
    public void Proposal_needs_usable_observed_gpu_and_installed_backend_for_gpu_fit(bool available,
        string? error, string? backend, string expected)
    {
        HardwareSnapshot snapshot = Observe(Adapter(0x10de, 16 * GiB), backend, available: available, error: error);
        // Keep the legacy NVIDIA number populated to prove a failed inventory
        // does not inherit it as an executable fit for a new proposal.
        snapshot.RuntimeStatus!.VramTotalMib = 16 * 1024;
        var proposal = Assert.Single(Rank([Candidate("safe-coder.gguf", [])], Installed("local.gguf"), snapshot));
        Assert.Equal(expected, proposal.FitClass);
        if (expected == "CpuOnly") Assert.Contains("CPU estimate only", proposal.Reason);
    }

    [Fact]
    public void Missing_runtime_observation_does_not_turn_stale_inventory_into_executable_gpu()
    {
        HardwareSnapshot snapshot = Observe(Adapter(0x10de, 16 * GiB), "text-cuda") with { RuntimeStatus = null };
        var proposal = Assert.Single(Rank([Candidate("safe-coder.gguf", [])], Installed("local.gguf"), snapshot));
        Assert.Equal("CpuOnly", proposal.FitClass);
    }

    [Theory]
    [InlineData(0x1002u)]
    [InlineData(0x8086u)]
    public void Shared_aperture_has_honest_fit_labels_and_is_never_added_to_ram(uint vendor)
    {
        var uma = Adapter(vendor, 2 * GiB);
        uma.SharedSystemMemoryBytes = 6 * GiB;
        var snapshot = Observe(uma, "text-vulkan", availableRam: 8 * GiB);
        var inside = Candidate("inside-coder.gguf", []);
        inside.DeclaredSizeBytes = 4 * GiB;
        var hostFit = Candidate("host-coder.gguf", []);
        hostFit.Key = "host";
        hostFit.DeclaredSizeBytes = 6 * GiB;
        var tooLarge = Candidate("oversized-coder.gguf", []);
        tooLarge.Key = "too-large";
        tooLarge.DeclaredSizeBytes = 8 * GiB;
        var proposals = Rank([inside, hostFit, tooLarge], Installed("local.gguf"), snapshot);
        Assert.Equal(new[] { "FitsSharedGpu", "SharedGpuWithRam" }, proposals.Select(p => p.FitClass));
        Assert.All(proposals, p => Assert.Contains("shared", p.Reason));
    }

    [Fact]
    public void Cuda_fit_never_borrows_a_larger_ineligible_amd_pool()
    {
        HardwareSnapshot snapshot = Observe(Adapter(0x10de, 8 * GiB), "text-cuda", availableRam: 0);
        snapshot.Gpu!.Adapters.Add(Adapter(0x1002, 24 * GiB, index: 1));
        var oversized = Candidate("oversized-coder.gguf", []);
        oversized.DeclaredSizeBytes = 10 * GiB;
        Assert.Empty(Rank([oversized], Installed("local.gguf"), snapshot));
        Assert.Equal("FitsOnGpu", Assert.Single(Rank([Candidate("exact-coder.gguf", [])], Installed("local.gguf"), snapshot)).FitClass);
    }

    [Fact]
    public void Observed_zero_ram_does_not_fall_back_to_total_and_unknown_ram_retains_capacity_estimate()
    {
        HardwareSnapshot snapshot = Observe(Adapter(0x10de, 8 * GiB), null, availableRam: 0);
        Assert.Empty(Rank([Candidate("zero-coder.gguf", [])], Installed("local.gguf"), snapshot));
        snapshot.RuntimeStatus!.RamAvailableBytes = null;
        Assert.Equal("CpuOnly", Assert.Single(Rank([Candidate("unknown-coder.gguf", [])], Installed("local.gguf"), snapshot)).FitClass);
    }

    internal static HardwareSnapshot Observe(GpuAdapterStatus adapter, string? backend = "text-cuda", bool available = true,
        string? error = null, long? availableRam = null) =>
        new(new GpuInventoryStatus { Available = available, Error = error, Source = "dxgi", Adapters = [adapter] },
            32 * GiB, "fixture", [], new RuntimeManagerStatus
            {
                RamTotalBytes = 32 * GiB, RamAvailableBytes = availableRam,
                Backends = backend is null ? [] : [new RuntimeBackendStatus { Backend = backend, Installed = true }]
            });

    internal static GpuAdapterStatus Adapter(uint vendor, long dedicated, int index = 0) =>
        new() { VendorId = vendor, DedicatedVideoMemoryBytes = dedicated, Index = index, Name = "synthetic adapter" };

    private static ModelDiscoveryCandidate Candidate(string file, List<string> tags) => new()
    {
        Key = "fixture", RepoId = "fixture/model", RepoFilePath = file,
        Revision = new string('a', 40), DeclaredSizeBytes = 4 * GiB, DeclaredSha256 = new string('a', 64), LastSeenUtc = Now,
        DeclaredTags = tags, DiscoveryCohorts = ["trending"],
        TrendingFeedPosition = 1, TrendingFeedRevision = new('a', 40),
        DeclaredLicense = "apache-2.0", PublicUngatedVerified = true
    };

    private static ManagedModelInfo Installed(string file) => new() { FileName = file, SizeBytes = 4 * GiB };

    private static List<MaintenanceProposal> Rank(ModelDiscoveryCandidate candidate, ManagedModelInfo installed) =>
        Rank([candidate], installed);

    private static List<MaintenanceProposal> Rank(IReadOnlyList<ModelDiscoveryCandidate> candidates, ManagedModelInfo installed,
        HardwareSnapshot? hardware = null) =>
        MaintenanceCandidateRanker.Rank(candidates, [installed], hardware ?? Observe(Adapter(0x10de, 16 * GiB)),
            new Dictionary<string, string>(), Now);
}
