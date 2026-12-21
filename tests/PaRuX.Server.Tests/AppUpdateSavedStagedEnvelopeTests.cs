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
    [InlineData("same-size-bad-package", "PackageMismatch")]
    [InlineData("short-bad-package", "PackageMismatch")]
    [InlineData("retired-during-bad-package", "Unconfirmed")]
    [InlineData("package-inaccessible", "Unconfirmed")]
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
            await File.WriteAllBytesAsync(msiPath, scenario switch
            {
                "same-size-bad-package" or "retired-during-bad-package" => [8, 6, 3, 0],
                "short-bad-package" => Package[..^1],
                _ => Package
            });
        var before = Directory.GetFiles(DirectoryPath).Order().ToArray();

        var result = await AppUpdateClient.ObserveSelectedHeldEnvelopeAsync(slot,
            scenario == "not-newer" ? Target : Installed, Open, Verify, () => current, default);
        Assert.Equal(state, result.State);
        Assert.Equal(state is SavedStagedMsiState.VerifiedPair or SavedStagedMsiState.EnvelopeOnly or SavedStagedMsiState.NotNewer or SavedStagedMsiState.PackageMismatch
            ? Target : null, result.Version);
        Assert.Equal(scenario is "retired-at-admission" ? 0 : scenario is "envelope-missing" or "envelope-appears" ? 2 : 1, envelopeOpens);
        Assert.Equal(scenario is "envelope-only" or "package-appears" ? 2
            : scenario is "pair" or "same-size-bad-package" or "short-bad-package" or "retired-during-bad-package"
                or "retired-after-package-open" or "package-inaccessible" ? 1 : 0, msiOpens);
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
            if (scenario == "package-inaccessible") throw new UnauthorizedAccessException("fixture");
            if (scenario == "retired-during-bad-package") return new RetiredWhileReading(file, () => current = false);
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

    [Theory]
    [InlineData("recover", true, true)]
    [InlineData("existing-exact", true, true)]
    [InlineData("existing-different", false, true)]
    [InlineData("competing-different", false, true)]
    [InlineData("package-absent", false, false)]
    [InlineData("package-different", false, false)]
    [InlineData("retired-at-admission", false, false)]
    [InlineData("retired-before-publication", false, false)]
    [InlineData("readback-unavailable", false, true)]
    public async Task Recover_uses_only_the_held_exact_package_and_never_replaces_any_cache_entry(
        string scenario, bool expected, bool envelopePresent)
    {
        Directory.CreateDirectory(DirectoryPath);
        string packagePath = Path.Combine(DirectoryPath, PackageName);
        if (scenario != "package-absent")
            await File.WriteAllBytesAsync(packagePath, scenario == "package-different" ? Package.Reverse().ToArray() : Package);
        byte[] wrongEnvelope = Envelope.Reverse().ToArray();
        if (scenario.StartsWith("existing-", StringComparison.Ordinal))
            await File.WriteAllBytesAsync(PathToEnvelope, scenario == "existing-exact" ? Envelope : wrongEnvelope);

        int scopeChecks = 0, packageOpens = 0, envelopeOpens = 0;
        FileStream? heldPackage = null;
        var manifest = new SignedAppUpdateManifest { Version = Target, PackageSizeBytes = Package.Length, PackageSha256 = PackageDigest };
        Assert.Equal(expected, await AppUpdateClient.RecoverHeldStagedEnvelopeAsync(packagePath,
            manifest, Envelope, Open, IsCurrent, default));

        Assert.Equal(scenario == "retired-at-admission" ? 0 : 1, packageOpens);
        if (heldPackage is not null) Assert.False(heldPackage.CanRead);
        Assert.Equal(envelopePresent, File.Exists(PathToEnvelope));
        if (envelopePresent)
            Assert.Equal(scenario is "existing-different" or "competing-different" ? wrongEnvelope : Envelope,
                await File.ReadAllBytesAsync(PathToEnvelope));
        if (File.Exists(packagePath))
            Assert.Equal(scenario == "package-different" ? Package.Reverse().ToArray() : Package, await File.ReadAllBytesAsync(packagePath));
        Assert.DoesNotContain(Directory.GetFiles(DirectoryPath), file => Path.GetFileName(file).StartsWith(".pending-", StringComparison.Ordinal));

        FileStream? Open(string name, CancellationToken _)
        {
            if (name == PackageName)
            {
                packageOpens++;
                return File.Exists(packagePath) ? heldPackage = File.OpenRead(packagePath) : null;
            }
            Assert.Equal(EnvelopeName, name);
            Assert.True(heldPackage?.CanRead);
            envelopeOpens++;
            if (scenario == "readback-unavailable" && envelopeOpens == 2) throw new IOException();
            return File.Exists(PathToEnvelope) ? File.OpenRead(PathToEnvelope) : null;
        }

        bool IsCurrent()
        {
            scopeChecks++;
            if (scenario == "competing-different" && scopeChecks == 4)
                File.WriteAllBytes(PathToEnvelope, wrongEnvelope);
            return scenario != "retired-at-admission"
                && (scenario != "retired-before-publication" || scopeChecks < 4);
        }
    }

    [Fact]
    public async Task Cancellation_before_recovering_the_companion_never_creates_anything()
    {
        Directory.CreateDirectory(DirectoryPath);
        string packagePath = Path.Combine(DirectoryPath, PackageName);
        await File.WriteAllBytesAsync(packagePath, Package);
        var manifest = new SignedAppUpdateManifest { Version = Target, PackageSizeBytes = Package.Length, PackageSha256 = PackageDigest };
        using var cancel = new CancellationTokenSource();
        int opened = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdateClient.RecoverHeldStagedEnvelopeAsync(
            packagePath, manifest, Envelope, (leaf, _) =>
            {
                opened++;
                Assert.Equal(PackageName, leaf);
                cancel.Cancel();
                return File.OpenRead(packagePath);
            }, () => true, cancel.Token));
        Assert.Equal(1, opened);
        Assert.Equal(new[] { packagePath }, Directory.GetFiles(DirectoryPath));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private sealed class RetiredWhileReading(string path, Action retire)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            retire();
            return base.ReadAsync(buffer, token);
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
