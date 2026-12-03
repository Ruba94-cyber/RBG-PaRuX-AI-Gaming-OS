using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameModDropInRestoreInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-mod-restore-list-").FullName;
    private string Exports => Path.Combine(_root, "exports");
    private string Receipts => Path.Combine(_root, "receipts");
    private string Mods => Path.Combine(_root, "Inert game", "mods");
    private string Executable => Path.Combine(_root, "Inert game", "FixtureGame.exe");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Blocked_pending_copy_is_reported_in_inventory_and_never_overwritten(bool useDirectory)
    {
        var fixture = PrepareInterruptedRestore();
        byte[] original = File.ReadAllBytes(fixture.Pending);
        byte[] replacement = original.ToArray();
        replacement[0] ^= 1; // same length, different inert bytes
        if (useDirectory)
        {
            File.Delete(fixture.Pending);
            Directory.CreateDirectory(fixture.Pending);
            File.WriteAllText(Path.Combine(fixture.Pending, "keep.txt"), "inert unrelated text");
        }
        else File.WriteAllBytes(fixture.Pending, replacement);
        string before = File.ReadAllText(fixture.ReceiptFile);

        var service = Service();
        var visible = Assert.Single(service.List());
        Assert.Equal("staged", visible.ArchiveState); // the independent final backup is still verified
        Assert.Equal("unverified", visible.State);
        Assert.Contains("manual review", visible.Advisory, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Pending, visible.Advisory, StringComparison.Ordinal);
        if (useDirectory)
            Assert.Throws<InvalidDataException>(() => service.RestoreBackup(RestoreRequest(visible)));
        else
            Assert.Throws<InvalidOperationException>(() => service.RestoreBackup(RestoreRequest(visible)));
        Assert.False(File.Exists(fixture.Receipt.InstalledFile));
        Assert.Equal(original, File.ReadAllBytes(fixture.Archive));
        Assert.Equal(before, File.ReadAllText(fixture.ReceiptFile));
        if (useDirectory)
            Assert.Equal("inert unrelated text", File.ReadAllText(Path.Combine(fixture.Pending, "keep.txt")));
        else
            Assert.Equal(replacement, File.ReadAllBytes(fixture.Pending));
    }

    [Fact]
    public void Verified_interrupted_copy_is_read_only_and_still_requires_fresh_explicit_confirmation()
    {
        var fixture = PrepareInterruptedRestore();
        byte[] original = File.ReadAllBytes(fixture.Archive);
        var service = Service();
        var visible = Assert.Single(service.List());

        Assert.Equal("backup-only", visible.State);
        Assert.Equal("staged", visible.ArchiveState);
        Assert.Contains("matching interrupted restore copy", visible.Advisory, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.Receipt.InstalledFile));
        Assert.Equal(original, File.ReadAllBytes(fixture.Pending));
        Assert.Throws<ArgumentException>(() => service.RestoreBackup(RestoreRequest(visible) with { Consent = false }));
        Assert.Equal(original, File.ReadAllBytes(fixture.Pending));

        var restored = service.RestoreBackup(RestoreRequest(visible));
        Assert.Equal("installed", restored.State);
        Assert.Equal(original, File.ReadAllBytes(restored.InstalledFile));
        Assert.Equal(original, File.ReadAllBytes(fixture.Archive));
        Assert.False(File.Exists(fixture.Pending));
    }

    [Fact]
    public void A_missing_final_backup_cannot_orphan_its_surviving_restore_stage()
    {
        var fixture = PrepareInterruptedRestore();
        string ownerCopy = Path.Combine(_root, "owner-kept-backup.data");
        File.Move(fixture.Archive, ownerCopy);
        var service = Service();

        var visible = Assert.Single(service.List());
        Assert.Equal("none", visible.ArchiveState);
        Assert.Equal("unverified", visible.State);
        Assert.Throws<InvalidOperationException>(() => service.Remove(new(visible.Id, true, true)));
        Assert.Equal(File.ReadAllBytes(ownerCopy), File.ReadAllBytes(fixture.Pending));
        Assert.True(File.Exists(fixture.ReceiptFile));
        Assert.False(File.Exists(fixture.Receipt.InstalledFile));
    }

    private sealed record Interrupted(GameModDropInReceiptDto Receipt, string ReceiptFile, string Archive, string Pending);

    private Interrupted PrepareInterruptedRestore()
    {
        Directory.CreateDirectory(Exports);
        Directory.CreateDirectory(Receipts);
        Directory.CreateDirectory(Mods);
        File.WriteAllText(Executable, "inert executable path sentinel, never run");
        string path = Path.Combine(Exports, "parux-game-texture-" + Guid.NewGuid().ToString("N") + ".zip");
        const string asset = "textures/fixture.png";
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9/xS8AAAAASUVORK5CYII=");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (Stream stream = zip.CreateEntry(asset).Open()) stream.Write(png);
            using Stream manifest = zip.CreateEntry(".parux/manifest.json").Open();
            JsonSerializer.Serialize(manifest, new
            {
                formatVersion = 1, createdBy = "PaRuX", kind = "png-overlay", title = "Inert game",
                relativeAssetPath = asset, originalSha256 = new string('a', 64), modifiedSha256 = Sha(png),
                width = 1, height = 1, changedPixels = 1, installation = "manual", hotReloadGuaranteed = false
            });
        }

        var service = Service();
        var installed = service.Install(new(path, Sha(File.ReadAllBytes(path)), Mods, true, true, Executable));
        service.StageDisable(new(installed.Id, installed.InstalledSha256, true, true));
        File.Delete(installed.InstalledFile); // only our own inert file, simulates absent live overlay
        int checks = 0;
        var stopBeforeCommit = Service(_ => ++checks >= 3);
        Assert.Throws<InvalidOperationException>(() => stopBeforeCommit.RestoreBackup(RestoreRequest(installed)));
        string pending = Assert.Single(Directory.EnumerateFiles(Mods, "*.restore.partial"));
        return new(installed, Assert.Single(Directory.EnumerateFiles(Receipts, "*.json")),
            Assert.Single(Directory.EnumerateFiles(Receipts, "*.inactive-backup")), pending);
    }

    private GameModDropInService Service(Func<string, bool>? running = null) =>
        new(() => false, Exports, Receipts, running ?? (_ => false));

    private static GameModDropInRestoreRequest RestoreRequest(GameModDropInReceiptDto receipt) =>
        new(receipt.Id, receipt.InstalledSha256, true, true);

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
