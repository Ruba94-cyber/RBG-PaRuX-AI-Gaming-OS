using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalCutoutModelImportTests
{
    private static readonly byte[] Bytes = [0x08, 0x02, 0x70, 0x01, 0x12, 0xc3, 0x1d];
    private static LocalDepthAsset Fixture => new("synthetic.onnx", Bytes.Length,
        Convert.ToHexStringLower(SHA256.HashData(Bytes)), IsLfs: true);

    [Fact]
    public void The_fixed_desktop_import_and_the_existing_cutout_engine_use_the_same_pin()
    {
        Assert.Equal(CutoutModel.FileName, LocalCutoutModelPin.Asset.Name);
        Assert.Equal(CutoutModel.Bytes, LocalCutoutModelPin.Asset.Length);
        Assert.Equal(CutoutModel.Sha256, LocalCutoutModelPin.Asset.Digest);
        Assert.True(LocalCutoutModelPin.Asset.IsLfs);
        Assert.Equal(Path.GetFullPath(new CutoutService().ModelPath), Path.GetFullPath(LocalCutoutModelPin.ManagedPath));
    }

    [Theory]
    [InlineData("exact", true, 1)]
    [InlineData("wrong-digest", false, 0)]
    [InlineData("dirty-stage", false, 0)]
    [InlineData("changed-stage", false, 0)]
    [InlineData("occupied", false, 1)]
    [InlineData("truncated", false, 0)]
    [InlineData("oversized", false, 0)]
    [InlineData("wrong-digest-type", false, 0)]
    [InlineData("outside-bound", false, 0)]
    public void A_confirmed_copy_requires_two_exact_content_checks_and_create_only_publication(string scenario, bool expected,
        int expectedPublishCalls)
    {
        byte[] source = Bytes.ToArray();
        using var stage = new MutableStage();
        var asset = Fixture;
        if (scenario == "truncated") source = source[..^1];
        if (scenario == "oversized") source = [..source, 0x33];
        if (scenario == "wrong-digest") asset = asset with { Digest = new string('b', 64) };
        if (scenario == "wrong-digest-type") asset = asset with { IsLfs = false };
        if (scenario == "outside-bound") asset = asset with { Length = LocalCutoutModelPin.Bytes + 1 };
        if (scenario == "dirty-stage") { stage.WriteByte(0x20); stage.Position = 0; }
        if (scenario == "changed-stage") stage.DuringFlush = () =>
        {
            stage.Position = 1;
            stage.WriteByte(0x22);
        };
        using var original = new MemoryStream(source, writable: false);
        byte[] preexisting = [0x12, 0x14];
        using var directory = new Scratch();
        string destination = Path.Combine(directory.Path, "asset.onnx");
        if (scenario == "occupied") File.WriteAllBytes(destination, preexisting);
        int publishCalls = 0;
        bool applied = LocalDepthPackStorage.VerifyAndPublishCutoutLeaf(original, stage, asset, () =>
        {
            publishCalls++;
            using var recorded = new MemoryStream(stage.ToArray(), writable: false);
            try
            {
                using var output = new FileStream(destination, FileMode.CreateNew);
                recorded.CopyTo(output);
            }
            catch (IOException) { return false; }
            return true;
        }, CancellationToken.None);
        Assert.Equal(expected, applied);
        Assert.Equal(expectedPublishCalls, publishCalls);
        Assert.Equal(source, original.ToArray());
        if (scenario == "occupied") Assert.Equal(preexisting, File.ReadAllBytes(destination));
        else if (expected) Assert.Equal(Bytes, File.ReadAllBytes(destination));
        else Assert.False(File.Exists(destination));
    }

    [Fact]
    public void A_late_cancellation_cannot_publish_the_staging_copy()
    {
        using var token = new CancellationTokenSource();
        using var original = new MemoryStream(Bytes, writable: false);
        using var stage = new MutableStage { DuringFlush = token.Cancel };
        Assert.ThrowsAny<OperationCanceledException>(() => LocalDepthPackStorage.VerifyAndPublishCutoutLeaf(
            original, stage, Fixture, () => throw new InvalidOperationException("Publication after retirement."), token.Token));
        Assert.Equal(Bytes, original.ToArray());
    }

    [Theory]
    [InlineData("idle", "cutout", true, false, false, true)]
    [InlineData("blocked", "cutout", true, false, false, true)]
    [InlineData("failed", "cutout", true, false, false, true)]
    [InlineData("cancelled", "cutout", true, false, false, true)]
    [InlineData("waiting", "cutout", true, false, false, false)]
    [InlineData("queued", "cutout", true, false, false, false)]
    [InlineData("running", "cutout", true, false, false, false)]
    [InlineData("idle", "music", true, false, false, false)]
    [InlineData("idle", "cutout", false, false, false, false)]
    [InlineData("idle", "cutout", true, true, false, false)]
    [InlineData("idle", "cutout", true, false, true, false)]
    public void Only_the_exact_idle_missing_cutout_capability_can_offer_an_explicit_import(
        string phase, string type, bool knownMissing, bool ready, bool inventory, bool expected)
    {
        var status = new MediaSetupStatus
            { State = phase, LocalCutoutModelImportAvailable = knownMissing, Ready = ready, InventoryReady = inventory };
        Assert.Equal(expected, MediaSetupPresenter.CanLocateLocalCutoutModel(type, status));
    }

    private sealed class MutableStage : MemoryStream
    {
        internal Action? DuringFlush { get; set; }
        public override void Flush() => DuringFlush?.Invoke();
    }

    private sealed class Scratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("parux-cutout-fixture-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
