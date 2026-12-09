using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaCompanionAliasTests
{
    private static readonly MediaCompanionRegistry Registry = MediaCompanionRegistry.Shipped;
    private static readonly RegistryFamily Family = Registry.FindFamily("wan2.2-14b")!;
    private static readonly RegistryCompanion Expert = Assert.Single(Family.Companions, c => c.Role == "diffusion_model");
    private const string High = "wan2.2_t2v_high_noise_14B_fp8_scaled.safetensors";

    private static readonly MediaFamilyDetection Detection =
        new(Family.Id, Family.DisplayName, "supported", null, false, false, 1);

    private static Dictionary<string, IReadOnlyList<InstalledComfyFile>> Installed(params InstalledComfyFile[] experts) =>
        Family.Companions.ToDictionary(c => c.Folder,
            c => (IReadOnlyList<InstalledComfyFile>)(c == Expert
                ? experts : new[] { new InstalledComfyFile(c.FileName, c.Source.SizeBytes!.Value) }),
            StringComparer.Ordinal);

    private static InstalledComfyFile Lower => new(Expert.FileName.ToLowerInvariant(), Expert.Source.SizeBytes!.Value);
    private static InstalledComfyFile Upper => new(Expert.FileName.ToUpperInvariant(), Expert.Source.SizeBytes!.Value);

    private static MediaCompanionPlan Plan(params InstalledComfyFile[] experts) =>
        MediaCompanionResolver.BuildPlan("video", High, Detection, Registry, Installed(experts));

    [Fact]
    public void Ambiguous_exact_expert_aliases_block_planning_in_any_inventory_order()
    {
        foreach (InstalledComfyFile[] experts in new[] { new[] { Lower, Upper }, new[] { Upper, Lower } })
        {
            MediaCompanionPlan plan = Plan(experts);
            MediaCompanionItem item = Assert.Single(plan.Missing);
            Assert.Equal(Expert.FileName, item.FileName);
            Assert.Equal("ambiguous", item.State);
            Assert.Null(item.MatchedBy);
            Assert.Null(item.InstalledSizeBytes);
            Assert.Contains("ambiguous", plan.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.False(plan.Installable);
            Assert.NotEqual(Plan(Upper).PlanHash, plan.PlanHash);
        }
    }

    [Fact]
    public void A_unique_case_equivalent_expert_keeps_the_inventory_filename()
    {
        MediaCompanionPlan plan = Plan(Upper);
        MediaCompanionItem item = Assert.Single(plan.Companions, c => c.Role == "diffusion_model");
        Assert.Empty(plan.Missing);
        Assert.True(plan.Installable);
        Assert.Equal("exact", item.MatchedBy);
        Assert.Equal(Upper.Name, item.FileName);
    }

    [Fact]
    public void The_shipped_video_graph_is_not_mutated_for_an_ambiguous_companion()
    {
        var request = JsonNode.Parse(ConfigAssets.ReadEmbedded("wan-video-14b-api.json")!)!.AsObject();
        string before = request.ToJsonString();
        MediaDependencyException error = Assert.Throws<MediaDependencyException>(() =>
            MediaCompanionGraph.PrepareSubmissionGraph(request, "video", Detection, Registry, Installed(Upper, Lower)));

        Assert.Equal("component_ambiguous", error.Error.Reason);
        Assert.Equal(Expert.FileName, error.Error.ExpectedFileName);
        Assert.Equal("diffusion_models", error.Error.ComfyFolder);
        Assert.Equal(before, request.ToJsonString());
    }
    [Fact]
    public async Task Consent_to_an_ambiguous_plan_cannot_start_a_companion_fetch()
    {
        MediaCompanionPlan plan = Plan(Upper, Lower);
        using var remote = new HttpClient(new NoNetworkHandler());
        var fetcher = new MediaCompanionFetcher(new ModelDownloadService(remote, remote),
            Path.Combine(Path.GetTempPath(), "unused-parux-alias-" + Guid.NewGuid().ToString("N")));
        MediaCompanionFetchResult result = await fetcher.FetchAsync(plan,
            new MediaCompanionFetchRequest { Consent = true, PlanHash = plan.PlanHash, Type = "video" },
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("ambiguous", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(result.Installed);
        Assert.Null(result.FailedStep);
    }

    [Fact]
    public void A_link_does_not_count_as_the_installed_expert()
    {
        MediaCompanionPlan plan = Plan(Upper with { RegularFile = false });
        MediaCompanionItem item = Assert.Single(plan.Missing);
        Assert.Equal("ambiguous", item.State);
        Assert.False(plan.Installable);
        Assert.Contains("linked", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guided_setup_shows_the_local_refusal_without_offering_a_transfer()
    {
        const string model = "z_image_turbo_bf16.safetensors";
        const string detail = "The local companion match is ambiguous or linked.";
        var facts = new MediaSetupFacts(true, true, new HashSet<string> { model }, 1)
        {
            CompanionCheckpointName = model,
            CompanionBlockReason = detail
        };
        MediaSetupPlan setup = MediaSetupPlanner.Plan(MediaCatalogue.Shipped,
            new MediaHardware(24L << 30, 64L << 30), facts, _ => null);
        MediaSetupStep companions = Assert.Single(setup.Steps, step => step.Id == MediaSetupPlanner.CompanionsStepId);

        Assert.Equal(MediaSetupStepState.Blocked, companions.State);
        Assert.Equal(detail, companions.Detail);
        Assert.Null(companions.DownloadUrl);
        Assert.False(setup.Ready);
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An ambiguous plan must not reach a network transport.");
    }

}
