using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameModDropInExecutableInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-mod-game-binding-").FullName;
    private string Exports => Path.Combine(_root, "exports");
    private string Receipts => Path.Combine(_root, "receipts");
    private string Mods => Path.Combine(_root, "Fixture Game", "mods");
    private string Executable => Path.Combine(_root, "Fixture Game", "ExamplePlayer.exe");
    private string MovedExecutable => Path.Combine(_root, "Fixture Game", "ExamplePlayer-renamed.exe");

    [Fact]
    public void Installed_overlay_is_not_actionable_after_the_game_file_moves_and_recovers_when_it_returns()
    {
        var service = Service();
        var item = Install(service);
        byte[] before = File.ReadAllBytes(item.InstalledFile);
        File.Move(Executable, MovedExecutable);
        string receiptPath = Assert.Single(Directory.GetFiles(Receipts));
        byte[] receiptBytes = File.ReadAllBytes(receiptPath);

        // Inventory checks the exact file binding but must not inspect live processes.
        var inventory = Service(_ => throw new InvalidOperationException("Inventory must not query a live process."));
        var unverified = Assert.Single(inventory.List());
        Assert.Equal("unverified", unverified.State);
        Assert.Equal("none", unverified.ArchiveState);
        Assert.Contains("unavailable or unsafe", unverified.Advisory, StringComparison.Ordinal);
        Assert.DoesNotContain(Executable, unverified.Advisory, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => service.Remove(new(item.Id, true, true)));
        Assert.Throws<InvalidOperationException>(() => service.StageDisable(ArchiveRequest(item)));
        Assert.Equal(before, File.ReadAllBytes(item.InstalledFile));
        Assert.Equal(receiptBytes, File.ReadAllBytes(receiptPath));

        File.Move(MovedExecutable, Executable);
        Assert.Equal("installed", Assert.Single(inventory.List()).State);
        Assert.Equal(before, File.ReadAllBytes(item.InstalledFile));
    }

    [Fact]
    public void Independent_archive_stays_verified_but_restore_is_not_offered_when_the_game_file_is_missing()
    {
        var service = Service();
        var item = Install(service);
        service.StageDisable(ArchiveRequest(item));
        string backup = Assert.Single(Directory.GetFiles(Receipts, "*.inactive-backup"));
        byte[] before = File.ReadAllBytes(backup);
        File.Delete(item.InstalledFile); // inert local fixture only
        File.Move(Executable, MovedExecutable);

        var result = Assert.Single(Service().List());
        Assert.Equal("unverified", result.State);
        Assert.Equal("staged", result.ArchiveState);
        Assert.Throws<InvalidOperationException>(() => service.RestoreBackup(new(item.Id, item.InstalledSha256, true, true)));
        Assert.False(File.Exists(item.InstalledFile));
        Assert.Empty(Directory.EnumerateFiles(Mods, "*.restore.partial"));
        Assert.Equal(before, File.ReadAllBytes(backup));

        File.Move(MovedExecutable, Executable);
        Assert.Equal("backup-only", Assert.Single(Service().List()).State);
        Assert.Throws<ArgumentException>(() => service.RestoreBackup(new(item.Id, item.InstalledSha256, false, true)));
        var restored = service.RestoreBackup(new(item.Id, item.InstalledSha256, true, true));
        Assert.Equal("installed", restored.State);
        Assert.Equal(before, File.ReadAllBytes(restored.InstalledFile));
        Assert.Equal(before, File.ReadAllBytes(backup));
    }

    private GameModDropInReceiptDto Install(GameModDropInService service)
    {
        Directory.CreateDirectory(Exports);
        Directory.CreateDirectory(Receipts);
        Directory.CreateDirectory(Mods);
        File.WriteAllText(Executable, "inert file-path sentinel, never executed");
        string path = Path.Combine(Exports, "parux-game-texture-" + Guid.NewGuid().ToString("N") + ".zip");
        const string asset = "textures/inert.png";
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9/xS8AAAAASUVORK5CYII=");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (Stream stream = zip.CreateEntry(asset).Open()) stream.Write(png);
            using Stream manifest = zip.CreateEntry(".parux/manifest.json").Open();
            JsonSerializer.Serialize(manifest, new
            {
                formatVersion = 1, createdBy = "PaRuX", kind = "png-overlay", title = "Fixture Game",
                relativeAssetPath = asset, originalSha256 = new string('a', 64), modifiedSha256 = Sha(png),
                width = 1, height = 1, changedPixels = 1, installation = "manual", hotReloadGuaranteed = false
            });
        }
        return service.Install(new(path, Sha(File.ReadAllBytes(path)), Mods, true, true, Executable));
    }

    private GameModDropInService Service(Func<string, bool>? running = null) =>
        new(() => false, Exports, Receipts, running ?? (_ => false));

    private static GameModDropInArchiveRequest ArchiveRequest(GameModDropInReceiptDto receipt) =>
        new(receipt.Id, receipt.InstalledSha256, true, true);

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
