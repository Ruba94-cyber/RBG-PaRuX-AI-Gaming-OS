using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoStartImageAdmissionTests
{
    private static MediaCheckpointEffective Checkpoint(string family, string template, bool overridden = true) =>
        new("video", template, "fixture.safetensors", overridden, Array.Empty<string>(), null, FamilyId: family);

    private static MediaJobRequest WithImage() => new()
    {
        Type = "video", Prompt = "Move the camera back slowly", Width = 1280, Height = 720,
        SourceImageBase64 = Convert.ToBase64String(StartImageFixtures.Png(1280, 720))
    };

    [Fact]
    public void Text_only_checkpoint_rejects_start_image_before_queue_or_generation()
    {
        var jobs = new MediaJobService(null!, null, generateOverride: (_, _, _) =>
            throw new InvalidOperationException("The refused request must never reach generation."))
        {
            VideoStartImageCheckpointOverride = () => Checkpoint("wan2.2-14b", "wan-video-14b-api.json")
        };

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => jobs.Create(WithImage()));
        Assert.Contains("text-to-video only", failure.Message);
        Assert.Empty(jobs.List());
    }

    [Theory]
    [InlineData("wan2.2-ti2v-5b", "wan-video-smoke-api.json")]
    [InlineData("ltx-video", "ltxv-t2v-api.json")]
    public async Task Supported_start_image_models_admit_the_selected_work_without_substitution(string family, string template)
    {
        var recorded = new TaskCompletionSource<MediaJobRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = new MediaJobService(null!, null, generateOverride: (request, _, _) =>
        {
            recorded.SetResult(request);
            return Task.FromResult(new MediaAsset { MediaType = "video/mp4" });
        })
        {
            VideoStartImageCheckpointOverride = () => Checkpoint(family, template)
        };
        MediaJobRequest expected = WithImage();

        MediaJobStatus admitted = jobs.Create(expected);
        Assert.Same(expected, await recorded.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(jobs.List(), status => status.Id == admitted.Id);
    }

    [Fact]
    public void Unknown_override_cannot_inherit_the_built_in_start_image_graph_by_template_name()
    {
        MediaCheckpointEffective unknown = Checkpoint("unknown-family", "wan-video-smoke-api.json");
        Assert.Throws<InvalidDataException>(() => VideoFamilyContracts.RequireStartImageCheckpoint(unknown));
        Assert.Throws<InvalidDataException>(() => VideoFamilyContracts.RequireStartImageCheckpoint(unknown with { FamilyId = null }));
    }

    [Theory]
    [InlineData("text-to-video")]
    [InlineData("image-to-video")]
    public void Discovered_single_expert_does_not_replace_the_curated_paired_wan14b_entry(string tag)
    {
        RegistryFamily paired = VideoFamilyContracts.RegistryFamilyOf(VideoFamilyContracts.Wan14B);
        Assert.Null(MediaDiscoveryPolicy.ResolveCapability(paired, tag));
        Assert.Equal("video.generate", MediaDiscoveryPolicy.ResolveCapability(
            VideoFamilyContracts.RegistryFamilyOf(VideoFamilyContracts.Wan), tag));

        var cached = new MediaDiscoveryCatalog
        {
            Candidates = new List<MediaDiscoveredCandidate>
            {
                new()
                {
                    RegistryFamilyId = paired.Id, RepoId = "fixture/wan", FileName = "unpaired.safetensors",
                    Capability = "video.generate", Lane = "standard", Key = "unpaired",
                    Path = "unpaired.safetensors", Downloads = long.MaxValue, SizeBytes = 10L << 30
                }
            }
        };
        MediaCatalogue merged = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, cached, MediaCompanionRegistry.Shipped);
        Assert.Null(merged.FindByFileName("unpaired.safetensors"));
        var curated = Assert.Single(merged.Families.Where(family => family.RegistryFamily == paired.Id));
        Assert.False(curated.AutoSelect);
        Assert.NotEmpty(curated.Variants[0].AdditionalFiles);
    }
}
