using System;
using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Offline, inert images only. Real local generation/GPU inference, Minecraft UV
/// correctness and actual skin import require Windows and user acceptance.
/// </summary>
public sealed class GameSkinStudioServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "parux-skin-tests-" + Guid.NewGuid().ToString("N"));

    public GameSkinStudioServiceTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static byte[] InertPng()
    {
        using var bitmap = new Bitmap(128, 128, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
            graphics.Clear(Color.FromArgb(255, 15, 55, 95));
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    [WindowsSkinFact]
    public async Task Draft_is_local_preview_only_and_export_is_explicit_and_single_use()
    {
        byte[] fixture = InertPng();
        string? observedPrompt = null;
        var service = new GameSkinStudioService(
            (p, _) => { observedPrompt = p; return Task.FromResult(fixture); },
            () => false, Path.Combine(_root, "exports"));
        var draft = await service.GenerateDraftAsync(
            new GameSkinDraftRequest("green explorer", "slim"), CancellationToken.None);
        Assert.Contains("green explorer", observedPrompt);
        Assert.Contains("UV ATLAS", observedPrompt);
        Assert.False(File.Exists(Path.Combine(_root, "exports", draft.DraftId + ".png")));
        Assert.Single(service.ListDrafts());

        byte[] image = Convert.FromBase64String(draft.PngBase64);
        using (var bitmap = Image.FromStream(new MemoryStream(image)))
        {
            Assert.Equal(64, bitmap.Width);
            Assert.Equal(64, bitmap.Height);
        }
        Assert.Throws<ArgumentException>(() => service.Export(new(draft.DraftId, false)));
        Assert.Single(service.ListDrafts());

        GameSkinExportDto exported = service.Export(new(draft.DraftId, true));
        Assert.Equal("slim", exported.ArmStyle);
        Assert.StartsWith(Path.Combine(_root, "exports"), exported.FilePath);
        Assert.True(File.Exists(exported.FilePath));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant(), exported.Sha256);
        Assert.Equal(image, File.ReadAllBytes(exported.FilePath));
        Assert.Empty(service.ListDrafts());
        Assert.Throws<InvalidOperationException>(() => service.Export(new(draft.DraftId, true)));
    }

    [Fact]
    public async Task Invalid_input_and_active_gaming_cannot_generate_or_export()
    {
        int generated = 0;
        var service = new GameSkinStudioService(
            (_, _) => { generated++; return Task.FromResult(SkinHeader()); },
            () => true, Path.Combine(_root, "blocked"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GenerateDraftAsync(new GameSkinDraftRequest("", "classic"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GenerateDraftAsync(new GameSkinDraftRequest("player", "arbitrary"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GenerateDraftAsync(new GameSkinDraftRequest("player", "classic"), CancellationToken.None));
        Assert.Equal(0, generated);
        Assert.False(Directory.Exists(Path.Combine(_root, "blocked")));
    }

    [UnsupportedSkinFact]
    public async Task Unsupported_host_cannot_generate_skin_draft()
    {
        var (service, calls, outputRoot) = InertService();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
            service.GenerateDraftAsync(new("green explorer", "slim"), default));
        Assert.Equal(0, calls());
        Assert.Empty(service.ListDrafts());
        Assert.False(Directory.Exists(outputRoot));
    }

    [UnsupportedSkinFact]
    public async Task Unsupported_host_cannot_generate_material_for_recolour()
    {
        var (service, calls, outputRoot) = InertService();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
            service.RestyleDraftAsync(RestyleRequest(), default));
        Assert.Equal(0, calls());
        Assert.Empty(service.ListDrafts());
        Assert.False(Directory.Exists(outputRoot));
    }

    [Fact]
    public async Task Existing_validation_gaming_and_cancellation_precede_platform_rejection()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var (gaming, gamingCalls, _) = InertService(gaming: true);
        var (idle, idleCalls, _) = InertService();
        await Assert.ThrowsAsync<ArgumentException>(() => gaming.GenerateDraftAsync(new("", "slim"), stop.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            gaming.RestyleDraftAsync(RestyleRequest() with { OriginalPngBase64 = "bad!" }, stop.Token));
        Assert.Contains("Gaming Mode", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gaming.GenerateDraftAsync(new("green explorer", "slim"), stop.Token))).Message);
        Assert.Contains("Gaming Mode", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gaming.RestyleDraftAsync(RestyleRequest(), stop.Token))).Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            idle.GenerateDraftAsync(new("green explorer", "slim"), stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            idle.RestyleDraftAsync(RestyleRequest(), stop.Token));
        Assert.Equal(0, gamingCalls());
        Assert.Equal(0, idleCalls());
    }

    private (GameSkinStudioService Service, Func<int> Calls, string OutputRoot) InertService(bool gaming = false)
    {
        int calls = 0;
        string outputRoot = Path.Combine(_root, "never-exported");
        var service = new GameSkinStudioService((_, _) =>
        {
            calls++;
            return Task.FromResult(SkinHeader());
        }, () => gaming, outputRoot);
        return (service, () => calls, outputRoot);
    }

    private static GameSkinRestyleRequest RestyleRequest()
        => new(Convert.ToBase64String(SkinHeader()), "green linen", "torso", "slim");

    private static byte[] SkinHeader()
    {
        // Header-only input, padded to the existing 100-byte baseline threshold. Never decoded.
        byte[] png = new byte[100];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(png, 0);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), 64);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), 64);
        png[24] = 8;
        png[25] = 6;
        return png;
    }

    private sealed class WindowsSkinFactAttribute : FactAttribute
    {
        public WindowsSkinFactAttribute()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10))
                Skip = "Requires native Windows 10 or later GDI+ skin processing.";
        }
    }

    private sealed class UnsupportedSkinFactAttribute : FactAttribute
    {
        public UnsupportedSkinFactAttribute()
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10))
                Skip = "Requires a host without Windows 10 or later skin processing.";
        }
    }

    [WindowsSkinFact]
    public async Task Invalid_generated_image_cannot_be_saved_or_return_success()
    {
        var service = new GameSkinStudioService(
            (_, _) => Task.FromResult(new byte[] { 1, 2, 3, 4 }),
            () => false, Path.Combine(_root, "bad"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.GenerateDraftAsync(new GameSkinDraftRequest("robot", "classic"),
                CancellationToken.None));
        Assert.Empty(service.ListDrafts());
        Assert.False(Directory.Exists(Path.Combine(_root, "bad")));
    }
}
