using System;
using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Synthetic local PNG textures only. Never starts a game, model, torrent,
/// mod loader or executable. Runtime image decode needs Windows GDI+.
/// </summary>
public sealed class GameAssetModServiceTests
{
    private static byte[] Png(int width, int height, bool original)
    {
        using var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            image.SetPixel(x, y, original && (x + y) % 5 == 0
                ? Color.Transparent
                : original
                    ? Color.FromArgb(180, 40, 100, 160)
                    : Color.FromArgb(255, 200, 30, 20));
        using var output = new MemoryStream();
        image.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("game.exe")]
    [InlineData("/full/path.png")]
    [InlineData(@"C:\\windows\\temp.png")]
    [InlineData("a/../b.png")]
    [InlineData("a//b.png")]
    [InlineData(".parux/secrets.png")]
    [InlineData("readme.png:ads")]
    [InlineData("foo/config.json")]
    [InlineData("assets/symbol?.png")]
    [InlineData("assets/leading .png")]
    [InlineData("assets/con.png")]
    [InlineData("assets/LPT1.png")]
    public void Unsafe_virtual_asset_paths_are_rejected(string path)
        => Assert.Throws<ArgumentException>(() => GameAssetModService.ValidateAssetPath(path));

    [Fact]
    public void Explicit_adapter_catalog_never_claims_universal_live_patching()
    {
        var list = GameAssetModService.Adapters();
        Assert.Contains(list, x => x.Id == "generic-png-overlay");
        Assert.Contains(list, x => x.Id == "portable-config-paused");
        Assert.Contains(list, x => x.Id == "minecraft-java-skin");
        var generic = Assert.Single(list.Where(x => x.Id == "generic-png-overlay"));
        Assert.False(generic.CanDirectApply);
        Assert.False(generic.CanHotReload);
        Assert.False(generic.RequiresPausedGame);
        Assert.Equal("Manual ZIP package", generic.Delivery);
        var dropIn = Assert.Single(list.Where(x => x.Id == "zip-drop-in-owner-confirmed"));
        Assert.True(dropIn.CanDirectApply);
        Assert.False(dropIn.CanHotReload);
        Assert.False(dropIn.RequiresPausedGame);
        Assert.Contains("ONLY after", dropIn.Limitation);
    }

    [WindowsTextureFact]
    public async Task AI_texture_preview_exports_single_safe_zip_after_consent_only()
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-multi-mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string? lastPrompt = null;
            var service = new GameAssetModService(
                (prompt, _) => { lastPrompt = prompt; return Task.FromResult(Png(256, 256, false)); },
                () => false, Path.Combine(root, "bundle"));
            byte[] original = Png(64, 32, true);
            string originalPath = Path.Combine(root, "do-not-touch.png");
            File.WriteAllBytes(originalPath, original);
            var request = new GameAssetModDraftRequest("My Offline RPG",
                "assets/characters/hero_cloak.png", Convert.ToBase64String(original),
                "Green cloth with gold trim");
            GameAssetModDraftDto draft = await service.GenerateDraftAsync(request, CancellationToken.None);
            Assert.Contains("Green cloth", lastPrompt);
            Assert.Equal(64, draft.Width);
            Assert.Equal(32, draft.Height);
            Assert.True(draft.ChangedPixels > 0);
            Assert.False(Directory.Exists(Path.Combine(root, "bundle")));
            Assert.Equal(original, File.ReadAllBytes(originalPath));
            using (var before = new Bitmap(new MemoryStream(original)))
            using (var after = new Bitmap(new MemoryStream(Convert.FromBase64String(draft.PreviewPngBase64))))
            {
                for (int y = 0; y < 32; y++)
                for (int x = 0; x < 64; x++)
                    Assert.Equal(before.GetPixel(x, y).A, after.GetPixel(x, y).A);
            }

