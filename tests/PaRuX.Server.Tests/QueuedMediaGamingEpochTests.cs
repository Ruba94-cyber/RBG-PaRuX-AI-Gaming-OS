using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class QueuedMediaGamingEpochTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retiring_the_real_core_epoch_stops_running_and_waiting_jobs_before_the_marker_or_job_stop(
        bool priorComfyAdmission)
    {
        var root = Directory.CreateTempSubdirectory("parux-queued-media-epoch-");
        try
        {
            using var paths = LocalAiPaths.UseRootForTests(root.CreateSubdirectory("localai").FullName);
            using var state = LocalAiPaths.UseStateDirForTests(root.CreateSubdirectory("state").FullName);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var runtime = new LocalRuntimeService(new TestHostEnvironment { EnvironmentName = "Production" }, new LocalAiProcessManager(),
                new ExternalTextProviderService()) { InvalidateGpuSamples = () => { } };
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0, graphs = 0;
            var jobs = new MediaJobService(null!, new MediaJobStore(root.CreateSubdirectory("jobs").FullName),
                generateOverride: async (_, _, token) =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        entered.TrySetResult();
                        await proceed.Task.WaitAsync(deadline.Token);
                        if (priorComfyAdmission)
                        {
                            settling.TrySetResult();
                            await settled.Task.WaitAsync(deadline.Token);
                            if (token.IsCancellationRequested)
                                throw new ComfyCancellationException(new(false, true, 0, 1, "Synthetic stop pending."), token);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref graphs);
                    return new MediaAsset { FileName = "fixture.png", MediaType = "image/png", Base64Data = "AQ==" };
                },
                isGamingActive: () => runtime.IsGamingEpochClosed || runtime.GamingMode,
                captureQueuedGamingEpoch: () => runtime.GamingCancellationToken);

            var request = new MediaJobRequest { Type = "image", Prompt = "Synthetic ordinary scene." };
            string active = jobs.Create(request).Id;
            try
            {
                await entered.Task.WaitAsync(deadline.Token);
                string queued = jobs.Create(request).Id;
                runtime.SetGamingState(true);
                Assert.False(File.Exists(LocalAiPaths.GameMarkerFile));
                Assert.Equal(MediaJobService.GamingAdmissionRefusal,
                    Assert.Throws<InvalidDataException>(() => jobs.Create(request)).Message);
                // No StopForGamingAsync / CancelEntry is allowed before this assertion.
                proceed.TrySetResult();
                if (priorComfyAdmission)
                {
                    await settling.Task.WaitAsync(deadline.Token);
                    Assert.Equal("running", jobs.Get(active)!.Status); // no terminal report before settlement
                    Assert.Null(jobs.Get(active)!.Asset);
                }
                // Rotate while the old job may still be in the settling callback.
                // The old work must keep its retired epoch, not read the fresh one.
                runtime.SetGamingState(false);
                var fresh = jobs.Create(request);
                settled.TrySetResult();
                var terminal = await Terminal(active);
                Assert.Equal("cancelled", terminal.Status);
                if (priorComfyAdmission)
                    Assert.Contains("Synthetic stop pending.", terminal.Error);
                Assert.Null(terminal.Asset);
                Assert.Equal("cancelled", (await Terminal(queued)).Status);
                Assert.Equal("completed", (await Terminal(fresh.Id)).Status);
                Assert.Equal(2, attempts); // Original + fresh; old waiter never calls the generator.
                Assert.Equal(1, graphs); // Only the fresh job reaches the controlled graph boundary.
            }
            finally
            {
                proceed.TrySetResult();
                settled.TrySetResult();
            }

            async Task<MediaJobStatus> Terminal(string id)
            {
                while (jobs.Get(id) is not { Status: "completed" or "failed" or "cancelled" })
                    await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
                return jobs.Get(id)!;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Queued_resource_checks_refuse_cancellation_after_either_async_boundary(
        bool duringStart, bool gamingRetired)
    {
        var runtime = new LocalRuntimeService(new TestHostEnvironment { EnvironmentName = "Production" }, new LocalAiProcessManager(),
            new ExternalTextProviderService()) { InvalidateGpuSamples = () => { } };
        CancellationToken epoch = runtime.GamingCancellationToken;
        using var user = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(epoch, user.Token);
        int startup = 0, resource = 0, restore = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task operation = MediaGenerationService.PrepareAndAdmitMediaAsync(
            async () =>
            {
                startup++;
                if (duringStart)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(limit.Token);
                }
            },
            async () =>
            {
                resource++;
                if (!duringStart)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(limit.Token);
                }
                return new ExecutionResourceDecision(true, true, 0, 0, 0, "Synthetic available room.");
            },
            () => restore++, run.Token, epoch);
        try
        {
            await started.Task.WaitAsync(limit.Token);
            if (gamingRetired)
            {
                runtime.SetGamingState(true);
                runtime.SetGamingState(false);
            }
            else user.Cancel();
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, startup);
        Assert.Equal(duringStart ? 0 : 1, resource);
        Assert.Equal(gamingRetired ? 0 : 1, restore);
    }

    [Fact]
    public void Graph_failure_restore_keeps_the_captured_epoch_without_suppressing_ordinary_restore()
    {
        var runtime = new LocalRuntimeService(new TestHostEnvironment { EnvironmentName = "Production" },
            new LocalAiProcessManager(), new ExternalTextProviderService()) { InvalidateGpuSamples = () => { } };
        CancellationToken oldEpoch = runtime.GamingCancellationToken;
        runtime.SetGamingState(true);
        runtime.SetGamingState(false);
        int restore = 0;
        MediaGenerationService.ScheduleFailureTextRestore(() => restore++, oldEpoch);
        Assert.Equal(0, restore);
        MediaGenerationService.ScheduleFailureTextRestore(() => restore++, runtime.GamingCancellationToken);
        MediaGenerationService.ScheduleFailureTextRestore(() => restore++, default);
        Assert.Equal(2, restore);
    }
}
