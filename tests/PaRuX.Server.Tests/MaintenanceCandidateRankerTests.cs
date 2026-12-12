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

    [Fact]
    public void Improved_fit_is_still_proposed_against_an_exact_same_lane_capability()
    {
        ManagedModelInfo larger = Installed("local-coder.gguf");
        larger.SizeBytes = 18 * GiB;
        var proposal = Assert.Single(Rank(Candidate("candidate-coder.gguf", []), larger));
        Assert.Contains("better than the best installed", proposal.Reason);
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

    private static ModelDiscoveryCandidate Candidate(string file, List<string> tags) => new()
    {
        Key = "fixture", RepoId = "fixture/model", RepoFilePath = file,
        Revision = new string('a', 40), DeclaredSizeBytes = 4 * GiB, DeclaredSha256 = new string('a', 64), LastSeenUtc = Now,
        DeclaredTags = tags, DiscoveryCohorts = ["trending"]
    };

    private static ManagedModelInfo Installed(string file) => new() { FileName = file, SizeBytes = 4 * GiB };

    private static List<MaintenanceProposal> Rank(ModelDiscoveryCandidate candidate, ManagedModelInfo installed) =>
        Rank([candidate], installed);

    private static List<MaintenanceProposal> Rank(IReadOnlyList<ModelDiscoveryCandidate> candidates, ManagedModelInfo installed) =>
        MaintenanceCandidateRanker.Rank(candidates, [installed], new()
        {
            SystemRamBytes = 32 * GiB,
            Adapters = [new() { DedicatedVramBytes = 16 * GiB }]
        }, null, new Dictionary<string, string>(), Now);
}