            Assert.Throws<ArgumentException>(() => service.Export(new(draft.DraftId, false)));
            Assert.Single(service.ListDrafts());
            GameAssetModExportDto exported = service.Export(new(draft.DraftId, true));
            Assert.True(File.Exists(exported.BundlePath));
            Assert.Equal(original, File.ReadAllBytes(originalPath)); // no in-game edit
            Assert.Empty(service.ListDrafts());
            Assert.Throws<InvalidOperationException>(() => service.Export(new(draft.DraftId, true)));
            using var archive = ZipFile.OpenRead(exported.BundlePath);
            Assert.Equal(2, archive.Entries.Count);
            var texture = Assert.Single(archive.Entries.Where(x =>
                x.FullName == "assets/characters/hero_cloak.png"));
            Assert.Single(archive.Entries.Where(x => x.FullName == ".parux/manifest.json"));
            using (var entry = texture.Open())
            using (var decoded = new MemoryStream())
            {
                entry.CopyTo(decoded);
                decoded.Position = 0;
                using var image = Image.FromStream(decoded);
                Assert.Equal(64, image.Width);
                Assert.Equal(32, image.Height);
            }
            using (var stream = archive.GetEntry(".parux/manifest.json")!.Open())
            using (var document = JsonDocument.Parse(stream))
            {
                Assert.Equal("manual", document.RootElement.GetProperty("installation").GetString());
                Assert.False(document.RootElement.GetProperty("hotReloadGuaranteed").GetBoolean());
                Assert.Equal("My Offline RPG", document.RootElement.GetProperty("title").GetString());
            }
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [UnsupportedTextureFact]
    public async Task Unsupported_host_never_starts_generation_for_drafts_or_restyles()
    {
        int calls = 0;
        string root = NewExportRoot();
        var service = new GameAssetModService((_, _) => { ++calls; return Task.FromResult(PngHeader()); },
            () => false, root);
        byte[] original = PngHeader();

        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.GenerateDraftAsync(Request(original), default));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.RestyleAsync(original, "blue armor", default));
        Assert.Equal(0, calls);
        Assert.Empty(service.ListDrafts());
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Validation_and_gaming_rejection_take_precedence_over_cancellation_or_platform()
    {
        var service = new GameAssetModService(UnexpectedGeneration, () => true, NewExportRoot());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        byte[] original = PngHeader();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GenerateDraftAsync(Request(original) with { OriginalPngBase64 = "bad!" }, canceled.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RestyleAsync([], "blue armor", canceled.Token));
        Assert.Contains("Gaming Mode", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GenerateDraftAsync(Request(original), canceled.Token))).Message);
        Assert.Contains("Gaming Mode", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestyleAsync(original, "blue armor", canceled.Token))).Message);
        Assert.Empty(service.ListDrafts());
    }

    [Fact]
    public async Task Caller_cancellation_precedes_platform_rejection_for_valid_input_when_not_gaming()
    {
        string root = NewExportRoot();
        var service = new GameAssetModService(UnexpectedGeneration, () => false, root);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        byte[] original = PngHeader();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GenerateDraftAsync(Request(original), canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RestyleAsync(original, "blue armor", canceled.Token));
        Assert.Empty(service.ListDrafts());
        Assert.False(Directory.Exists(root));
    }

    private static string NewExportRoot()
        => Path.Combine(Path.GetTempPath(), "parux-no-mod-" + Guid.NewGuid().ToString("N"));

    private static GameAssetModDraftRequest Request(byte[] original)
        => new("Sample Game", "textures/armor.png", Convert.ToBase64String(original), "blue armor");

    private static Task<byte[]> UnexpectedGeneration(string prompt, CancellationToken token)
        => throw new InvalidOperationException("Unexpected local generation.");

    private static byte[] PngHeader()
    {
        byte[] png = new byte[33];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(png, 0);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 64);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), 64);
        png[24] = 8;
        png[25] = 6;
        return png; // Structural IHDR fixture only; not given to a native image decoder.
    }

    private sealed class WindowsTextureFactAttribute : FactAttribute
    {
        public WindowsTextureFactAttribute()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10))
                Skip = "Requires native Windows 10 or later GDI+ texture processing.";
        }
    }

    private sealed class UnsupportedTextureFactAttribute : FactAttribute
    {
        public UnsupportedTextureFactAttribute()
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10))
                Skip = "Requires a host without Windows 10 or later texture support.";
        }
    }
}
