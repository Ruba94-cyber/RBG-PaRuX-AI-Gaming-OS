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
    public async Task Cancelled_verification_preserves_the_prior_verified_final()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 12 });
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdateClient.StageVerifiedMsiAsync(
            FinalPath, WriteFixture, (path, _) =>
            {
                Assert.NotEqual(FinalPath, path);
                cancel.Cancel();
                return Task.CompletedTask;
            }, cancel.Token));
        Assert.Equal(new byte[] { 12 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task Verified_bytes_replace_existing_final_only_after_actual_msi_byte_verification()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 12 });
        string actual = await AppUpdateClient.StageVerifiedMsiAsync(FinalPath, WriteFixture,
            async (path, ct) =>
            {
                Assert.Equal(new byte[] { 12 }, await File.ReadAllBytesAsync(FinalPath, ct));
                await MsiAppUpdatePackage.VerifyPackageAsync(path, new()
                {
                    PackageSizeBytes = 1,
                    PackageSha256 = Convert.ToHexString(SHA256.HashData(new byte[] { 41 }))
                }, ct);
            }, default);
        Assert.Equal(FinalPath, actual);
        Assert.Equal(new byte[] { 41 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public async Task Rejected_bytes_leave_existing_final_untouched()
    {
        await File.WriteAllBytesAsync(FinalPath, new byte[] { 12 });
        await Assert.ThrowsAsync<InvalidDataException>(() => AppUpdateClient.StageVerifiedMsiAsync(
            FinalPath, WriteFixture, (path, ct) => MsiAppUpdatePackage.VerifyPackageAsync(path, new()
            {
                PackageSizeBytes = 1,
                PackageSha256 = Convert.ToHexString(SHA256.HashData(new byte[] { 42 }))
            }, ct), default));
        Assert.Equal(new byte[] { 12 }, await File.ReadAllBytesAsync(FinalPath));
        Assert.Equal(new[] { FinalPath }, Directory.GetFiles(_root.FullName));
    }

    private static Task WriteFixture(Stream output, CancellationToken ct) =>
        output.WriteAsync(new byte[] { 41 }.AsMemory(), ct).AsTask();

    public void Dispose() => _root.Delete(recursive: true);
}
