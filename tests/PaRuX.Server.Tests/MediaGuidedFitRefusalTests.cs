using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaGuidedFitRefusalTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime Observed = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("image", "oversized", "exceed this PC's estimated memory budget")]
    [InlineData("video", "oversized", "exceed this PC's estimated memory budget")]
    [InlineData("image", "heavy", "more than the light offload allowed")]
    [InlineData("video", "heavy", "more than the light offload allowed")]
    [InlineData("image", "unknown", "could not confirm the detected memory")]
    [InlineData("video", "unknown", "could not confirm the detected memory")]
    [InlineData("video", "stale", "No file in the current discovery meets")]
    [InlineData("image", "unpinned", "No file in the current discovery meets")]
    [InlineData("video", "licence", "No file in the current discovery meets")]
    [InlineData("image", "lane", "No file in the current discovery meets")]
    [InlineData("video", "offline", "No current discovery can be used")]
    [InlineData("video", "mixed", "No file in the current discovery meets")]
    public void Simple_setup_reports_only_the_admitted_current_workflow_memory_outcome(
        string type, string scenario, string expected)
    {
        bool video = type == "video";
        MediaDiscoveredCandidate Candidate(string suffix, long size) => new()
        {
            RepoId = "publisher/fixture-" + suffix,
            Path = "weights/setup-" + suffix + ".safetensors",
            FileName = "setup-" + suffix + ".safetensors",
            Key = MediaDiscoveredCandidate.MakeKey("publisher/fixture-" + suffix, new string('a', 40),
                "weights/setup-" + suffix + ".safetensors"),
            Revision = new string('a', 40),
            RegistryFamilyId = video ? "wan2.2-ti2v-5b" : "z-image",
            Capability = video ? ModelCapabilityIds.VideoGenerate : ModelCapabilityIds.ImageGenerate,
            Precision = "fp16",
            SizeBytes = size,
            Sha256 = scenario == "unpinned" ? null : new string('b', 64),
            License = scenario == "licence" ? "custom" : "Apache-2.0",
            Lane = scenario == "lane" ? "uncensored" : "standard",
            LastSeenUtc = scenario == "stale" ? Observed.AddDays(-1) : Observed,
            ParametersBillion = 5,
            Downloads = 100
        };
        bool oversized = scenario is "oversized" or "mixed";
        var catalogue = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, new MediaDiscoveryCatalog
        {
            Candidates = scenario == "mixed" ? [Candidate("a", 46 * GiB), Candidate("b", 20 * GiB)]
                : [Candidate("a", (oversized ? 46 : 20) * GiB)]
        }, MediaCompanionRegistry.Shipped);
        var hardware = new MediaHardware(scenario == "unknown" ? null : 16 * GiB,
            scenario switch { "oversized" => 16 * GiB, "mixed" => 48 * GiB, _ => 64 * GiB });
        MediaSetupPlan plan = MediaSetupPlanner.Plan(catalogue, hardware,
            new MediaSetupFacts(true, true, new HashSet<string>()), _ => null, type,
            allowDiscovered: scenario != "offline", discoveryLastSuccessUtc: Observed, requireCurrentDiscovery: true);

        MediaSetupStep step = Assert.Single(plan.Steps, step => step.Id == type + "-checkpoint");
        Assert.Equal(MediaSetupStepState.Blocked, step.State);
        Assert.Contains(expected, step.Detail);
        Assert.Null(step.DownloadUrl);
        Assert.Null(step.FileName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, type));
    }

    [Theory]
    [InlineData("image", "z-image")]
    [InlineData("video", "wan2.2-ti2v-5b")]
    public void A_current_verified_fitting_file_keeps_its_exact_workflow_offer(string type, string family)
    {
        string sha = new('b', 64), revision = new('a', 40);
        const string repo = "publisher/fit";
        const string path = "weights/setup-fit.safetensors";
        var catalogue = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, new MediaDiscoveryCatalog
        {
            Candidates =
            [
                new()
                {
                    RepoId = repo, Revision = revision, Path = path, FileName = "setup-fit.safetensors",
                    Key = MediaDiscoveredCandidate.MakeKey(repo, revision, path), Sha256 = sha,
                    SizeBytes = 3 * GiB, Precision = "fp16", License = "Apache-2.0", Lane = "standard",
                    RegistryFamilyId = family, Capability = MediaSetupPlanner.CapabilityFor(type),
                    ParametersBillion = 4, LastSeenUtc = Observed
                }
            ]
        }, MediaCompanionRegistry.Shipped);
        var plan = MediaSetupPlanner.Plan(catalogue, new MediaHardware(16 * GiB, 32 * GiB),
            new MediaSetupFacts(true, true, new HashSet<string>()), _ => null, type,
            allowDiscovered: true, discoveryLastSuccessUtc: Observed, requireCurrentDiscovery: true);

        MediaSetupStep step = Assert.Single(plan.Steps, step => step.Id == type + "-checkpoint");
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.Equal(sha, step.Sha256);
        Assert.Equal(family, step.RegistryFamilyId);
        Assert.Equal("https://huggingface.co/" + repo + "/resolve/" + revision + "/" + path, step.DownloadUrl);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(plan, type));
    }
}
