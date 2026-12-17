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
    private static readonly string[] FluxKlein = ["double_blocks.0.w", "single_blocks.0.w", "img_in.w", "txt_in.w"];
    private static readonly string[] WanVideo = ["blocks.0.w", "patch_embedding.weight", "text_embedding.w", "time_embedding.w", "head.head.w"];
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

    [Theory]
    [InlineData("image", "exact")]
    [InlineData("video", "exact")]
    [InlineData("edit", "exact")]
    [InlineData("image", "changed")]
    [InlineData("edit", "alternate")]
    [InlineData("image", "missing")]
    public async Task VerifyInstalledDiscoveryReadsOnlyTheExistingExactManagedFile(string type, string state)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-installed-");
        try
        {
            string family = type == "video" ? "wan2.2-ti2v-5b" : type == "edit" ? "flux2-klein" : "z-image";
            string[] layout = type == "video" ? WanVideo : type == "edit" ? FluxKlein : ZImage;
            var identity = Require(family, type);
            string folder = temp.CreateSubdirectory(identity.Folder).FullName;
            string other = temp.CreateSubdirectory(identity.Folder == "checkpoints" ? "diffusion_models" : "checkpoints").FullName;
            string target = Path.Combine(folder, Leaf);
            byte[] bytes = Header(layout);
            var pin = new GuidedMediaDiscoveryPin(family, Leaf, "fixture/media", new string('a', 40),
                "weights/" + Leaf, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), "apache-2.0");
            byte[] onDisk = (byte[])bytes.Clone();
            if (state == "changed") onDisk[^1] ^= 1; // Same size and valid family header, different publisher bytes.
            if (state != "missing") await File.WriteAllBytesAsync(target, onDisk);
            if (state == "alternate") await File.WriteAllBytesAsync(Path.Combine(other, Leaf), bytes);

            Task<FileStream> Verify() => GuidedMediaCheckpointIdentity.OpenInstalledDiscoveryProofAsync(
                temp.FullName, type, pin, default, isOrdinaryVolume: _ => true);
            if (state == "exact")
            {
                await using FileStream verified = await Verify();
                Assert.Equal(target, verified.Name);
                Assert.Equal(pin.SizeBytes, verified.Length);
            }
            else if (state == "changed") await Assert.ThrowsAsync<IOException>(Verify);
            else await Assert.ThrowsAsync<InvalidDataException>(Verify);

            Assert.Equal(state == "missing" ? 0 : 1, Directory.GetFiles(folder).Length);
            Assert.Equal(state == "alternate" ? 1 : 0, Directory.GetFiles(other).Length);
            if (state != "missing") Assert.Equal(onDisk, await File.ReadAllBytesAsync(target));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyExplicitInstalledPinVerificationCanSetGuidedReadiness(bool replaced)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-pin-worker-");
        try
        {
            byte[] bytes = Header(ZImage);
            string file = Path.Combine(temp.CreateSubdirectory("diffusion_models").FullName, Leaf);
            byte[] onDisk = (byte[])bytes.Clone();
            if (replaced) onDisk[^1] ^= 1;
            await File.WriteAllBytesAsync(file, onDisk);
            var pin = new GuidedMediaDiscoveryPin("z-image", Leaf, "fixture/media", new string('a', 40),
                "weights/" + Leaf, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), "apache-2.0");
            GuidedMediaDiscoveryPin currentPin = pin;
            int mainChecks = 0, companionPasses = 0;
            var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
                internet: new InternetSettingsService(temp.FullName))
            {
                PlanOverride = (_, _) => new MediaSetupPlan([
                    new("image-checkpoint", "Checkpoint", MediaSetupStepState.Done, 0, "Fixture", Leaf)
                    { DiscoveryPin = currentPin },
                    new("image-companions", "Companions", MediaSetupStepState.Done, 0, "Fixture")
                ]) { CompanionInventoryStamp = "inventory-observation" },
                StepOverride = (step, _, _) =>
                {
                    Assert.Equal("image-companions", step.Id);
                    Interlocked.Increment(ref companionPasses);
                    return Task.CompletedTask;
                },
                InstalledDiscoveryVerifyOverride = (type, reviewed, ct) =>
                {
                    Assert.Equal(pin, reviewed);
                    Interlocked.Increment(ref mainChecks);
                    return GuidedMediaCheckpointIdentity.OpenInstalledDiscoveryProofAsync(
                        temp.FullName, type, reviewed, ct, isOrdinaryVolume: _ => true);
                }
            };

            async Task WaitForWorkerAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (service.IsBusy) await Task.Delay(5, timeout.Token);
            }

            Assert.True(service.GetStatus("image", discover: true).InventoryReady);
            Assert.False(service.GetStatus("image", discover: true).Ready);
            Assert.Equal(0, mainChecks);
            _ = service.Start("image", discover: true);
            await WaitForWorkerAsync();
            Assert.Equal(1, companionPasses);
            Assert.Equal(0, mainChecks);
            Assert.False(service.GetStatus("image", discover: true).Ready);

            _ = service.Start("image", discover: true, verifyOnly: true);
            await WaitForWorkerAsync();
            var status = service.GetStatus("image", discover: true);
            Assert.Equal(!replaced, status.Ready);
            Assert.Equal(1, mainChecks);
            Assert.Equal(replaced ? 1 : 2, companionPasses);
            Assert.Equal(onDisk, await File.ReadAllBytesAsync(file));
            if (!replaced)
            {
                Assert.True(service.GetStatus("image", discover: true).Ready);
                currentPin = pin with { Revision = new string('b', 40) };
                Assert.False(service.GetStatus("image", discover: true).Ready);
                Assert.Equal(1, mainChecks);
            }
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

    [Theory]
    [InlineData("exact")]
    [InlineData("wrong-bytes")]
    [InlineData("changed-while-queued")]
    [InlineData("changed-after-verification")]
    [InlineData("changed-after-first-dependency")]
    [InlineData("legacy")]
    public async Task GuidedDependenciesRequirePreviouslyAdmittedExactInstalledFile(string mode)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-repair-");
        try
        {
            byte[] bytes = Header(ZImage);
            byte[] onDisk = (byte[])bytes.Clone();
            if (mode == "wrong-bytes") onDisk[^1] ^= 1;
            string target = Path.Combine(temp.CreateSubdirectory("diffusion_models").FullName, Leaf);
            await File.WriteAllBytesAsync(target, onDisk);
            var pin = new GuidedMediaDiscoveryPin("z-image", Leaf, "fixture/media", new string('a', 40),
                "weights/" + Leaf, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), "apache-2.0");
            var changedPin = pin with { Revision = new string('b', 40) };
            GuidedMediaDiscoveryPin current = pin;
            int mainChecks = 0, assistantSteps = 0, companionSteps = 0;
            var internet = new InternetSettingsService(temp.FullName);
            internet.SetEnabled(true);
            var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
                internet: internet)
            {
                PlanOverride = (_, workerRead) =>
                {
                    if (workerRead && mode == "changed-while-queued") current = changedPin;
                    return new MediaSetupPlan([
                        new("image-checkpoint", "Checkpoint", MediaSetupStepState.Done, 0, "Fixture", Leaf)
                        { DiscoveryPin = current },
                        new("assistant", "Assistant", assistantSteps > 0 ? MediaSetupStepState.Done : MediaSetupStepState.Pending, 0, "Fixture"),
                        new("image-companions", "Companions", companionSteps > 0 ? MediaSetupStepState.Done : MediaSetupStepState.Pending, 0, "Fixture")
                    ]) { CompanionInventoryStamp = companionSteps > 0 ? "inventory-observation" : null };
                },
                StepOverride = (step, _, _) =>
                {
                    if (step.Id == "assistant")
                    {
                        Interlocked.Increment(ref assistantSteps);
                        if (mode == "changed-after-first-dependency") current = changedPin;
                    }
                    else
                    {
                        Assert.Equal("image-companions", step.Id);
                        Interlocked.Increment(ref companionSteps);
                    }
                    return Task.CompletedTask;
                },
                InstalledDiscoveryVerifyOverride = async (type, reviewed, ct) =>
                {
                    Assert.Equal(pin, reviewed);
                    Interlocked.Increment(ref mainChecks);
                    var lease = await GuidedMediaCheckpointIdentity.OpenInstalledDiscoveryProofAsync(
                        temp.FullName, type, reviewed, ct, isOrdinaryVolume: _ => true);
                    if (mode == "changed-after-verification") current = changedPin;
                    return lease;
                }
            };

            _ = service.Start("image", discover: mode != "legacy");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (service.IsBusy) await Task.Delay(5, timeout.Token);

            Assert.Equal(mode is "changed-while-queued" or "legacy" ? 0 : 1, mainChecks);
            Assert.Equal(mode is "exact" or "legacy" or "changed-after-first-dependency" ? 1 : 0, assistantSteps);
            Assert.Equal(mode is "exact" or "legacy" ? 1 : 0, companionSteps);
            var status = service.GetStatus("image", discover: mode != "legacy");
            Assert.Equal(mode is "exact" or "legacy" ? "idle" : "failed", status.State);
            if (mode == "changed-after-first-dependency")
            {
                Assert.Contains("Remaining setup steps were not started", status.Error);
                Assert.DoesNotContain("no download was started", status.Error!, StringComparison.OrdinalIgnoreCase);
            }
            Assert.False(status.Ready);
            Assert.Equal(onDisk, await File.ReadAllBytesAsync(target));
        }
        finally { temp.Delete(true); }
    }

    private static byte[] Header(params string[] names)
    {
        int offset = 0;
        string json = "{" + string.Join(",", names.Select(name =>
        {
            int length = name == "patch_embedding.weight" ? 48 : 1;
            string shape = length == 48 ? "1,48" : "1";
            int start = offset;
            offset += length;
            return JsonSerializer.Serialize(name) + ":{\"dtype\":\"U8\",\"shape\":[" + shape + "],\"data_offsets\":["
                + start + "," + offset + "]}";
        })) + "}";
        byte[] header = Encoding.UTF8.GetBytes(json);
        byte[] file = new byte[8 + header.Length + offset];
        BinaryPrimitives.WriteUInt64LittleEndian(file, (ulong)header.Length);
        header.CopyTo(file, 8);
        return file;
    }
}
