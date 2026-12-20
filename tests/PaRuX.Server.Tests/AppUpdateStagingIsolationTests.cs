using System.Security.Cryptography;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateStagingIsolationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-msi-stage-");
    private string FinalPath => Path.Combine(_root.FullName, "PaRuX-5.0.0-win-x64.msi");
    private string LegacyPending => Path.Combine(_root.FullName, ".pending-" + Path.GetFileName(FinalPath));

    [Fact]
    public async Task An_attempt_does_not_clear_another_pending_leaf()
    {
        await File.WriteAllBytesAsync(LegacyPending, new byte[] { 19 });
        await Assert.ThrowsAsync<IOException>(() => AppUpdateClient.StageVerifiedMsiAsync(
            FinalPath, (_, _) => Task.FromException(new IOException("fixture")),
            (_, _) => throw new InvalidOperationException("Failed bytes must not be verified."), default));
        Assert.Equal(new byte[] { 19 }, await File.ReadAllBytesAsync(LegacyPending));
        Assert.Equal(new[] { LegacyPending }, Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task A_failed_second_attempt_does_not_remove_the_first_attempts_verified_input()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var verified = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> first = AppUpdateClient.StageVerifiedMsiAsync(FinalPath, WriteFixture,
            async (file, ct) =>
            {
                verified.TrySetResult(file);
                await release.Task.WaitAsync(ct);
                Assert.Equal(new byte[] { 41 }, await File.ReadAllBytesAsync(file, ct));
            }, limit.Token);
        string firstPending = await verified.Task.WaitAsync(limit.Token);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => AppUpdateClient.StageVerifiedMsiAsync(
                FinalPath, (_, _) => Task.FromException(new IOException("fixture")),
                (_, _) => throw new InvalidOperationException("Failed bytes must not be verified."), default));
            Assert.True(File.Exists(firstPending));
        }
        finally
        {
            release.TrySetResult();
            try { await first; } catch when (!File.Exists(firstPending) && !File.Exists(FinalPath)) { }
        }
        Assert.Equal(FinalPath, await first);
        Assert.Equal(new byte[] { 41 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task Cancelled_cache_verification_preserves_prior_bytes_and_does_not_attempt_a_download()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 41 });
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdateClient.StageVerifiedMsiAsync(
            FinalPath, NoDownload, async (path, token) =>
            {
                Assert.Equal(FinalPath, path);
                await Verify(path, 41, token);
                cancel.Cancel();
            }, cancel.Token));
        Assert.Equal(new byte[] { 41 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task Cached_bytes_are_reused_only_after_fresh_exact_package_verification()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 41 });
        int verified = 0;
        string actual = await AppUpdateClient.StageVerifiedMsiAsync(FinalPath, NoDownload,
            async (path, token) =>
            {
                Assert.Equal(FinalPath, path);
                await Verify(path, 41, token);
                verified++;
            }, default);
        Assert.Equal(FinalPath, actual);
        Assert.Equal(1, verified);
        Assert.Equal(new byte[] { 41 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task A_corrupted_existing_cache_is_neither_reused_nor_overwritten()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 12 });
        await Assert.ThrowsAsync<InvalidDataException>(() => AppUpdateClient.StageVerifiedMsiAsync(
            FinalPath, NoDownload, (path, ct) => Verify(path, 41, ct), default));
        Assert.Equal(new byte[] { 12 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_same_slot_publication_is_reverified_without_overwriting_the_winning_bytes(bool exact)
    {
        byte winner = exact ? (byte)41 : (byte)42;
        int verified = 0;
        FileStream? winnerHeld = null;
        try
        {
            Task<string> first = AppUpdateClient.StageVerifiedMsiAsync(FinalPath, WriteFixture,
                async (path, token) =>
                {
                    verified++;
                    await Verify(path, 41, token);
                    if (path == FinalPath) return;
                    await File.WriteAllBytesAsync(FinalPath, new[] { winner }, token);
                    // The other publisher retains its ordinary shared read handle during our reconciliation.
                    winnerHeld = new FileStream(FinalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Assert.Equal(winner, winnerHeld.ReadByte());
                }, default);
            if (exact) Assert.Equal(FinalPath, await first);
            else await Assert.ThrowsAsync<InvalidDataException>(() => first);
            Assert.Equal(2, verified);
            Assert.Equal(new[] { winner }, await File.ReadAllBytesAsync(FinalPath));
            Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
        }
        finally { if (winnerHeld is not null) await winnerHeld.DisposeAsync(); }
    }

    [Fact]
    public async Task Concurrent_same_version_reviews_of_distinct_signed_payloads_have_distinct_verified_slots()
    {
        string left = AppUpdateClient.ManagedMsiCachePath(_root.FullName, Manifest(41));
        string right = AppUpdateClient.ManagedMsiCachePath(_root.FullName, Manifest(42));
        Assert.NotEqual(Path.GetDirectoryName(left), Path.GetDirectoryName(right));
        Assert.Equal(Path.GetFileName(left), Path.GetFileName(right));
        Assert.StartsWith(_root.FullName + Path.DirectorySeparatorChar, left);
        Assert.StartsWith(_root.FullName + Path.DirectorySeparatorChar, right);
        Directory.CreateDirectory(Path.GetDirectoryName(left)!);
        Directory.CreateDirectory(Path.GetDirectoryName(right)!);
        var staged = await Task.WhenAll(
            AppUpdateClient.StageVerifiedMsiAsync(left, WriteFixture, (p, ct) => Verify(p, 41, ct), default),
            AppUpdateClient.StageVerifiedMsiAsync(right, (s, ct) => s.WriteAsync(new byte[] { 42 }.AsMemory(), ct).AsTask(),
                (p, ct) => Verify(p, 42, ct), default));
        Assert.Equal(new[] { left, right }, staged);
        Assert.Equal(new byte[] { 41 }, await File.ReadAllBytesAsync(left));
        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(right));
    }

    [Fact]
    public async Task Same_payload_envelope_reviews_stay_independent_and_reuse_only_identical_bytes()
    {
        byte[] left = [1, 2, 3];
        byte[] right = [1, 2, 4];
        string first = await AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, left, default);
        await using var held = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read);
        string second = await AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, right, default);
        Assert.NotEqual(first, second);
        Assert.Equal(first, await AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, left, default));
        Assert.Equal(left, await File.ReadAllBytesAsync(first));
        Assert.Equal(right, await File.ReadAllBytesAsync(second));
        Assert.Equal(2, Directory.GetFiles(_root.FullName).Length);
    }

    [Fact]
    public async Task Conflicting_or_cancelled_envelope_never_deletes_the_prior_verified_bytes()
    {
        byte[] prior = [1, 2, 3], used = [1, 2, 4], foreign = [1, 2, 5];
        string previous = await AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, prior, default);
        string target = Path.Combine(_root.FullName, "envelope-" + Convert.ToHexStringLower(SHA256.HashData(used)) + ".json");
        await File.WriteAllBytesAsync(target, foreign);
        await Assert.ThrowsAsync<InvalidDataException>(() => AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, used, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, new byte[] { 99 }, cancelled.Token));
        Assert.Equal(prior, await File.ReadAllBytesAsync(previous));
        Assert.Equal(foreign, await File.ReadAllBytesAsync(target));
        Assert.Equal(2, Directory.GetFiles(_root.FullName).Length);
    }

    [Fact]
    public async Task Envelope_publication_does_not_clear_legacy_final_or_other_pending_content()
    {
        string old = Path.Combine(_root.FullName, "PaRuX-5.0.0-win-x64.update.json");
        string pending = old + ".pending";
        await File.WriteAllBytesAsync(old, new byte[] { 10 });
        await File.WriteAllBytesAsync(pending, new byte[] { 11 });
        string exact = await AppUpdateClient.StageExactEnvelopeBytesAsync(_root.FullName, new byte[] { 12 }, default);
        Assert.NotEqual(old, exact);
        Assert.NotEqual(pending, exact);
        Assert.Equal(new byte[] { 10 }, await File.ReadAllBytesAsync(old));
        Assert.Equal(new byte[] { 11 }, await File.ReadAllBytesAsync(pending));
        Assert.Equal(new byte[] { 12 }, await File.ReadAllBytesAsync(exact));
        Assert.Equal(3, Directory.GetFiles(_root.FullName).Length);
    }

    [Fact]
    public async Task Signed_length_is_checked_on_the_held_file_as_well_as_exact_digest()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 41, 5 });
        var manifest = Manifest(41);
        await Assert.ThrowsAsync<InvalidDataException>(() => MsiAppUpdatePackage.VerifyPackageAsync(FinalPath, manifest, default));
        manifest.PackageSizeBytes = 2;
        await Assert.ThrowsAsync<InvalidDataException>(() => MsiAppUpdatePackage.VerifyPackageAsync(FinalPath, manifest, default));
        manifest.PackageSha256 = Convert.ToHexStringLower(SHA256.HashData(new byte[] { 41, 5 }));
        await MsiAppUpdatePackage.VerifyPackageAsync(FinalPath, manifest, default);
    }

    [Fact]
    public void Handoff_uses_exact_reviewed_manifest_and_derived_path_before_envelope_staging()
    {
        const string relative = "src/PaRuX.App/Services/AppUpdateClient.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string file = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = file.IndexOf("internal async Task<string> PersistVerifiedEnvelopeForHandoffAsync", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string body = file[method..];
        int verify = body.IndexOf("RequireReviewedManifest(reviewed, json", StringComparison.Ordinal);
        int freshness = body.IndexOf("RequireNewerMsiVersion(CurrentVersion, manifest.Version)", StringComparison.Ordinal);
        int derived = body.IndexOf("ManagedMsiCachePath(PaRuX.Contracts.PaRuXDataRoot.Path, manifest)", StringComparison.Ordinal);
        int stage = body.IndexOf("StageExactEnvelopeBytesAsync(", StringComparison.Ordinal);
        Assert.True(verify >= 0 && freshness > verify && derived > freshness && stage > derived);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/UpdateManagerView.cs"));
        int choice = view.IndexOf("!_session.AcceptConsent(action)", StringComparison.Ordinal);
        int download = view.IndexOf("DownloadVerifiedMsiAsync", StringComparison.Ordinal);
        int envelope = view.IndexOf("AppUpdateClient.Current.PersistVerifiedEnvelopeForHandoffAsync", StringComparison.Ordinal);
        int elevation = view.IndexOf("Verb = " + (char)34 + "runas" + (char)34, StringComparison.Ordinal);
        Assert.True(choice >= 0 && download > choice && envelope > download && elevation > envelope);
    }

    private static SignedAppUpdateManifest Manifest(byte bytes) => new()
    {
        Version = "5.0.0",
        PackageSizeBytes = 1,
        PackageSha256 = Convert.ToHexStringLower(SHA256.HashData(new[] { bytes }))
    };

    private static Task Verify(string path, byte expected, CancellationToken ct) =>
        MsiAppUpdatePackage.VerifyPackageAsync(path, Manifest(expected), ct);

    private static Task NoDownload(Stream _, CancellationToken token) => throw new InvalidOperationException("No transfer expected.");

    private static Task WriteFixture(Stream output, CancellationToken ct) =>
        output.WriteAsync(new byte[] { 41 }.AsMemory(), ct).AsTask();

    public void Dispose() => _root.Delete(recursive: true);
}
