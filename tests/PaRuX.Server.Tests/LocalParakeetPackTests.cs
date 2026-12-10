using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalParakeetPackTests
{
    [Fact]
    public void Manifest_projects_the_same_exact_six_pins_used_by_local_verification()
    {
        string manifest = LocalParakeetPack.RenderPythonManifest();
        Assert.Contains("_STT_REPO = 'nvidia/parakeet-tdt-0.6b-v3'\n", manifest);
        Assert.Contains("_STT_COMPATIBILITY_REVISION = '541d1f99c6b0c3cd0b11a95167540bb8edefd82b'\n", manifest);

        Assert.Equal(6, LocalParakeetPack.Assets.Count);
        Assert.Equal(6, LocalParakeetPack.Assets.Select(asset => asset.Name).Distinct(StringComparer.Ordinal).Count());
        foreach (var asset in LocalParakeetPack.Assets)
        {
            string kind = asset.IsLfs ? "sha256" : "git-blob";
            Assert.Contains(FormattableString.Invariant($"'{asset.Name}': ({asset.Length}, '{kind}', '{asset.Digest}'),\n"), manifest);
            Assert.Equal(asset.IsLfs ? 64 : 40, asset.Digest.Length);
        }
        var weights = Assert.Single(LocalParakeetPack.Assets, asset => asset.IsLfs);
        Assert.Equal("model.safetensors", weights.Name);
        Assert.Equal(2508311120L, weights.Length);
        Assert.Equal(weights, LocalParakeetPack.Assets[^1]);
    }

    [Fact]
    public void Manual_checklist_contains_only_the_shared_publisher_identity_and_expected_basenames()
    {
        string[] lines = LocalParakeetPack.RenderVerificationChecklist().Split('\n');

        Assert.Equal(LocalParakeetPack.Assets.Count + 2, lines.Length);
        Assert.Equal(LocalParakeetPack.Repository, lines[0]);
        Assert.Equal(LocalParakeetPack.Revision, lines[1]);
        Assert.Equal(LocalParakeetPack.Assets.Select(a => a.Name), lines.Skip(2));
        Assert.All(lines.Skip(2), name => Assert.DoesNotContain("/", name, StringComparison.Ordinal));
        Assert.All(lines, line => Assert.DoesNotContain("\\", line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Verification_honors_cancelled_picker_operation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalParakeetPack.VerifyExistingAsync("unopened", cts.Token));
    }

    [WindowsFact("Requires fixed-local NTFS or equivalent native Windows storage.")]
    public async Task Flat_folder_with_invalid_metadata_is_unchanged_and_not_verified()
    {
        var fixture = Directory.CreateTempSubdirectory("parux-parakeet-");
        try
        {
            var bytes = new byte[289]; // Right length, wrong publisher blob; no large files needed.
            string file = Path.Combine(fixture.FullName, "generation_config.json");
            await File.WriteAllBytesAsync(file, bytes);
            await Assert.ThrowsAsync<IOException>(() => LocalParakeetPack.VerifyExistingAsync(fixture.FullName, default));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
            Assert.Single(fixture.EnumerateFileSystemInfos());
        }
        finally { fixture.Delete(recursive: true); }
    }
}
