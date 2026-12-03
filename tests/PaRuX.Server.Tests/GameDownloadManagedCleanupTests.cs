using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadManagedCleanupTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private readonly string _root = Directory.CreateTempSubdirectory("parux-managed-download-cleanup-").FullName;

    [Fact]
    public async Task Removing_completed_history_cancels_owned_active_install_but_preserves_verified_archive()
    {
        byte[] archive = MakeArchive();
        string expectedSha = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        string installs = Directory.CreateDirectory(Path.Combine(_root, "installs")).FullName;
        string sibling = Path.Combine(installs, "unrelated.txt");
        File.WriteAllText(sibling, "unrelated data");
        var library = new ManualGameLibrary(Path.Combine(_root, "manual-games.json"));
        var installerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaveInstaller = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new PortableGameInstallService(library, () => false, () => CancellationToken.None,
            installs, afterLeaseAcquired: async ct =>
            {
                installerEntered.TrySetResult();
                try { await leaveInstaller.Task.WaitAsync(Deadline, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancellationObserved.TrySetResult();
                    throw;
                }
            });
        using var manager = Create(() => new ByteArrayContent(archive), installer);
        var request = new GameDownloadRequest(
            "https://fixture.invalid/archive.zip", _root, FileName: "archive.zip", ExpectedSha256: expectedSha,
            AutoInstallPortable: true, PortableExecutableRelativePath: "bin/Fixture.exe", PortableGameTitle: "Fixture");
        GameDownloadDto job = manager.Enqueue(request);
        string published = Path.Combine(_root, "archive.zip");

        try
        {
            await installerEntered.Task.WaitAsync(Deadline);
            GameDownloadDto installing = Assert.Single(manager.List());
            Assert.Equal(job.Id, installing.Id);
            Assert.Equal(GameDownloadStates.Completed, installing.State);
            Assert.True(installing.IntegrityChecked);
            Assert.Equal(GamePostInstallStates.Installing, installing.PostInstallState);
            Assert.Equal(archive, File.ReadAllBytes(published));

            Assert.True(manager.CancelOrRemove(job.Id));
            await cancellationObserved.Task.WaitAsync(Deadline);
            Assert.Empty(manager.List());
        }
        finally
        {
            leaveInstaller.TrySetResult();
            Assert.True(await manager.WhenIdleAsync(Deadline));
        }

        Assert.Empty(library.List());
        Assert.Empty(Directory.EnumerateDirectories(installs));
        Assert.Equal("unrelated data", File.ReadAllText(sibling));
        Assert.Equal(archive, File.ReadAllBytes(published));
        Assert.False(manager.CancelOrRemove(job.Id));
    }

    [Fact]
    public async Task Shutdown_preserves_owned_written_partial_and_reports_a_paused_download()
    {
        byte[] firstChunk = [11, 22, 33, 44];
        using var source = new GatedResponseStream(firstChunk);
        using var manager = Create(() => new StreamContent(source));
        GameDownloadDto job = manager.Enqueue(new GameDownloadRequest(
            "https://fixture.invalid/ordinary.bin", _root, FileName: "ordinary.bin"));
        try
        {
            await source.WaitingForNextRead.Task.WaitAsync(Deadline);
            Assert.Equal(firstChunk.Length, Assert.Single(manager.List()).BytesDone);
        }
        finally
        {
            manager.Dispose();
            Assert.True(await manager.WhenIdleAsync(Deadline));
        }

        GameDownloadDto paused = Assert.Single(manager.List());
        Assert.Equal(job.Id, paused.Id);
        Assert.Equal(GameDownloadStates.Paused, paused.State);
        Assert.Contains("PaRuX shutdown", paused.Reason, StringComparison.Ordinal);
        Assert.Equal(firstChunk.Length, paused.BytesDone);
        string partial = Path.Combine(_root, "ordinary.bin.parux-part");
        Assert.Equal(firstChunk, File.ReadAllBytes(partial));
        Assert.True(File.Exists(partial + ".identity"));
        Assert.False(File.Exists(Path.Combine(_root, "ordinary.bin")));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static GameDownloadManager Create(Func<HttpContent> content, PortableGameInstallService? installer = null) =>
        new(new HttpClient(new InlineHandler(content)) { Timeout = Timeout.InfiniteTimeSpan },
            () => false, _ => long.MaxValue, historyPath: null, retryDelays: [], portableInstaller: installer);

    private static byte[] MakeArchive()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        using (var data = new StreamWriter(zip.CreateEntry("bin/Fixture.exe").Open()))
            data.Write("inert text, never executed");
        return bytes.ToArray();
    }

    private sealed class InlineHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
        }
    }

    private sealed class GatedResponseStream(byte[] chunk) : MemoryStream(chunk, writable: false)
    {
        internal TaskCompletionSource WaitingForNextRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _reads) == 1)
                return await base.ReadAsync(buffer, ct);
            WaitingForNextRead.TrySetResult();
            await Task.Delay(Deadline, ct);
            return 0;
        }
    }
}
