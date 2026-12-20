using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedImageVerificationEvidenceTests
{
    private static GuidedMediaDiscoveryPin Main => new("z-image", "fixture.safetensors", "fixture/media",
        new string('a', 40), "weights/fixture.safetensors", 256, new string('1', 64), "apache-2.0");

    [Theory]
    [InlineData("stable", true)]
    [InlineData("main-same-name-size-mtime-replaced", false)]
    [InlineData("same-companion-name-size-mtime-replaced", false)]
    [InlineData("alternate-companion", false)]
    [InlineData("companion-became-unconfirmed", false)]
    [InlineData("main-alternate-placement", false)]
    [InlineData("cancel-before-publication", false)]
    public async Task Existing_explicit_verify_seals_only_exact_current_held_main_and_companions(string scenario, bool expected)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("guided-image-proof");
        string priorRoot = PaRuXDataRoot.Path;
        try
        {
            PaRuXDataRoot.UseForTests(temp.FullName);
            var pin = Main;
            var expectedSelection = GuidedImageVerificationEvidence.Selection.Observe(pin, Plan(pin))!;
            var main = new TestLease();
            var text = new TestLease();
            int verificationReads = 0, legacyVerifies = 0, observations = 0, checkedPaths = 0;
            MediaSetupService service = null!;
            service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
                internet: new InternetSettingsService(temp.FullName))
            {
                PlanOverride = (_, _) => Ready(pin),
                StepOverride = (_, _, _) => { legacyVerifies++; return Task.CompletedTask; },
                InstalledDiscoveryVerifyOverride = (_, _, _) => throw new InvalidOperationException("The selected strong branch may not fall back or rehash."),
                ObserveGuidedImageSelectionOverride = observed =>
                {
                    Assert.Equal(pin, observed);
                    if (Interlocked.Increment(ref observations) == 1) return expectedSelection;
                    if (scenario == "main-same-name-size-mtime-replaced") main.SameFileObject = false;
                    if (scenario == "same-companion-name-size-mtime-replaced") text.SameFileObject = false;
                    if (scenario == "alternate-companion")
                        return GuidedImageVerificationEvidence.Selection.Observe(pin, Plan(pin, "alternate.safetensors"));
                    if (scenario == "companion-became-unconfirmed") return null;
                    if (scenario == "cancel-before-publication") service.Cancel("image");
                    return expectedSelection;
                },
                VerifyGuidedImageOverride = (selected, ct) => GuidedImageVerificationEvidence.Verify(temp.FullName, selected,
                    (folder, asset, domain, verifyStructure, _) =>
                    {
                        Interlocked.Increment(ref verificationReads);
                        Assert.NotEmpty(domain);
                        return asset.Name == pin.FileName
                            ? new(new string('e', 64), main)
                            : new(new string('d', 64), text);
                    }, ct, (_, _, _) =>
                    {
                        if (Interlocked.Increment(ref checkedPaths) == 3 && scenario == "main-alternate-placement")
                            throw GuidedImageVerificationEvidence.Refused();
                    })
            };
            _ = service.Start("image", discover: true, verifyOnly: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (service.IsBusy) await Task.Delay(5, timeout.Token);
            var result = service.GetStatus("image", discover: true);
            Assert.Equal(expected, result.Ready);
            Assert.Equal(expected ? "completed" : scenario == "cancel-before-publication" ? "cancelled" : "failed", result.State);
            Assert.Equal(2, verificationReads); // one approval pass per held main/companion; no fallback or poll hashing
            Assert.Equal(0, legacyVerifies);
            Assert.True(main.Disposed);
            Assert.True(text.Disposed);
            _ = service.GetStatus("image", discover: true);
            Assert.Equal(2, verificationReads);
        }
        finally
        {
            PaRuXDataRoot.UseForTests(priorRoot);
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_existing_approved_digest_pass_binds_two_observations_of_the_same_held_stream(bool sameObject)
    {
        byte[] bytes = [11, 12, 13, 14];
        var asset = new LocalDepthAsset("fixture.safetensors", bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), true);
        int stamps = 0;
        using var held = new CountingRead(bytes);
        string? receipt = LocalDepthPackStorage.VerifyHeldAsset(held, asset, "fixture-object",
            () => ++stamps == 1 || sameObject ? "fixture-object" : "different-file-object", default);
        Assert.Equal(sameObject ? "fixture-object" : null, receipt);
        Assert.Equal(2, stamps);
        Assert.Equal(bytes.Length, held.PayloadRead);
    }

    private sealed class CountingRead(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public int PayloadRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            PayloadRead += read;
            return read;
        }
    }

    private static MediaSetupPlan Ready(GuidedMediaDiscoveryPin pin) => new([
        new("image-checkpoint", "Checkpoint", MediaSetupStepState.Done, 0, "Fixture", pin.FileName) { DiscoveryPin = pin },
        new("image-companions", "Companions", MediaSetupStepState.Done, 0, "Fixture")
    ]) { CompanionInventoryStamp = "same-size-and-write-time" };

    private static MediaCompanionPlan Plan(GuidedMediaDiscoveryPin pin, string companion = "encoder.safetensors") =>
        new()
        {
            Type = "image", MainFileName = pin.FileName, FamilyId = pin.RegistryFamily, Support = "supported",
            Companions = [new()
            {
                State = "installed", Fetchable = true, PinnedSizeBytes = 32, InstalledSizeBytes = 32,
                Role = "text_encoder", Folder = "text_encoders", FileName = companion, ClipType = "lumina2",
                Repository = "fixture/companions", RepositoryPath = "files/" + companion, Revision = new string('b', 40),
                Sha256 = new string('2', 64)
            }]
        };

    private sealed class TestLease : LocalDepthPackStorage.IReviewedAssetLease
    {
        internal bool SameFileObject = true;
        internal bool Disposed;
        public bool StillMatches() => SameFileObject && !Disposed;
        public void Dispose() => Disposed = true;
    }
}
