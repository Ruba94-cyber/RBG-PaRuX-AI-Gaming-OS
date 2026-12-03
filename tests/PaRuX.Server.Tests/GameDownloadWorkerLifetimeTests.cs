using System.Net;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadWorkerLifetimeTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);
    private readonly string _root = Directory.CreateTempSubdirectory("parux-download-lifetime-").FullName;

    [Fact]
    public async Task Removing_cancelled_history_does_not_free_its_partial_path_until_the_worker_drains()
    {
        using var handler = new DrainableHandler();
        using var manager = Create(handler);
        var first = manager.Enqueue(Request("one", "saved.bin"));
        try
        {
            await handler.FirstEntered.Task.WaitAsync(Wait);
            Assert.True(manager.CancelOrRemove(first.Id));
            Assert.Equal(GameDownloadStates.Cancelled, Assert.Single(manager.List()).State);
            Assert.True(manager.CancelOrRemove(first.Id));
            Assert.Empty(manager.List());

            Assert.Throws<GameDownloadException>(() => manager.Enqueue(Request("two", "saved.bin")));
            Assert.False(await manager.WhenIdleAsync(TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            handler.ReleaseFirst.TrySetResult();
            Assert.True(await manager.WhenIdleAsync(Wait));
        }

        Assert.False(File.Exists(Path.Combine(_root, "saved.bin.parux-part")));
        Assert.False(File.Exists(Path.Combine(_root, "saved.bin.parux-part.identity")));
        var second = manager.Enqueue(Request("two", "saved.bin"));
        Assert.True(await manager.WhenIdleAsync(Wait));
        Assert.Equal(second.Id, Assert.Single(manager.List()).Id);
        Assert.Equal(GameDownloadStates.Completed, Assert.Single(manager.List()).State);
        Assert.Equal(DrainableHandler.Payload, await File.ReadAllBytesAsync(Path.Combine(_root, "saved.bin")));
    }

    [Fact]
    public async Task Cancellation_does_not_release_a_concurrency_slot_before_the_worker_drains()
    {
        using var handler = new DrainableHandler();
        using var manager = Create(handler);
        var first = manager.Enqueue(Request("one", "first.bin"));
        try
        {
            await handler.FirstEntered.Task.WaitAsync(Wait);
            var second = manager.Enqueue(Request("two", "second.bin"));
            Assert.True(manager.CancelOrRemove(first.Id));
            Assert.Equal(GameDownloadStates.Queued, manager.List().Single(row => row.Id == second.Id).State);
        }
        finally
        {
            handler.ReleaseFirst.TrySetResult();
            Assert.True(await manager.WhenIdleAsync(Wait));
        }

        Assert.Equal(GameDownloadStates.Cancelled, manager.List().Single(row => row.Id == first.Id).State);
        Assert.Equal(GameDownloadStates.Completed, manager.List().Single(row => row.Id != first.Id).State);
        Assert.False(File.Exists(Path.Combine(_root, "first.bin")));
        Assert.Equal(DrainableHandler.Payload, await File.ReadAllBytesAsync(Path.Combine(_root, "second.bin")));
    }

    [Fact]
    public void Shutdown_refuses_new_downloads_rather_than_reporting_a_stuck_queue()
    {
        using var handler = new DrainableHandler();
        var manager = Create(handler);
        manager.Dispose();
        Assert.Throws<GameDownloadException>(() => manager.Enqueue(Request("two", "saved.bin")));
        Assert.Empty(manager.List());
    }

    private GameDownloadManager Create(DrainableHandler handler) =>
        new(new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
            () => false, _ => long.MaxValue, historyPath: null, retryDelays: []) { MaxConcurrent = 1 };

    private GameDownloadRequest Request(string source, string file) =>
        new($"http://127.0.0.1/{source}", _root, file, null, 0);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class DrainableHandler : HttpMessageHandler
    {
        internal static readonly byte[] Payload = [10, 20, 30, 40];
        internal TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/one")
            {
                FirstEntered.TrySetResult();
                // Represent a user-cancelled transport that has not yet unwound.
                await ReleaseFirst.Task.WaitAsync(Wait);
                ct.ThrowIfCancellationRequested();
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
        }
    }
}
