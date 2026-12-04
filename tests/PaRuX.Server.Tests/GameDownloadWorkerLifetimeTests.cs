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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_already_paused_download_cannot_resume_after_the_manager_shuts_down(bool gamePause)
    {
        using var handler = new DrainableHandler();
        int gaming = 0;
        using var manager = Create(handler, () => Volatile.Read(ref gaming) != 0);
        var request = manager.Enqueue(Request("one", "preserved.bin"));
        try
        {
            await handler.FirstEntered.Task.WaitAsync(Wait);
            if (gamePause) Volatile.Write(ref gaming, 1);
            else Assert.True(manager.Pause(request.Id));
        }
        finally { handler.ReleaseFirst.TrySetResult(); }

        Assert.True(await manager.WhenIdleAsync(Wait));
        var paused = Assert.Single(manager.List());
        Assert.Equal(GameDownloadStates.Paused, paused.State);
        Assert.Contains(gamePause ? "game" : "you", paused.Reason, StringComparison.OrdinalIgnoreCase);
        manager.Dispose();
        Volatile.Write(ref gaming, 0);

        if (gamePause)
        {
            Assert.Equal(0, await manager.ResumeGamingPausedAsync(CancellationToken.None));
        }
        else
        {
            Assert.False(manager.Resume(request.Id));
        }
        var after = Assert.Single(manager.List());
        Assert.Equal(paused.Id, after.Id);
        Assert.Equal(paused.State, after.State);
        Assert.Equal(paused.Reason, after.Reason);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_explicit_owner_cancel_discards_an_owned_transfer_stage(bool ownerCancels)
    {
        string stage = Path.Combine(_root, "resume-stage.bin");
        var transport = new StagingTransport(stage);
        using var manager = new GameDownloadManager(new HttpClient(), () => false, _ => long.MaxValue,
            historyPath: null, retryDelays: [], httpTransportOverride: transport);
        var job = manager.Enqueue(Request("one", "resumable.bin"));
        await transport.Entered.Task.WaitAsync(Wait);
        if (ownerCancels) Assert.True(manager.CancelOrRemove(job.Id));
        else manager.Dispose();
        Assert.True(await manager.WhenIdleAsync(Wait));

        Assert.Equal(ownerCancels, transport.ObservedOwnerCancel);
        Assert.Equal(ownerCancels ? GameDownloadStates.Cancelled : GameDownloadStates.Paused,
            Assert.Single(manager.List()).State);
        if (ownerCancels) Assert.False(File.Exists(stage));
        else Assert.Equal(DrainableHandler.Payload, File.ReadAllBytes(stage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_commands_do_not_change_retained_state_after_shutdown(bool cancel)
    {
        using var handler = new DrainableHandler();
        using var manager = Create(handler);
        var job = manager.Enqueue(Request("one", "resumable.bin"));
        await handler.FirstEntered.Task.WaitAsync(Wait);
        manager.Dispose();
        handler.ReleaseFirst.TrySetResult();
        Assert.True(await manager.WhenIdleAsync(Wait));
        var prior = Assert.Single(manager.List());
        Assert.Contains("shutdown", prior.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.False(cancel ? manager.CancelOrRemove(job.Id) : manager.Pause(job.Id));
        var retained = Assert.Single(manager.List());
        Assert.Equal(prior.State, retained.State);
        Assert.Equal(prior.Reason, retained.Reason);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_adaptor_failure_releases_the_slot_and_preserves_a_safe_failure(bool invalidFormat)
    {
        using var handler = new DrainableHandler();
        var transport = new FailingFirstTransport(invalidFormat);
        using var manager = new GameDownloadManager(new HttpClient(handler, disposeHandler: false),
            () => false, _ => long.MaxValue, historyPath: null, retryDelays: [],
            httpTransportOverride: transport) { MaxConcurrent = 1 };

        var first = manager.Enqueue(Request("one", "first.bin"));
        await transport.Entered.Task.WaitAsync(Wait);
        var second = manager.Enqueue(Request("two", "next.bin"));
        Assert.Equal(GameDownloadStates.Queued, manager.List().Single(x => x.Id == second.Id).State);
        transport.Continue.TrySetResult();

        Assert.True(await manager.WhenIdleAsync(TimeSpan.FromSeconds(2)));
        var failed = manager.List().Single(x => x.Id == first.Id);
        Assert.Equal(GameDownloadStates.Failed, failed.State);
        Assert.Equal("The download component could not finish the transfer.", failed.Reason);
        Assert.False(File.Exists(Path.Combine(_root, "first.bin")));
        Assert.Equal(GameDownloadStates.Completed, manager.List().Single(x => x.Id == second.Id).State);
        Assert.Equal(DrainableHandler.Payload, await File.ReadAllBytesAsync(Path.Combine(_root, "next.bin")));
    }

    [Theory]
    [InlineData(true, false, false, GameDownloadStates.Completed)]
    [InlineData(false, false, false, GameDownloadStates.Paused)]
    [InlineData(true, true, false, GameDownloadStates.Paused)]
    [InlineData(true, false, true, GameDownloadStates.Paused)]
    public async Task Gaming_exit_during_worker_cleanup_preserves_resume_policy(
        bool automaticResume, bool ownerPaused, bool newGame, string expectedState)
    {
        int gaming = 0;
        var transport = new LateGamingTransport();
        using var manager = new GameDownloadManager(new HttpClient(),
            () => Volatile.Read(ref gaming) != 0, _ => long.MaxValue, historyPath: null,
            retryDelays: [], httpTransportOverride: transport) { MaxConcurrent = 1 };
        var job = manager.Enqueue(Request("one", "late.bin"));
        await transport.Entered.Task.WaitAsync(Wait);
        Volatile.Write(ref gaming, 1);
        transport.CheckGaming.TrySetResult();
        await transport.ObservedGaming.Task.WaitAsync(Wait);
        if (ownerPaused) Assert.True(manager.Pause(job.Id));
        Volatile.Write(ref gaming, 0);
        if (automaticResume) Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
        if (newGame) Volatile.Write(ref gaming, 1);
        Assert.Equal(1, transport.Attempts);
        transport.Release.TrySetResult();

        Assert.True(await manager.WhenIdleAsync(Wait));
        Assert.Equal(expectedState, manager.List().Single(x => x.Id == job.Id).State);
        Assert.Equal(expectedState == GameDownloadStates.Completed ? 2 : 1, transport.Attempts);
        string published = Path.Combine(_root, "late.bin");
        if (expectedState == GameDownloadStates.Completed)
            Assert.Equal(DrainableHandler.Payload, await File.ReadAllBytesAsync(published));
        else
            Assert.False(File.Exists(published));
    }

    [Fact]
    public async Task A_late_progress_callback_does_not_change_a_verified_download()
    {
        var transport = new RetainedProgressTransport(retry: false);
        using var manager = new GameDownloadManager(new HttpClient(), () => false, _ => long.MaxValue,
            historyPath: null, retryDelays: [], httpTransportOverride: transport);
        string checksum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(DrainableHandler.Payload)).ToLowerInvariant();
        manager.Enqueue(Request("one", "published.bin") with { ExpectedSha256 = checksum });
        Assert.True(await manager.WhenIdleAsync(Wait));
        var before = Assert.Single(manager.List());
        Assert.Equal(GameDownloadStates.Completed, before.State);
        Assert.True(before.IntegrityChecked);
        transport.FirstReport!(999, 1000);

        var after = Assert.Single(manager.List());
        Assert.Equal(before.BytesDone, after.BytesDone);
        Assert.Equal(before.TotalBytes, after.TotalBytes);
        Assert.Equal(before.State, after.State);
        Assert.Equal(DrainableHandler.Payload, File.ReadAllBytes(Path.Combine(_root, "published.bin")));
    }

    [Fact]
    public async Task Only_the_current_transport_attempt_can_report_after_an_automatic_retry()
    {
        var transport = new RetainedProgressTransport(retry: true);
        using var manager = new GameDownloadManager(new HttpClient(), () => false, _ => long.MaxValue,
            historyPath: null, retryDelays: [TimeSpan.Zero], httpTransportOverride: transport);
        manager.Enqueue(Request("one", "retried.bin"));
        try
        {
            await transport.SecondStarted.Task.WaitAsync(Wait);
            Assert.Equal(2L, Assert.Single(manager.List()).BytesDone);
            transport.FirstReport!(999, 1000);
            var active = Assert.Single(manager.List());
            Assert.Equal(GameDownloadStates.Running, active.State);
            Assert.Equal(2L, active.BytesDone);
            Assert.Equal(4L, active.TotalBytes);
        }
        finally
        {
            transport.FinishSecond.TrySetResult();
            Assert.True(await manager.WhenIdleAsync(Wait));
        }

        Assert.Equal(GameDownloadStates.Completed, Assert.Single(manager.List()).State);
        Assert.Equal(DrainableHandler.Payload, File.ReadAllBytes(Path.Combine(_root, "retried.bin")));
    }

    [Fact]
    public async Task Owner_pause_freezes_progress_even_while_the_transport_is_still_unwinding()
    {
        var transport = new RetainedProgressTransport(retry: true);
        using var manager = new GameDownloadManager(new HttpClient(), () => false, _ => long.MaxValue,
            historyPath: null, retryDelays: [TimeSpan.Zero], httpTransportOverride: transport);
        var job = manager.Enqueue(Request("one", "paused.bin"));
        try
        {
            await transport.SecondStarted.Task.WaitAsync(Wait);
            Assert.True(manager.Pause(job.Id));
            transport.SecondReport!(999, 1000);
            var view = Assert.Single(manager.List());
            Assert.Equal(2L, view.BytesDone);
            Assert.Equal(4L, view.TotalBytes);
            Assert.False(File.Exists(Path.Combine(_root, "paused.bin")));
        }
        finally
        {
            transport.FinishSecond.TrySetResult();
            Assert.True(await manager.WhenIdleAsync(Wait));
        }
        Assert.Equal(GameDownloadStates.Paused, Assert.Single(manager.List()).State);
    }

    private sealed class RetainedProgressTransport(bool retry) : IGameDownloadTransport
    {
        internal readonly TaskCompletionSource SecondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FinishSecond = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action<long, long?>? FirstReport, SecondReport;
        private int _attempts;

        public async Task FetchAsync(GameDownloadTransferContext context, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                FirstReport = context.Report;
                if (retry)
                {
                    context.Report(1, 4);
                    throw new HttpRequestException("fixture transport interrupted");
                }
            }
            else
            {
                SecondReport = context.Report;
                context.Report(2, 4);
                SecondStarted.TrySetResult();
                await FinishSecond.Task.WaitAsync(Wait); // hold cleanup even after owner cancellation
            }
            await File.WriteAllBytesAsync(context.Job.PartPath, DrainableHandler.Payload, ct);
            context.Report(4, 4);
        }

        public Task AbandonAsync(GameDownloadJob job, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class LateGamingTransport : IGameDownloadTransport
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CheckGaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ObservedGaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;
        internal int Attempts => Volatile.Read(ref _attempts);

        public async Task FetchAsync(GameDownloadTransferContext context, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                Entered.TrySetResult();
                await CheckGaming.Task.WaitAsync(Wait);
                if (!context.GamingActive()) throw new InvalidOperationException("The test expected Gaming Mode.");
                ObservedGaming.TrySetResult();
                await Release.Task.WaitAsync(Wait);
                throw new OperationCanceledException(ct);
            }
            await File.WriteAllBytesAsync(context.Job.PartPath, DrainableHandler.Payload, ct);
        }

        public Task AbandonAsync(GameDownloadJob job, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FailingFirstTransport(bool invalidFormat) : IGameDownloadTransport
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task FetchAsync(GameDownloadTransferContext context, CancellationToken ct)
        {
            if (context.Job.FileName == "first.bin")
            {
                Entered.TrySetResult();
                await Continue.Task.WaitAsync(ct);
                throw invalidFormat ? new FormatException("private diagnostic")
                    : new InvalidOperationException("private diagnostic");
            }
            await File.WriteAllBytesAsync(context.Job.PartPath, DrainableHandler.Payload, ct);
        }

        public Task AbandonAsync(GameDownloadJob job, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StagingTransport(string stage) : IGameDownloadTransport
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool ObservedOwnerCancel { get; private set; }

        public async Task FetchAsync(GameDownloadTransferContext context, CancellationToken ct)
        {
            File.WriteAllBytes(stage, DrainableHandler.Payload);
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                ObservedOwnerCancel = context.UserCancelled();
                if (ObservedOwnerCancel) File.Delete(stage);
            }
        }

        public Task AbandonAsync(GameDownloadJob job, CancellationToken ct) => Task.CompletedTask;
    }

    private GameDownloadManager Create(DrainableHandler handler, Func<bool>? gaming = null) =>
        new(new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
            gaming ?? (() => false), _ => long.MaxValue, historyPath: null, retryDelays: []) { MaxConcurrent = 1 };

    private GameDownloadRequest Request(string source, string file) =>
        new($"http://127.0.0.1/{source}", _root, file, null, 0);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class DrainableHandler : HttpMessageHandler
    {
        internal static readonly byte[] Payload = [10, 20, 30, 40];
        internal TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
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
