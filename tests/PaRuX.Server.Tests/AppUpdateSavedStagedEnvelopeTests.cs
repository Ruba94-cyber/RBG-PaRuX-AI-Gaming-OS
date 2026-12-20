using System.Security.Cryptography;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateSavedStagedEnvelopeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-saved-update-review-");
    private static readonly byte[] Envelope = "Synthetic envelope input, no certificate or signature"u8.ToArray();
    private static readonly byte[] Package = [9, 6, 3, 0];
    private const string Installed = "3.0.0", Target = "3.1.0", PackageName = "PaRuX-3.1.0-win-x64.msi";
    private string PackageDigest => Hash(Package);
    private string EnvelopeName => "envelope-" + Hash(Envelope) + ".json";
    private string DirectoryPath => Path.Combine(_root.FullName, "updates", "app", "sha256-" + PackageDigest);
    private string PathToEnvelope => Path.Combine(DirectoryPath, EnvelopeName);

    [Fact]
    public void Only_the_exact_selected_canonical_cache_shape_is_admitted()
    {
        var slot = Assert.IsType<AppUpdateClient.SelectedEnvelopeCacheSlot>(
            AppUpdateClient.GetSelectedEnvelopeCacheSlot(_root.FullName, PathToEnvelope));
        Assert.Equal(PackageDigest, slot.PackageDigest);
        Assert.Equal(Hash(Envelope), slot.EnvelopeDigest);
        foreach (string refused in new[]
        {
            Path.Combine(_root.FullName, EnvelopeName),
            Path.Combine(DirectoryPath, "..", Path.GetFileName(DirectoryPath), EnvelopeName),
            Path.Combine(DirectoryPath, ".", EnvelopeName),
            Path.Combine(DirectoryPath, "some-folder", EnvelopeName),
            Path.Combine(DirectoryPath, EnvelopeName.ToUpperInvariant()),
            Path.Combine(DirectoryPath, EnvelopeName + ".tmp"),
            Path.Combine(DirectoryPath, EnvelopeName + ":extra"),
            Path.Combine(_root.FullName, "other", "app", Path.GetFileName(DirectoryPath), EnvelopeName),
            Path.Combine(Path.GetDirectoryName(_root.FullName)!, "fixture-unrelated", "updates", "app",
                Path.GetFileName(DirectoryPath), EnvelopeName),
            EnvelopeName
        })
            Assert.Null(AppUpdateClient.GetSelectedEnvelopeCacheSlot(_root.FullName, refused));
        Assert.False(Directory.Exists(DirectoryPath)); // parsing never creates or enumerates a cache
    }

    [Theory]
    [InlineData("pair", "VerifiedPair")]
    [InlineData("envelope-only", "EnvelopeOnly")]
    [InlineData("envelope-missing", "EnvelopeMissing")]
    [InlineData("signature-invalid", "Unconfirmed")]
    [InlineData("same-size-bad-envelope", "Unconfirmed")]
    [InlineData("wrong-signed-package-digest", "Unconfirmed")]
    [InlineData("partial-envelope", "Unconfirmed")]
    [InlineData("overlong-envelope", "Unconfirmed")]
    [InlineData("noncanonical-signed-version", "Unconfirmed")]
    [InlineData("same-size-bad-package", "Unconfirmed")]
    [InlineData("package-appears", "Unconfirmed")]
    [InlineData("envelope-appears", "Unconfirmed")]
    [InlineData("unreadable-envelope", "Unconfirmed")]
    [InlineData("retired-at-admission", "Unconfirmed")]
    [InlineData("retired-after-verifier", "Unconfirmed")]
    [InlineData("retired-after-package-open", "Unconfirmed")]
    [InlineData("not-newer", "NotNewer")]
    public async Task Held_cache_review_never_upgrades_missing_retired_or_conflicting_bytes(string scenario, string expected)
    {
        var state = Enum.Parse<SavedStagedMsiState>(expected);
        Directory.CreateDirectory(DirectoryPath);
        var slot = AppUpdateClient.GetSelectedEnvelopeCacheSlot(_root.FullName, PathToEnvelope)!;
        bool current = scenario != "retired-at-admission";
        int envelopeOpens = 0, msiOpens = 0, verifies = 0;
        var observed = new List<string>();
        FileStream? firstEnvelope = null;
        if (scenario is not ("envelope-missing" or "envelope-appears"))
        {
            byte[] written = scenario switch
            {
                "partial-envelope" => Envelope[..^1],
                "overlong-envelope" => new byte[SignedAppUpdateVerifier.MaximumEnvelopeBytes + 1],
                "same-size-bad-envelope" => Envelope.Reverse().ToArray(),
                _ => Envelope
            };
            await File.WriteAllBytesAsync(PathToEnvelope, written);
        }

        string msiPath = Path.Combine(DirectoryPath, PackageName);
        if (scenario is not ("envelope-only" or "package-appears"))
            await File.WriteAllBytesAsync(msiPath, scenario == "same-size-bad-package" ? [8, 6, 3, 0] : Package);
        var before = Directory.GetFiles(DirectoryPath).Order().ToArray();

        var result = await AppUpdateClient.ObserveSelectedHeldEnvelopeAsync(slot,
            scenario == "not-newer" ? Target : Installed, Open, Verify, () => current, default);
        Assert.Equal(state, result.State);
        Assert.Equal(state is SavedStagedMsiState.VerifiedPair or SavedStagedMsiState.EnvelopeOnly or SavedStagedMsiState.NotNewer
            ? Target : null, result.Version);
        Assert.Equal(scenario is "retired-at-admission" ? 0 : scenario is "envelope-missing" or "envelope-appears" ? 2 : 1, envelopeOpens);
        Assert.Equal(scenario is "envelope-only" or "package-appears" ? 2
            : scenario is "pair" or "same-size-bad-package" or "retired-after-package-open" ? 1 : 0, msiOpens);
        Assert.Equal(scenario is "retired-at-admission" or "envelope-missing" or "envelope-appears" or "partial-envelope"
            or "overlong-envelope" or "same-size-bad-envelope" or "unreadable-envelope" ? 0 : 1, verifies);

        var namesAfter = Directory.GetFiles(DirectoryPath).Order().ToArray();
        if (scenario is not ("package-appears" or "envelope-appears")) Assert.Equal(before, namesAfter);
        if (firstEnvelope is not null) Assert.False(firstEnvelope.CanRead);
        Assert.All(observed, path => Assert.Equal(DirectoryPath, Path.GetDirectoryName(path)));

        FileStream? Open(string name, CancellationToken _)
        {
            Assert.True(name is PackageName || name == EnvelopeName);
            string file = Path.Combine(DirectoryPath, name);
            observed.Add(file);
            if (name == EnvelopeName)
            {
                envelopeOpens++;
                if (scenario == "unreadable-envelope") throw new UnauthorizedAccessException();
                if (scenario == "envelope-appears" && envelopeOpens == 2) File.WriteAllBytes(file, Envelope);
                if (!File.Exists(file)) return null;
                return firstEnvelope = File.OpenRead(file);
            }
            Assert.True(firstEnvelope?.CanRead); // original exact envelope is held through package verification
            msiOpens++;
            if (scenario == "package-appears" && msiOpens == 2) File.WriteAllBytes(file, Package);
            if (scenario == "retired-after-package-open") current = false;
            return File.Exists(file) ? File.OpenRead(file) : null;
        }

        SignedAppUpdateVerification Verify(string exact)
        {
            verifies++;
            Assert.Equal(Encoding.UTF8.GetString(Envelope), exact);
            if (scenario == "retired-after-verifier") current = false;
            // Inert trust decision only. Production invokes the existing release anchor.
            return new()
            {
                Valid = scenario != "signature-invalid",
                Manifest = new()
                {
                    Version = scenario == "noncanonical-signed-version" ? "03.1.0" : Target,
                    PackageSizeBytes = Package.Length,
                    PackageSha256 = scenario == "wrong-signed-package-digest" ? new string('b', 64) : PackageDigest
                }
            };
        }
    }

    [Fact]
    public async Task Cancelling_a_package_read_does_not_confirm_or_retry()
    {
        Directory.CreateDirectory(DirectoryPath);
        var slot = AppUpdateClient.GetSelectedEnvelopeCacheSlot(_root.FullName, PathToEnvelope)!;
        await File.WriteAllBytesAsync(PathToEnvelope, Envelope);
        string msi = Path.Combine(DirectoryPath, PackageName);
        await File.WriteAllBytesAsync(msi, Package);
        using var cancel = new CancellationTokenSource();
        int opened = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdateClient.ObserveSelectedHeldEnvelopeAsync(
            slot, Installed, (leaf, _) =>
            {
                opened++;
                if (leaf == PackageName) cancel.Cancel();
                return File.OpenRead(Path.Combine(DirectoryPath, leaf));
            }, _ => new SignedAppUpdateVerification
            {
                Valid = true,
                Manifest = new() { Version = Target, PackageSizeBytes = Package.Length, PackageSha256 = PackageDigest }
            }, () => true, cancel.Token));
        Assert.Equal(2, opened);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public void Dispose() => _root.Delete(recursive: true);
}
