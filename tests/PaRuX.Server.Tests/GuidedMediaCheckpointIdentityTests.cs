using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedMediaCheckpointIdentityTests
{
    private static readonly string[] ZImage = ["noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w"];
    private static readonly string[] Sdxl = ["model.diffusion_model.input_blocks.0.w", "conditioner.embedders.0.transformer.w", "conditioner.embedders.1.model.w"];
    private const string Leaf = "fixture.safetensors";

    private static GuidedMediaCheckpointIdentity Require(string? family, string type = "image", string name = Leaf) =>
        GuidedMediaCheckpointIdentity.Require(family, name, type, MediaCompanionRegistry.Shipped);

    [Theory]
    [InlineData("z-image", "diffusion_models")]
    [InlineData("sdxl", "checkpoints")]
    public async Task Valid_pinned_checkpoint_reuses_the_same_ordinary_verified_header_handle(string family, string folder)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-loader-");
        try
        {
            var identity = Require(family);
            Assert.Equal(folder, identity.Folder);
            string path = Path.Combine(temp.FullName, Leaf);
            byte[] bytes = Header(family == "sdxl" ? Sdxl : ZImage);
            await File.WriteAllBytesAsync(path, bytes);
            Stream? observed = null;
            await using FileStream? proof = await MediaCheckpointPlacement.OpenVerifiedFileAsync(path, bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), default, stream =>
                {
                    Assert.Equal(0L, stream.Position);
                    identity.RequireHeader(stream);
                    observed = stream;
                });
            Assert.Same(proof, observed);
            Assert.True(proof!.CanRead);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task Guided_copy_publishes_only_the_verified_file_and_preserves_its_source()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-loader-");
        try
        {
            string source = Path.Combine(temp.FullName, Leaf);
            string destination = Path.Combine(temp.FullName, "installed", Leaf);
            byte[] bytes = Header(ZImage);
            await File.WriteAllBytesAsync(source, bytes);
            await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), default, Require("z-image").RequireHeader);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!)));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("other-supported-family")]
    [InlineData("malformed")]
    [InlineData("unknown")]
    public async Task Matching_hash_alone_does_not_publish_a_different_or_malformed_loader(string failure)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-loader-");
        try
        {
            string source = Path.Combine(temp.FullName, Leaf);
            string destination = Path.Combine(temp.FullName, "installed", Leaf);
            byte[] bytes = failure switch
            {
                "other-supported-family" => Header(Sdxl),
                "unknown" => Header("unknown.weight"),
                _ => [1, 2, 3]
            };
            await File.WriteAllBytesAsync(source, bytes);
            var identity = Require("z-image");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, bytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(bytes)), default, identity.RequireHeader));
            Assert.False(File.Exists(destination));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(destination)!));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("same-name-other-root")]
    [InlineData("case-alias")]
    public void A_same_name_or_case_alias_cannot_select_a_different_loader_location(string conflict)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-loader-");
        try
        {
            string expected = temp.CreateSubdirectory("checkpoints").FullName;
            string other = temp.CreateSubdirectory("diffusion_models").FullName;
            var identity = Require("sdxl");
            if (conflict == "case-alias")
                File.WriteAllBytes(Path.Combine(expected, Leaf.ToUpperInvariant()), [1]);
            else
            {
                File.WriteAllBytes(Path.Combine(expected, Leaf), [1]);
                File.WriteAllBytes(Path.Combine(other, Leaf), [2]);
            }
            Assert.Throws<InvalidDataException>(() =>
                identity.RequireUnambiguousLoaderPaths(expected, other, requireExisting: true));
            if (conflict == "same-name-other-root")
            {
                Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(other, Leaf)));
                File.Delete(Path.Combine(other, Leaf));
                identity.RequireUnambiguousLoaderPaths(expected, other, requireExisting: true);
            }
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task Wrong_pinned_bytes_never_reach_the_header_validation()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-loader-");
        try
        {
            string path = Path.Combine(temp.FullName, Leaf);
            byte[] bytes = Header(ZImage);
            await File.WriteAllBytesAsync(path, bytes);
            bool inspected = false;
            await Assert.ThrowsAsync<IOException>(() => MediaCheckpointPlacement.OpenVerifiedFileAsync(
                path, bytes.Length, new string('0', 64), default, _ => inspected = true));
            Assert.False(inspected);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void Only_the_exact_supported_registry_family_for_the_requested_graph_resolves()
    {
        Assert.Throws<InvalidDataException>(() => Require(null));
        Assert.Throws<InvalidDataException>(() => Require("qwen-image", "video"));
        Assert.Throws<InvalidDataException>(() => Require("z-image", name: "test.gguf"));
        Assert.Throws<InvalidDataException>(() => Require("qwen-image-edit", "edit"));
        Assert.Equal("qwen-image", Require("qwen-image", "edit").FamilyId);
        Assert.Equal("wan2.2-14b", Require("wan2.2-14b", "video").FamilyId);
    }

    [Fact]
    public void Owner_offer_token_cannot_be_reused_for_another_registry_graph()
    {
        var step = new MediaSetupStep(MediaSetupPlanner.CheckpointStepId, "Fixture", MediaSetupStepState.Pending,
            1, "Fixture", Leaf, FamilyId: "catalogue-family", RegistryFamilyId: "z-image");
        Assert.NotEqual(MediaSetupPlanner.CheckpointOfferToken(new MediaSetupPlan([step]), "image"),
            MediaSetupPlanner.CheckpointOfferToken(new MediaSetupPlan([step with { RegistryFamilyId = "qwen-image" }]), "image"));
    }

    [Fact]
    public void Reviewed_override_compare_and_set_preserves_later_owner_changes_and_other_roles()
    {
        WithOverrideFixture(path =>
        {
            File.WriteAllText(path, """{"image":"previous.safetensors","video":"keep-video.safetensors"}""");
            var prior = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            Assert.Equal("previous.safetensors", prior.Value);
            Assert.Equal("previous.safetensors", LocalAiPaths.GetMediaCheckpointOverride("image")); // readonly, not a new epoch
            Assert.True(LocalAiPaths.TryCommitGuidedMediaOverride("image", Leaf, prior, default));
            Assert.Equal("keep-video.safetensors", LocalAiPaths.GetMediaCheckpointOverride("video"));
            Assert.Equal(Leaf, LocalAiPaths.GetMediaCheckpointOverride("image"));
            Assert.False(LocalAiPaths.TryCommitGuidedMediaOverride("image", "not-admitted.safetensors", prior, default));
            Assert.Equal(Leaf, LocalAiPaths.GetMediaCheckpointOverride("image"));

            // A different Core process could write outside the current process gate. At least
            // an already-observable external edit cannot be overwritten by this old snapshot.
            var pending = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            File.WriteAllText(path, """{"image":"owner-new.safetensors","video":"keep-video.safetensors"}""");
            Assert.False(LocalAiPaths.TryCommitGuidedMediaOverride("image", Leaf, pending, default));
            Assert.Contains("owner-new.safetensors", File.ReadAllText(path));
        });
    }

    [Fact]
    public void A_same_process_owner_choice_changed_away_and_back_retires_the_original_epoch()
    {
        WithOverrideFixture(path =>
        {
            const string original = "previous.safetensors";
            File.WriteAllText(path, """{"image":"previous.safetensors"}""");
            var old = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            Assert.True(LocalAiPaths.TryCommitGuidedMediaOverride("image", "intermediate.safetensors", old, default));
            var changed = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            Assert.True(LocalAiPaths.TryCommitGuidedMediaOverride("image", original, changed, default));
            Assert.False(LocalAiPaths.TryCommitGuidedMediaOverride("image", Leaf, old, default));
            Assert.Equal(original, LocalAiPaths.GetMediaCheckpointOverride("image"));
        });
    }

    [Fact]
    public void Unreadable_override_never_falls_back_to_an_empty_or_cached_selection()
    {
        WithOverrideFixture(path =>
        {
            var prior = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            Assert.Null(prior.Value);
            foreach (string invalid in new[] { "{", """{"image":"a.safetensors","image":"b.safetensors"}""",
                """{"IMAGE":"current.safetensors"}""" })
            {
                File.WriteAllText(path, invalid);
                Assert.Null(LocalAiPaths.ReadGuidedMediaOverride("image"));
                Assert.False(LocalAiPaths.TryCommitGuidedMediaOverride("image", Leaf, prior, default));
                Assert.Equal(invalid, File.ReadAllText(path));
            }
        });
    }

    [Fact]
    public void Cancelled_final_override_commit_does_not_change_config()
    {
        WithOverrideFixture(path =>
        {
            const string original = """{"image":"previous.safetensors"}""";
            File.WriteAllText(path, original);
            var prior = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() => LocalAiPaths.TryCommitGuidedMediaOverride("image", Leaf, prior, cts.Token));
            Assert.Equal(original, File.ReadAllText(path));
        });
    }

    [Fact]
    public void Same_family_header_variants_do_not_change_companion_sources_or_installability()
    {
        var registry = MediaCompanionRegistry.Shipped;
        using var header = new MemoryStream(Header(ZImage));
        MediaFamilyDetection verified = Require("z-image").ReadRequiredHeader(header);
        var alternativeShape = verified with
        {
            EmbedsTextEncoder = !verified.EmbedsTextEncoder,
            EmbedsVae = !verified.EmbedsVae,
            TensorCount = verified.TensorCount + 1
        };
        var inventory = new Dictionary<string, IReadOnlyList<InstalledComfyFile>>();
        var pinned = MediaCompanionResolver.BuildPlan("image", Leaf, verified, registry, inventory);
        var alternative = MediaCompanionResolver.BuildPlan("image", Leaf, alternativeShape, registry, inventory);
        Assert.NotEmpty(pinned.Companions);
        Assert.Equal(pinned.PlanHash, alternative.PlanHash);
        Assert.Equal(pinned.Installable, alternative.Installable);
        Assert.Equal(pinned.Companions.Select(c => (c.Role, c.Folder, c.FileName, c.Repository, c.RepositoryPath, c.Revision, c.Sha256)),
            alternative.Companions.Select(c => (c.Role, c.Folder, c.FileName, c.Repository, c.RepositoryPath, c.Revision, c.Sha256)));
    }

    [Fact]
    public void A_late_tuning_observer_cannot_fail_an_already_committed_guided_selection()
    {
        WithOverrideFixture(path =>
        {
            var prior = Assert.IsType<LocalAiPaths.GuidedMediaOverrideSnapshot>(LocalAiPaths.ReadGuidedMediaOverride("image"));
            Assert.True(LocalAiPaths.TryCommitGuidedMediaOverride("image", Leaf, prior, default));
            int notifications = 0;
            MediaSetupService.NotifyAfterGuidedCheckpointCommit(() =>
            {
                notifications++;
                throw new InvalidOperationException("Inert tuning/Trace callback failure.");
            });
            Assert.Equal(1, notifications);
            Assert.Equal(Leaf, LocalAiPaths.GetMediaCheckpointOverride("image"));
            Assert.Contains(Leaf, File.ReadAllText(path));
        });
    }

    private static void WithOverrideFixture(Action<string> test)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-override-");
        string prior = PaRuX.Contracts.PaRuXDataRoot.Path;
        try
        {
            PaRuX.Contracts.PaRuXDataRoot.UseForTests(temp.FullName);
            test(Path.Combine(temp.FullName, "media-checkpoint-overrides.json"));
        }
        finally
        {
            PaRuX.Contracts.PaRuXDataRoot.UseForTests(prior);
            temp.Delete(true);
        }
    }

    private static byte[] Header(params string[] names)
    {
        string json = "{" + string.Join(",", names.Select((name, i) =>
            JsonSerializer.Serialize(name) + ":{\"dtype\":\"U8\",\"shape\":[1],\"data_offsets\":[" + i + "," + (i + 1) + "]}")) + "}";
        byte[] header = Encoding.UTF8.GetBytes(json);
        byte[] file = new byte[8 + header.Length + names.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(file, (ulong)header.Length);
        header.CopyTo(file, 8);
        return file;
    }
}
