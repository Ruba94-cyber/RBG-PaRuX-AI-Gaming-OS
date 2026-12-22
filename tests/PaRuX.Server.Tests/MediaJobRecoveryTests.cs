using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

// Restart recovery for media jobs: the job file, reattaching to a ComfyUI prompt that is still running, collecting one that
// finished, failing the rest honestly, and never sending a ComfyUI submission that PaRuX could not record first.
// Uses the loopback FakeComfyUi from ComfyCancelPropagationTests. Every file lives under a temp root.
public sealed class MediaJobRecoveryTests : IDisposable
{
    private static readonly byte[] FinishedImage = Encoding.ASCII.GetBytes("recovered-image-bytes");
    private const string InjectedRecoveryErrorPath = @"D:\fixtures\media\recovered.png";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-media-recovery-" + Guid.NewGuid().ToString("N"));

    public MediaJobRecoveryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string StateDir => Path.Combine(_root, "state");
    private string OutputRoot => Path.Combine(_root, "output");
    private string TemplatePath => Path.Combine(_root, "template.json");

    [Fact]
    public void The_job_file_keeps_only_the_newest_records_and_is_replaced_in_one_step()
    {
        var store = new MediaJobStore(StateDir);
        DateTime start = DateTime.UtcNow.AddHours(-1);
        List<MediaJobRecord> records = Enumerable.Range(0, MediaJobStore.MaximumRecords + 10)
            .Select(i => Record("job-" + i, "completed", start.AddSeconds(i)))
            .ToList();

        store.Save(() => records);

        IReadOnlyList<MediaJobRecord> loaded = store.Load();
        Assert.Equal(MediaJobStore.MaximumRecords, loaded.Count);
        Assert.DoesNotContain(loaded, record => record.Id == "job-0");
        Assert.Contains(loaded, record => record.Id == "job-" + (MediaJobStore.MaximumRecords + 9));
        Assert.False(File.Exists(store.FilePath + ".tmp"));
    }

    [Fact]
    public void An_unreadable_job_file_is_moved_aside_and_recovery_starts_empty()
    {
        Directory.CreateDirectory(StateDir);
        string path = Path.Combine(StateDir, MediaJobStore.FileName);
        File.WriteAllText(path, "{ not json");
        var store = new MediaJobStore(StateDir);

        Assert.Empty(store.Load());
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(StateDir, MediaJobStore.FileName + ".damaged-*.bak"));
    }

    [Fact]
    public async Task A_job_with_no_comfyui_prompt_is_failed_with_its_last_stage_and_finished_jobs_are_not_restored()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[]
        {
            Record("job-running", "running", DateTime.UtcNow),
            Record("job-done", "completed", DateTime.UtcNow.AddMinutes(-5))
        });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = Assert.Single(jobs.List());
        Assert.Equal("job-running", status.Id);
        Assert.Equal("failed", status.Status);
        Assert.Equal("Interrupted by restart", status.Stage);
        Assert.Contains("last stage: Generating image", status.Error);
        Assert.Equal("failed", Assert.Single(store.Load()).Status);
        Assert.Equal(0, comfy.CountRequests("POST /interrupt"));
    }

    [Theory]
    [InlineData("image")]
    [InlineData("img2img")]
    public async Task A_running_single_image_prompt_is_reattached_and_its_output_is_collected_when_it_finishes(string type)
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-reattach");
        // ComfyUI saves the image when the prompt finishes; it is already on disk so the collection cannot race the finish.
        WriteFakeOutput(promptId);
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-reattach", promptId, type) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(30));
        Assert.Equal("running", jobs.Get("job-a")!.Status);

        comfy.CompleteAll();
        MediaJobStatus done = await WaitForTerminalAsync(jobs, "job-a");

        Assert.Equal("completed", done.Status);
        Assert.Equal("fake-" + promptId + ".png", done.Asset!.FileName);
        Assert.Equal(FinishedImage, Convert.FromBase64String(done.Asset.Base64Data));
        Assert.Equal(0, comfy.CountRequests("POST /queue"));
        Assert.Equal(0, comfy.CountRequests("POST /interrupt"));
    }

    [Theory]
    [InlineData(365, true)]
    [InlineData(-365, false)]
    public async Task Reattach_watch_follows_elapsed_time_and_rechecks_at_the_exact_boundary(
        int utcJumpDays, bool finishesAtBoundary)
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        const string client = "parux-reattach-clock-owner";
        string recovered = await PostRawPromptAsync(comfy.BaseUrl, client);
        WriteFakeOutput(recovered);
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-clock", "running", DateTime.UtcNow, client, recovered) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        var clock = new ReattachClock();
        var jobs = new MediaJobService(new MediaGenerationService(null!, runner), store,
            reattachPollInterval: TimeSpan.FromMilliseconds(400)) { ReattachTimeProvider = clock };

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromMilliseconds(650));
        var first = await clock.TakeTimerAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(400), first.Delay);
        comfy.StartRunning = false;
        string unrelated = await PostRawPromptAsync(comfy.BaseUrl, "new-foreign-queued-client");
        clock.MoveUtc(utcJumpDays);
        clock.Advance(600, first);

        var last = await clock.TakeTimerAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(50), last.Delay);
        Assert.Equal("running", jobs.Get("job-clock")!.Status);
        Assert.Equal(0, comfy.CountRequests("POST /interrupt"));
        Assert.Equal(0, comfy.CountRequests("POST /queue"));
        if (finishesAtBoundary) comfy.Complete(recovered);
        clock.Advance(50, last);

        var terminal = await WaitForTerminalAsync(jobs, "job-clock");
        Assert.Equal(finishesAtBoundary ? "completed" : "failed", terminal.Status);
        Assert.Equal(finishesAtBoundary ? 0 : 1, comfy.CountRequests("POST /interrupt"));
        Assert.Equal(0, comfy.CountRequests("POST /queue"));
        Assert.Equal(unrelated, Assert.Single(comfy.OpenPrompts()).PromptId);
    }

    private sealed class ReattachClock : TimeProvider
    {
        private long _ticks;
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        private readonly global::System.Threading.Channels.Channel<Timer> _timers =
            global::System.Threading.Channels.Channel.CreateUnbounded<Timer>();

        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void MoveUtc(int days) => Interlocked.Add(ref _utcTicks, TimeSpan.FromDays(days).Ticks);
        public void Advance(long milliseconds, Timer timer)
        {
            Interlocked.Add(ref _ticks, milliseconds);
            timer.Fire();
        }
        public async Task<Timer> TakeTimerAsync() => await _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(callback, state, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.True(_timers.Writer.TryWrite(timer));
            return timer;
        }
        public sealed class Timer(TimerCallback callback, object? state, TimeSpan delay) : ITimer
        {
            private int _disposed;
            public TimeSpan Delay => delay;
            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    public async Task An_unreachable_reattach_yields_the_execution_gate_and_can_resume_when_comfyui_returns()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-reattach-yield");
        WriteFakeOutput(promptId);
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-reattach-yield", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        WriteTemplate();
        MediaJobService jobs = NewService(
            store,
            runner,
            async (_, _, ct) =>
            {
                string output = await runner.SubmitAndWaitAsync(
                    TemplatePath, _ => { }, "11", TimeSpan.FromMinutes(1), ct);
                return new MediaAsset
                {
                    FileName = Path.GetFileName(output),
                    MediaType = "image/png",
                    Base64Data = Convert.ToBase64String(new byte[] { 2 })
                };
            },
            TimeSpan.FromMilliseconds(20));

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(15));
        Assert.Equal("running", jobs.Get("job-a")!.Status);

        int queueProbesBeforeFailure = comfy.CountRequests("GET /queue");
        comfy.FailQueueReads = true;
        await WaitForRequestCountAsync(comfy, "GET /queue", queueProbesBeforeFailure + 1, TimeSpan.FromSeconds(2));
        MediaJobStatus second = jobs.Create(new MediaJobRequest { Type = "image", Prompt = "second" });
        await WaitForRequestCountAsync(comfy, "POST /prompt", 2, TimeSpan.FromSeconds(2));

        Assert.Equal("running", jobs.Get("job-a")!.Status);
        Assert.Equal("running", Assert.Single(store.Load().Where(record => record.Id == "job-a")).Status);

        comfy.FailQueueReads = false;
        comfy.CompleteAll();
        MediaJobStatus recovered = await WaitForTerminalAsync(jobs, "job-a");
        MediaJobStatus generated = await WaitForTerminalAsync(jobs, second.Id);

        Assert.Equal("completed", recovered.Status);
        Assert.Equal(FinishedImage, Convert.FromBase64String(recovered.Asset!.Base64Data));
        Assert.Equal("completed", generated.Status);
    }

    [Fact]
    public async Task A_prompt_that_finished_while_paritx_was_down_is_collected_during_recovery()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-finished");
        WriteFakeOutput(promptId);
        comfy.CompleteAll();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-finished", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-a")!;
        Assert.Equal("completed", status.Status);
        Assert.Equal(FinishedImage, Convert.FromBase64String(status.Asset!.Base64Data));
        MediaJobStatus listed = Assert.Single(jobs.List(metadataOnly: true));
        Assert.Equal(MobileContentAvailability.Inline, listed.MobileContentAvailability);
        Assert.Equal(MobileContentAvailability.Inline, jobs.GetMetadata("job-a")!.MobileContentAvailability);
        Assert.Empty(listed.Asset!.Base64Data);
        Assert.Null(listed.Asset.FilePath);
        Assert.Equal(FinishedImage, Convert.FromBase64String(jobs.Get("job-a")!.Asset!.Base64Data));
        Assert.Equal(0, comfy.CountRequests("POST /interrupt"));
    }

    [Fact]
    public async Task An_oversized_recovered_image_is_not_read_and_keeps_its_path_reference()
    {
        const long assumedRecoveryLimitBytes = 64L * 1024L * 1024L;
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-large-recovery");
        string outputPath = WriteSparseFakeOutput(promptId, assumedRecoveryLimitBytes + 1);
        comfy.CompleteAll();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-large", "running", DateTime.UtcNow, "parux-client-large-recovery", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        int readCount = 0;
        MediaJobService jobs = NewService(store, runner, recoveredOutputReader: _ =>
        {
            readCount++;
            return FinishedImage;
        });

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-large")!;
        Assert.Equal(0, readCount);
        Assert.Equal(assumedRecoveryLimitBytes + 1, new FileInfo(outputPath).Length);
        Assert.Equal("failed", status.Status);
        Assert.Equal("output_too_large_for_recovery", status.ErrorCode);
        Assert.NotNull(status.Asset);
        Assert.Empty(status.Asset.Base64Data);
        Assert.Equal(outputPath, ReadStringProperty(status.Asset, "FilePath"));
        Assert.Equal(outputPath, ReadStringProperty(Assert.Single(store.Load()), "AssetFilePath"));
        Assert.Equal(outputPath, Assert.Single(jobs.List()).Asset!.FilePath);
        MediaJobStatus mobile = Assert.Single(jobs.List(metadataOnly: true));
        Assert.Null(mobile.MobileContentAvailability);
        Assert.Null(jobs.GetMetadata("job-large")!.MobileContentAvailability);
        Assert.Empty(mobile.Asset!.Base64Data);
        Assert.Null(mobile.Asset.FilePath);
        Assert.Equal(Path.GetFileName(outputPath), mobile.Asset.FileName);
        Assert.Equal(0, readCount);

        int queueReadsBeforeNextRestart = comfy.CountRequests("GET /queue");
        MediaJobService nextRestart = NewService(store, runner);
        await nextRestart.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));
        MediaJobStatus? persistedStatus = nextRestart.Get("job-large");
        Assert.NotNull(persistedStatus);
        Assert.Equal("output_too_large_for_recovery", persistedStatus!.ErrorCode);
        Assert.Equal(outputPath, ReadStringProperty(persistedStatus.Asset, "FilePath"));
        Assert.Null(nextRestart.GetMetadata("job-large")!.MobileContentAvailability);
        Assert.Equal(queueReadsBeforeNextRestart, comfy.CountRequests("GET /queue"));
    }

    [Fact]
    public async Task A_recovered_image_at_exactly_the_recovery_limit_is_still_collected()
    {
        const long recoveryLimitBytes = 64L * 1024L * 1024L;
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-limit-recovery");
        WriteSparseFakeOutput(promptId, recoveryLimitBytes);
        comfy.CompleteAll();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-limit", "running", DateTime.UtcNow, "parux-client-limit-recovery", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        int readCount = 0;
        MediaJobService jobs = NewService(store, runner, recoveredOutputReader: _ =>
        {
            readCount++;
            return FinishedImage;
        });

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-limit")!;
        Assert.Equal(1, readCount);
        Assert.Equal("completed", status.Status);
        Assert.Null(status.ErrorCode);
        Assert.Equal(FinishedImage, Convert.FromBase64String(status.Asset!.Base64Data));
    }

    [Fact]
    public async Task An_unreachable_comfy_probe_reports_its_exception_type_not_its_transport_message()
    {
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-unreachable", "running", DateTime.UtcNow, "parux-client-unreachable", "prompt-unreachable") });
        ComfyWorkflowRunner runner = NewRunner("http://127.0.0.1:1");
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-unreachable")!;
        Assert.Equal("failed", status.Status);
        Assert.Contains("could not be checked after the restart", status.Error);
        Assert.DoesNotContain("127.0.0.1", status.Error);
        Assert.DoesNotContain("refused", status.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_recovered_video_is_referenced_by_path_without_reading_the_file()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-video-finished");
        string outputPath = WriteFakeOutput(promptId);
        comfy.CompleteAll();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-video", "running", DateTime.UtcNow, "parux-client-video-finished", promptId, type: "video") });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        int readCount = 0;
        MediaJobService jobs = NewService(store, runner, recoveredOutputReader: _ =>
        {
            readCount++;
            return FinishedImage;
        });

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-video")!;
        Assert.Equal(0, readCount);
        Assert.Equal("completed", status.Status);
        Assert.NotNull(status.Asset);
        Assert.Empty(status.Asset.Base64Data);
        Assert.Equal(outputPath, ReadStringProperty(status.Asset, "FilePath"));
        Assert.Equal(outputPath, ReadStringProperty(Assert.Single(store.Load()), "AssetFilePath"));

        int queueReadsBeforeNextRestart = comfy.CountRequests("GET /queue");
        MediaJobService nextRestart = NewService(store, runner);
        await nextRestart.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));
        MediaJobStatus? persistedStatus = nextRestart.Get("job-video");
        Assert.NotNull(persistedStatus);
        Assert.Equal("completed", persistedStatus!.Status);
        Assert.Equal(outputPath, ReadStringProperty(persistedStatus.Asset, "FilePath"));
        Assert.Equal(queueReadsBeforeNextRestart, comfy.CountRequests("GET /queue"));
    }

    [Fact]
    public async Task An_empty_legacy_video_cannot_complete_or_prevent_recovery_of_a_sibling()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        const string emptyClient = "parux-client-empty-legacy-video", goodClient = "parux-client-good-legacy-video";
        string emptyPrompt = await PostRawPromptAsync(comfy.BaseUrl, emptyClient);
        string goodPrompt = await PostRawPromptAsync(comfy.BaseUrl, goodClient);
        string emptyPath = WriteFakeOutput(emptyPrompt);
        string goodPath = WriteFakeOutput(goodPrompt);
        File.WriteAllBytes(emptyPath, []);
        comfy.CompleteAll();

        var store = new MediaJobStore(StateDir);
        store.Save(() => new[]
        {
            Record("video-empty", "running", DateTime.UtcNow, emptyClient, emptyPrompt, type: "video"),
            Record("video-good", "running", DateTime.UtcNow, goodClient, goodPrompt, type: "video")
        });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus failed = jobs.Get("video-empty")!;
        Assert.Equal("failed", failed.Status);
        Assert.Equal("media_recovery_output_failed", failed.ErrorCode);
        Assert.Null(failed.Asset);
        Assert.Null(store.Load().Single(row => row.Id == "video-empty").AssetFilePath);
        Assert.Equal(0, new FileInfo(emptyPath).Length);

        MediaJobStatus good = jobs.Get("video-good")!;
        Assert.Equal("completed", good.Status);
        Assert.Equal(goodPath, good.Asset!.FilePath);
        Assert.Empty(good.Asset.Base64Data);
        Assert.Equal(FinishedImage, File.ReadAllBytes(goodPath));
    }

    [Fact]
    public async Task Recovery_collection_failure_uses_a_typed_status_and_logs_raw_exception_locally()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-recovery-error");
        WriteFakeOutput(promptId);
        comfy.CompleteAll();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-recovery-error", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        var logger = new CapturingLogger<MediaJobService>();
        var injectedException = new IOException("Could not read " + InjectedRecoveryErrorPath);
        MediaJobService jobs = NewService(store, runner,
            recoveredOutputReader: _ => throw injectedException,
            logger: logger);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-a")!;
        Assert.Equal("failed", status.Status);
        Assert.Equal("The finished media output could not be collected after restart.", status.Error);
        Assert.Equal("media_recovery_output_failed", status.ErrorCode);
        Assert.Same(injectedException, Assert.Single(logger.Exceptions));
        Assert.Contains(InjectedRecoveryErrorPath, injectedException.Message);
        Assert.DoesNotContain(InjectedRecoveryErrorPath, JsonSerializer.Serialize(status));
        Assert.DoesNotContain(InjectedRecoveryErrorPath, string.Join(Environment.NewLine, logger.Messages));
        Assert.DoesNotContain(InjectedRecoveryErrorPath, File.ReadAllText(store.FilePath));
        Assert.Equal("media_recovery_output_failed", Assert.Single(store.Load()).ErrorCode);
    }

    [Fact]
    public async Task Reattached_collection_failure_uses_a_typed_status_and_logs_raw_exception_locally()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-reattach-error");
        WriteFakeOutput(promptId);
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-reattach-error", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        var logger = new CapturingLogger<MediaJobService>();
        var injectedException = new IOException("Could not read " + InjectedRecoveryErrorPath);
        MediaJobService jobs = NewService(store, runner,
            reattachPollInterval: TimeSpan.FromMilliseconds(10),
            recoveredOutputReader: _ => throw injectedException,
            logger: logger);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));
        Assert.Equal("running", jobs.Get("job-a")!.Status);

        comfy.CompleteAll();
        MediaJobStatus status = await WaitForTerminalAsync(jobs, "job-a");

        Assert.Equal("failed", status.Status);
        Assert.Equal("The reattached media job could not be collected after restart.", status.Error);
        Assert.Equal("media_recovery_failed", status.ErrorCode);
        Assert.Same(injectedException, Assert.Single(logger.Exceptions));
        Assert.Contains(InjectedRecoveryErrorPath, injectedException.Message);
        Assert.DoesNotContain(InjectedRecoveryErrorPath, JsonSerializer.Serialize(status));
        Assert.DoesNotContain(InjectedRecoveryErrorPath, string.Join(Environment.NewLine, logger.Messages));
        Assert.DoesNotContain(InjectedRecoveryErrorPath, File.ReadAllText(store.FilePath));
        Assert.Equal("media_recovery_failed", Assert.Single(store.Load()).ErrorCode);
    }

    [Fact]
    public async Task A_running_prompt_that_cannot_be_collected_after_a_restart_is_stopped_and_the_job_is_failed()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-video");
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-v", "running", DateTime.UtcNow, "parux-client-video", promptId, type: "video") });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-v")!;
        Assert.Equal("failed", status.Status);
        Assert.Contains("It was stopped.", status.Error);
        Assert.Equal(1, comfy.CountRequests("POST /interrupt"));
        Assert.Empty(comfy.OpenPrompts());
    }

    [Fact]
    public async Task An_output_path_that_leaves_the_output_root_is_refused()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-escape");
        // ComfyUI reports a saved image under a folder outside the output root.
        comfy.OutputSubfolder = "..\\..\\outside";
        comfy.CompleteAll();
        using var http = new HttpClient();

        ComfyPromptRecovery.Probe probe = await ComfyPromptRecovery.ProbeAsync(
            http, comfy.BaseUrl, OutputRoot, new[] { "parux-client-escape" }, new[] { promptId }, CancellationToken.None);

        Assert.Equal(ComfyPromptRecovery.State.Failed, probe.State);
        Assert.Null(probe.OutputPath);
    }

    [Fact]
    public async Task A_non_successful_history_response_is_unreachable()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        comfy.FailHistoryReads = true;
        using var http = new HttpClient();

        ComfyPromptRecovery.Probe probe = await ComfyPromptRecovery.ProbeAsync(
            http, comfy.BaseUrl, OutputRoot, Array.Empty<string>(), new[] { "prompt-500" }, CancellationToken.None);

        Assert.Equal(ComfyPromptRecovery.State.Unreachable, probe.State);
    }

    [Fact]
    public async Task Completed_history_without_outputs_is_a_failed_prompt_instead_of_crashing_recovery()
    {
        using var http = new HttpClient(new MissingOutputsHistoryHandler());

        ComfyPromptRecovery.Probe probe = await ComfyPromptRecovery.ProbeAsync(
            http, "http://comfy.test", OutputRoot, Array.Empty<string>(), new[] { "prompt-no-output" }, CancellationToken.None);

        Assert.Equal(ComfyPromptRecovery.State.Failed, probe.State);
        Assert.Null(probe.OutputPath);
    }

    private sealed class MissingOutputsHistoryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.RequestUri!.AbsolutePath == "/queue"
                ? "{\"queue_running\":[],\"queue_pending\":[]}"
                : "{\"prompt-no-output\":{\"status\":{\"completed\":true,\"status_str\":\"success\"}}}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task A_bad_recovered_output_path_fails_only_its_job_and_recovery_continues()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        string badPromptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-bad-output-path");
        string goodPromptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-good-output-path");
        WriteFakeOutput(badPromptId);
        WriteFakeOutput(goodPromptId);
        comfy.CompleteAll();
        comfy.OutputSubfolderForPrompt = id => id == badPromptId ? "\0" : string.Empty;

        var store = new MediaJobStore(StateDir);
        DateTime now = DateTime.UtcNow;
        store.Save(() => new[]
        {
            Record("job-bad-output-path", "running", now, "parux-client-bad-output-path", badPromptId),
            Record("job-good-output-path", "running", now.AddSeconds(1), "parux-client-good-output-path", goodPromptId)
        });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        Assert.Equal("failed", jobs.Get("job-bad-output-path")!.Status);
        MediaJobStatus good = jobs.Get("job-good-output-path")!;
        Assert.Equal("completed", good.Status);
        Assert.Equal(FinishedImage, Convert.FromBase64String(good.Asset!.Base64Data));
        Assert.Equal(1, comfy.CountRequests("GET /history/" + badPromptId));
        Assert.Equal(1, comfy.CountRequests("GET /history/" + goodPromptId));
    }

    [Fact]
    public async Task A_successful_empty_history_response_stays_gone()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        using var http = new HttpClient();

        ComfyPromptRecovery.Probe probe = await ComfyPromptRecovery.ProbeAsync(
            http, comfy.BaseUrl, OutputRoot, Array.Empty<string>(), new[] { "prompt-missing" }, CancellationToken.None);

        Assert.Equal(ComfyPromptRecovery.State.Gone, probe.State);
    }

    [Fact]
    public async Task When_comfyui_cannot_be_checked_after_a_restart_the_job_says_so_instead_of_guessing()
    {
        var comfy = await FakeComfyUi.StartAsync();
        string baseUrl = comfy.BaseUrl;
        await comfy.DisposeAsync();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-unknown", "prompt-unknown") });
        ComfyWorkflowRunner runner = NewRunner(baseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-a")!;
        Assert.Equal("failed", status.Status);
        Assert.Contains("could not be checked after the restart", status.Error);
    }

    [Fact]
    public async Task A_submission_that_cannot_be_recorded_is_never_sent_to_comfyui()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        WriteTemplate();
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        ComfyWorkflowRunner.SubmissionObserver.Value = (_, promptId, _) =>
        {
            if (promptId == null) throw new IOException("The job file cannot be written.");
        };
        try
        {
            await Assert.ThrowsAsync<IOException>(() => runner.SubmitAndWaitAsync(
                TemplatePath, _ => { }, "11", TimeSpan.FromSeconds(30), CancellationToken.None));
        }
        finally
        {
            ComfyWorkflowRunner.SubmissionObserver.Value = null;
        }

        Assert.Equal(0, comfy.CountRequests("POST /prompt"));
    }

    [Fact]
    public async Task The_submission_observer_records_the_client_id_before_the_post_and_the_prompt_id_after_it()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync();
        WriteTemplate();
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        var events = new List<(string ClientId, string? PromptId, string SaveNodeId)>();
        ComfyWorkflowRunner.SubmissionObserver.Value = (clientId, promptId, saveNodeId) => events.Add((clientId, promptId, saveNodeId));
        try
        {
            Task<string> submit = runner.SubmitAndWaitAsync(TemplatePath, _ => { }, "11", TimeSpan.FromMinutes(1), CancellationToken.None);
            await comfy.WaitForPromptAsync();
            var prompts = comfy.OpenPrompts();
            comfy.CompleteAll();
            await submit;

            Assert.Equal(2, events.Count);
            Assert.Null(events[0].PromptId);
            Assert.Equal(prompts[0].ClientId, events[0].ClientId);
            Assert.Equal(prompts[0].PromptId, events[1].PromptId);
            Assert.Equal(events[0].ClientId, events[1].ClientId);
            Assert.Equal("11", events[0].SaveNodeId);
            Assert.Equal("11", events[1].SaveNodeId);
        }
        finally
        {
            ComfyWorkflowRunner.SubmissionObserver.Value = null;
        }
    }

    [Fact]
    public async Task A_custom_submission_persists_its_save_node_for_restart_recovery()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        WriteTemplate();
        var store = new MediaJobStore(StateDir);
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);
        MediaJobRecord record = Record("job-submission", "running", DateTime.UtcNow, type: "custom");
        record.CustomWorkflowId = "workflow-a";
        AddEntryAndAttachSubmissionObserver(jobs, record);

        const string saveNodeId = "42";
        Task<string> submit = runner.SubmitAndWaitAsync(
            TemplatePath, _ => { }, saveNodeId, TimeSpan.FromSeconds(10), CancellationToken.None);
        try
        {
            await comfy.WaitForPromptAsync();
            MediaJobRecord persisted = Assert.Single(store.Load());
            Assert.Equal(saveNodeId, persisted.SaveNodeId);
            Assert.Single(persisted.PromptIds);

            string promptId = Assert.Single(comfy.OpenPrompts()).PromptId;
            string savedFileName = "custom-submit-output-" + promptId + ".png";
            comfy.ConfigureHistoryOutputs(promptId, saveNodeId, savedFileName);
            WriteFakeOutput(savedFileName, FinishedImage);
            comfy.CompleteAll();
            await submit;
        }
        finally
        {
            ClearJobObservers(jobs);
        }
    }

    // Exercise the same service observer used during generation while keeping this test independent of local runtime setup.
    private static void AddEntryAndAttachSubmissionObserver(MediaJobService jobs, MediaJobRecord record)
    {
        const BindingFlags nonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags nonPublicStatic = BindingFlags.Static | BindingFlags.NonPublic;
        MethodInfo createEntry = typeof(MediaJobService).GetMethod("EntryFromRecord", nonPublicStatic)!;
        object entry = createEntry.Invoke(null, new object[] { record })!;
        FieldInfo jobsField = typeof(MediaJobService).GetField("_jobs", nonPublicInstance)!;
        object dictionary = jobsField.GetValue(jobs)!;
        MethodInfo tryAdd = dictionary.GetType().GetMethods()
            .Single(method => method.Name == "TryAdd" && method.GetParameters().Length == 2);
        Assert.True((bool)tryAdd.Invoke(dictionary, new[] { (object)record.Id, entry })!);
        MethodInfo attach = typeof(MediaJobService).GetMethod("SetJobObservers", nonPublicInstance)!;
        attach.Invoke(jobs, new[] { entry });
    }

    private static void ClearJobObservers(MediaJobService jobs)
    {
        typeof(MediaJobService).GetMethod("ClearJobObservers", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, null);
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("changed", false)]
    [InlineData("legacy", false)]
    [InlineData("legacy-names-only", false)]
    [InlineData("companion-changed", false)]
    [InlineData("unresolved-client", false)]
    [InlineData("unresolved-prompt", false)]
    public async Task Recovery_only_posts_an_unattempted_clip_with_matching_saved_loader_choices(string receipt, bool expectedSubmission)
    {
        using IDisposable localRoot = LocalAiPaths.UseRootForTests(Path.Combine(_root, "localai"));
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true, videoOutput: true);
        const string firstClientId = "parux-client-cancel-clip-1";
        string firstPromptId = await PostRawPromptAsync(comfy.BaseUrl, firstClientId);
        string runId = Guid.NewGuid().ToString("N");
        string firstFile = "PaRuX_" + runId + "_clip_1_fixture.mp4";
        comfy.SetOutputFileName(firstPromptId, firstFile, "LocalAI_videos");
        WriteFakeVideoOutput(firstFile, Encoding.ASCII.GetBytes("clip-one"));
        comfy.Complete(firstPromptId);

        string firstPath = Path.Combine(OutputRoot, "LocalAI_videos", firstFile);
        var record = Record("job-video-cancel", "running", DateTime.UtcNow, type: "video");
        record.Width = 640;
        record.Height = 360;
        record.DurationSeconds = 73d / 24;
        record.Fps = 24;
        record.Steps = 20;
        record.ClientIds = new List<string> { firstClientId };
        record.PromptIds = new List<string> { firstPromptId };
        record.VideoRunId = runId;
        record.VideoPrompt = "a continuous shot of a lighthouse at dusk";
        record.VideoRequestedFrames = 73;
        ConfigAssets.EnsureAll();
        var graph = JsonNode.Parse(ConfigAssets.ReadEmbedded("wan-video-smoke-api.json")!)!.AsObject();
        if (receipt == "companion-changed")
            graph["prompt"]!["2"]!["inputs"]!["clip_name"] = "previous-text-encoder.safetensors";
        var defaultLoaders = Assert.IsType<VideoSubmissionModels.Checkpoints>(
            VideoSubmissionModels.ReadContinuation(graph, VideoFamilyContracts.Wan));
        record.VideoContinuationLoaders = receipt switch
        {
            "matching" or "companion-changed" or "unresolved-client" or "unresolved-prompt" => defaultLoaders,
            "legacy-names-only" => defaultLoaders with { LoaderBundleSha256 = null },
            "changed" => defaultLoaders with { Primary = "previous-selection.safetensors" },
            _ => null
        };
        record.VideoClips = new List<MediaVideoClipRecord>
        {
            new() { FrameCount = 49, ClientId = firstClientId, PromptId = firstPromptId, OutputPath = firstPath },
            new() { FrameCount = 25 }
        };
        if (receipt == "unresolved-client")
        {
            record.VideoClips[1].ClientId = "parux-missing-acceptance-response";
            record.ClientIds.Add(record.VideoClips[1].ClientId!);
        }
        if (receipt == "unresolved-prompt")
        {
            record.VideoClips[1].PromptId = "absent-provider-prompt";
            record.PromptIds.Add(record.VideoClips[1].PromptId!);
        }
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });

        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        runner.MediaTempRoot = Path.Combine(_root, "media-temp");
        runner.MediaProcessOverride = (args, outputPath, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            // Valid 640x360 one-bit grayscale PNG for the recovered Wan request.
            File.WriteAllBytes(outputPath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFoAQAAAADvSXf8AAAAMklEQVR42u3BAQ0AAADCoPdP7ewBFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA3cegAATDOVLsAAAAASUVORK5CYII="));
            return Task.CompletedTask;
        };
        MediaJobService jobs = NewService(store, runner);

        // The first clip finished while PaRuX was down, so recovery generates the second clip itself and waits on ComfyUI.
        Task recovery = jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(30));
        if (expectedSubmission)
        {
            await comfy.WaitForPromptAsync(2);
            Assert.True(jobs.Cancel("job-video-cancel"));
        }

        await recovery.WaitAsync(TimeSpan.FromSeconds(20));
        MediaJobStatus status = jobs.Get("job-video-cancel")!;
        Assert.Equal(expectedSubmission ? "cancelled" : "failed", status.Status);
        Assert.Null(status.Asset);
        Assert.Equal(expectedSubmission ? 2 : 1, comfy.CountRequests("POST /prompt"));
        if (!expectedSubmission)
        {
            bool unresolved = receipt.StartsWith("unresolved-", StringComparison.Ordinal);
            Assert.Equal(unresolved ? "video_continuation_submission_unresolved" : "video_continuation_checkpoint_changed",
                status.ErrorCode);
            Assert.Equal(Encoding.ASCII.GetBytes("clip-one"), File.ReadAllBytes(firstPath));
            if (receipt is "legacy" or "legacy-names-only" || unresolved)
                Assert.Equal(0, comfy.CountRequests("POST /upload/image"));
        }
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("changed", false)]
    [InlineData("old", false)]
    [InlineData("newly-finished", true)]
    public async Task Recovered_reviewed_story_submits_only_after_exact_private_continuity_source(
        string outcome, bool expectedSubmission)
    {
        using IDisposable localRoot = LocalAiPaths.UseRootForTests(Path.Combine(_root, "localai"));
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true, videoOutput: true);
        const string clientId = "parux-reviewed-story-clip-one";
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, clientId);
        string runId = Guid.NewGuid().ToString("N");
        string file = "PaRuX_" + runId + "_clip_1_fixture.mp4";
        string path = Path.Combine(OutputRoot, "LocalAI_videos", file);
        byte[] reviewed = StoryVideoContinuitySourceTests.Fixture(false);
        byte[] actual = StoryVideoContinuitySourceTests.Fixture(outcome == "changed");
        var expected = StoryVideoContinuitySourceTests.Witness(reviewed);
        Assert.Equal(reviewed.Length, actual.Length);
        WriteFakeVideoOutput(file, actual);
        comfy.SetOutputFileName(promptId, file, "LocalAI_videos");
        comfy.Complete(promptId);

        string jobId = Guid.NewGuid().ToString("N");
        var record = Record(jobId, "running", DateTime.UtcNow, type: "video");
        record.Width = 640;
        record.Height = 352;
        record.DurationSeconds = 73d / 24;
        record.Fps = 24;
        record.Steps = 20;
        record.HasSourceImage = true;
        record.ClientIds = [clientId];
        record.PromptIds = [promptId];
        record.VideoRunId = runId;
        record.VideoPrompt = "a continuous shot of a lighthouse";
        record.VideoRequestedFrames = 73;
        ConfigAssets.EnsureAll();
        using (MediaRoutingContext.Begin(record.Prompt))
        {
            var effective = VideoFamilyContracts.RequireStartImageCheckpoint(MediaCheckpointResolution.ResolveForJob("video"));
            var family = VideoFamilyContracts.For(effective);
            record.VideoFamilyId = family.FamilyId;
            record.VideoStartImageRoute = QueuedVideoRouteObservation.Observe(effective, family,
                new VideoRenderPlan(640, 352, 24, 73, [49, 25]));
        }
        var graph = JsonNode.Parse(ConfigAssets.ReadEmbedded("wan-video-smoke-api.json")!)!.AsObject();
        record.VideoContinuationLoaders = Assert.IsType<VideoSubmissionModels.Checkpoints>(
            VideoSubmissionModels.ReadContinuation(graph, VideoFamilyContracts.Wan));
        record.StoryClip = new StoryCoreClip(new StoryClipBinding(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")),
            new string('A', 64), null, false, 1, outcome == "old" ? 0 : StoryVideoContinuitySource.Version);
        record.VideoClips =
        [
            new()
            {
                FrameCount = 49, ClientId = clientId, PromptId = promptId,
                OutputPath = outcome == "newly-finished" ? null : path,
                IntermediateWitness = outcome is "old" or "newly-finished" ? null : expected
            },
            new() { FrameCount = 25 }
        ];
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });

        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        runner.MediaTempRoot = Path.Combine(_root, "media-temp");
        int decoderCalls = 0;
        runner.MediaProcessOverride = (args, outputPath, _) =>
        {
            decoderCalls++;
            Assert.Contains("verified-clip-", args[args.ToList().IndexOf("-i") + 1], StringComparison.Ordinal);
            Assert.Equal(reviewed, File.ReadAllBytes(args[args.ToList().IndexOf("-i") + 1]));
            MediaVideoClipRecord persisted = Assert.Single(store.Load()).VideoClips[0];
            Assert.Equal(expected, persisted.IntermediateWitness);
            Assert.Equal(path, persisted.OutputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllBytes(outputPath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFgAQAAAAADGvWRAAAAMklEQVR42u3BMQEAAADCoPVPbQwfoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOBvb2AAAdIANWAAAAAASUVORK5CYII="));
            return Task.CompletedTask;
        };
        MediaJobService jobs = NewService(store, runner);
        Task recovery = jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(30));
        if (expectedSubmission)
        {
            await comfy.WaitForPromptAsync(2);
            Assert.True(jobs.Cancel(jobId));
        }
        await recovery.WaitAsync(TimeSpan.FromSeconds(20));
        MediaJobStatus status = jobs.Get(jobId)!;
        Assert.Equal(expectedSubmission ? "cancelled" : "failed", status.Status);
        Assert.Equal(expectedSubmission ? 2 : 1, comfy.CountRequests("POST /prompt"));
        Assert.Equal(expectedSubmission ? 1 : 0, comfy.CountRequests("POST /upload/image"));
        Assert.Equal(expectedSubmission ? 1 : 0, decoderCalls);
        if (!expectedSubmission)
        {
            Assert.Equal("video_continuation_source_changed", status.ErrorCode);
            Assert.Equal(actual, File.ReadAllBytes(path));
        }
    }

    [Theory]
    [InlineData("wan2.2-14b", 24, true, false)]
    [InlineData("unknown-video-family", 16, true, false)]
    [InlineData("wan2.2-14b", 16, false, false)]
    [InlineData("wan2.2-14b", 16, true, true)]
    public async Task Finished_video_recovery_requires_a_consistent_journal_clock_and_complete_framing(
        string familyId, int fps, bool completeEnvelope, bool expectedToRecover)
    {
        string videoDirectory = Path.Combine(OutputRoot, "LocalAI_videos");
        Directory.CreateDirectory(videoDirectory);
        var record = Record("job-video-clock", "running", DateTime.UtcNow, type: "video");
        string finalPath = KnownDirectVideo(record, videoDirectory, familyId, fps, 17);
        // Structural fixture only: ftyp, nonempty mdat and moov.
        byte[] original = completeEnvelope
            ? Convert.FromHexString("000000106674797069736F6D00000000000000096D64617401000000106D6F6F760000000000000000")
            : Encoding.ASCII.GetBytes("synthetic unfinished video");
        File.WriteAllBytes(finalPath, original);
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });
        ComfyWorkflowRunner runner = NewRunner("http://127.0.0.1:9");
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-video-clock")!;
        Assert.Equal(expectedToRecover ? "completed" : "failed", status.Status);
        Assert.Equal(expectedToRecover ? null : "media_recovery_output_failed", status.ErrorCode);
        Assert.Equal(expectedToRecover ? (int?)16 : null, status.Asset?.Fps);
        Assert.Equal(original, File.ReadAllBytes(finalPath));
        Assert.Equal(status.Status, Assert.Single(store.Load()).Status);
    }

    [Fact]
    public async Task An_oversized_recovered_video_is_referenced_by_path_and_survives_the_next_restart()
    {
        string videoDirectory = Path.Combine(OutputRoot, "LocalAI_videos");
        Directory.CreateDirectory(videoDirectory);
        var record = Record("job-video", "running", DateTime.UtcNow, type: "video");
        string finalPath = KnownDirectVideo(record, videoDirectory, family: null, fps: 24, frames: 25);
        using (var sparse = new FileStream(finalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            long length = MediaJobService.MaximumRecoveredArtifactBytes + 1;
            byte[] headers = Convert.FromHexString(
                "000000106674797069736F6D00000000000000106D6F6F760000000000000000000000006D646174");
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(headers.AsSpan(32, 4),
                checked((uint)(length - 32)));
            sparse.Write(headers);
            sparse.SetLength(length);
        }
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });
        ComfyWorkflowRunner runner = NewRunner("http://127.0.0.1:9");
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-video")!;
        Assert.Equal("completed", status.Status);
        Assert.NotNull(status.Asset);
        Assert.Empty(status.Asset.Base64Data);
        Assert.Equal(finalPath, ReadStringProperty(status.Asset, "FilePath"));
        Assert.Equal(finalPath, ReadStringProperty(Assert.Single(store.Load()), "AssetFilePath"));
        Assert.Equal(finalPath, Assert.Single(jobs.List()).Asset!.FilePath);
        MediaJobStatus mobile = Assert.Single(jobs.List(metadataOnly: true));
        Assert.Equal(MobileContentAvailability.DesktopOnly, mobile.MobileContentAvailability);
        Assert.Equal(MobileContentAvailability.DesktopOnly, jobs.GetMetadata("job-video")!.MobileContentAvailability);
        Assert.Empty(mobile.Asset!.Base64Data);
        Assert.Null(mobile.Asset.FilePath);
        Assert.Equal(Path.GetFileName(finalPath), mobile.Asset.FileName);

        MediaJobService nextRestart = NewService(store, runner);
        await nextRestart.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));
        MediaJobStatus? persistedStatus = nextRestart.Get("job-video");
        Assert.NotNull(persistedStatus);
        Assert.Equal("completed", persistedStatus!.Status);
        Assert.Equal(finalPath, ReadStringProperty(persistedStatus.Asset, "FilePath"));
        Assert.Equal(MobileContentAvailability.DesktopOnly, nextRestart.GetMetadata("job-video")!.MobileContentAvailability);
    }

    [Fact]
    public async Task A_cancelled_reattach_queued_behind_another_jobs_gate_stops_after_the_gate_wait_bound()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-reattach-cancel");
        WriteFakeOutput(promptId);
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-a", "running", DateTime.UtcNow, "parux-client-reattach-cancel", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        var holderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaJobService jobs = NewService(
            store,
            runner,
            async (_, _, ct) =>
            {
                // A second job that keeps the execution gate until the test releases it.
                holderStarted.TrySetResult();
                await releaseHolder.Task.WaitAsync(ct);
                return new MediaAsset
                {
                    FileName = "holder.png",
                    MediaType = "image/png",
                    Base64Data = Convert.ToBase64String(new byte[] { 3 })
                };
            },
            TimeSpan.FromMilliseconds(20),
            cancelGateWait: TimeSpan.FromMilliseconds(200));
        try
        {
            await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(60));
            Assert.Equal("running", jobs.Get("job-a")!.Status);

            // The reattach now yields the gate between unreachable probes, so the next job can take it.
            int queueProbesBeforeFailure = comfy.CountRequests("GET /queue");
            comfy.FailQueueReads = true;
            await WaitForRequestCountAsync(comfy, "GET /queue", queueProbesBeforeFailure + 1, TimeSpan.FromSeconds(2));
            jobs.Create(new MediaJobRequest { Type = "image", Prompt = "holder" });
            await holderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // ComfyUI answers again with an empty queue, so the stop itself is quick. Only the gate can hold it back.
            comfy.FailQueueReads = false;
            comfy.CompleteAll();
            Assert.True(jobs.Cancel("job-a"));

            MediaJobStatus cancelled = await WaitForTerminalAsync(jobs, "job-a");
            Assert.Equal("cancelled", cancelled.Status);
        }
        finally
        {
            releaseHolder.TrySetResult();
        }
    }

    [Fact]
    public async Task A_custom_workflow_reattaches_using_its_saved_node_and_persists_that_node()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-custom-recovery");
        const string saveNodeId = "42";
        string savedFileName = "custom-output-" + promptId + ".png";
        string otherNodeFileName = "unrelated-output-" + promptId + ".png";
        comfy.ConfigureHistoryOutputs(promptId, saveNodeId, savedFileName, "PreviewImage-" + promptId + ".png",
            alternateNodeId: "11", alternateFileName: otherNodeFileName);
        WriteFakeOutput(savedFileName, FinishedImage);
        WriteFakeOutput(otherNodeFileName, Encoding.ASCII.GetBytes("wrong-node-output"));

        MediaJobRecord record = Record("job-custom", "running", DateTime.UtcNow,
            "parux-client-custom-recovery", promptId, type: "custom");
        record.CustomWorkflowId = "workflow-a";
        record.SaveNodeId = saveNodeId;
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        MediaJobService jobs = NewService(store, runner);

        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(30));
        Assert.Equal("running", jobs.Get("job-custom")!.Status);

        comfy.CompleteAll();
        MediaJobStatus done = await WaitForTerminalAsync(jobs, "job-custom");

        Assert.Equal("completed", done.Status);
        Assert.Equal(savedFileName, done.Asset!.FileName);
        Assert.Equal(FinishedImage, Convert.FromBase64String(done.Asset.Base64Data));
        Assert.Equal(saveNodeId, Assert.Single(store.Load()).SaveNodeId);
        Assert.Equal(1, comfy.CountRequests("POST /prompt"));
    }

    [Fact]
    public async Task A_comfyui_temp_preview_history_entry_is_skipped_in_favour_of_the_saved_output()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        WriteTemplate();
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        Task<string> submit = runner.SubmitAndWaitAsync(
            TemplatePath, _ => { }, "11", TimeSpan.FromSeconds(10), CancellationToken.None);
        await comfy.WaitForPromptAsync();
        string promptId = Assert.Single(comfy.OpenPrompts()).PromptId;
        string savedFileName = "saved-output-" + promptId + ".png";
        comfy.ConfigureHistoryOutputs(promptId, "11", savedFileName, "PreviewImage-" + promptId + ".png");
        WriteFakeOutput(savedFileName, FinishedImage);
        comfy.CompleteAll();

        string path = await submit;

        Assert.Equal(Path.Combine(OutputRoot, savedFileName), path);
    }

    [Fact]
    public async Task Recovered_video_file_that_cannot_be_read_is_failed_with_a_typed_status_and_logs_locally()
    {
        string videoDirectory = Path.Combine(OutputRoot, "LocalAI_videos");
        Directory.CreateDirectory(videoDirectory);
        var record = Record("job-video", "running", DateTime.UtcNow, type: "video");
        string finalPath = KnownDirectVideo(record, videoDirectory, family: null, fps: 24, frames: 25);
        File.WriteAllBytes(finalPath, Encoding.ASCII.GetBytes("final-video-bytes"));
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });
        ComfyWorkflowRunner runner = NewRunner("http://127.0.0.1:9");
        var logger = new CapturingLogger<MediaJobService>();
        MediaJobService jobs = NewService(store, runner, logger: logger);

        // An exclusive handle makes the recovered read fail the way a locked output file does.
        using (var locked = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get("job-video")!;
        Assert.Equal("failed", status.Status);
        Assert.Equal("The finished media output could not be collected after restart.", status.Error);
        Assert.Equal("media_recovery_output_failed", status.ErrorCode);
        IOException raw = Assert.IsType<IOException>(Assert.Single(logger.Exceptions));
        Assert.Contains(finalPath, raw.Message);
        Assert.DoesNotContain(finalPath, JsonSerializer.Serialize(status));
        Assert.DoesNotContain(finalPath, string.Join(Environment.NewLine, logger.Messages));
        Assert.Equal("media_recovery_output_failed", Assert.Single(store.Load()).ErrorCode);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("trimmed-exact", true)]
    [InlineData("legacy-direct", true)]
    [InlineData("short", false)]
    [InlineData("untrimmed", false)]
    [InlineData("wrong-plan", false)]
    [InlineData("wrong-clip-owner", false)]
    [InlineData("legacy-ambiguous", false)]
    [InlineData("missing-final", false)]
    [InlineData("folder-case", false)]
    public async Task Saved_ordinary_assembly_recovers_only_its_exact_planned_sample_count(string variant, bool expected)
    {
        string directory = Directory.CreateDirectory(Path.Combine(OutputRoot, "LocalAI_videos")).FullName;
        var record = Record("job-video-assembly", "running", DateTime.UtcNow, type: "video");
        string runId = Guid.NewGuid().ToString("N");
        int requested = variant == "trimmed-exact" ? 16 : variant == "legacy-direct" ? 25 : 72;
        uint actual = (uint)(requested + (variant == "short" ? -1 : variant == "untrimmed" ? 1 : 0));
        bool direct = variant == "legacy-direct";
        string path = Path.Combine(directory, "PaRuX_" + (direct ? runId + "_clip_1_fixture" : Guid.NewGuid().ToString("N")) + ".mp4");
        byte[] bytes = direct
            ? Convert.FromHexString("000000106674797069736F6D00000000000000096D64617401000000106D6F6F760000000000000000")
            : VideoConcatFileTests.Joined(actual, actual);
        if (variant != "missing-final") File.WriteAllBytes(path, bytes);
        record.VideoFinalPath = path;
        if (variant != "legacy-ambiguous")
        {
            record.VideoRunId = runId;
            record.VideoPrompt = "fixture sequence";
            record.VideoRequestedFrames = requested;
            record.Fps = 24;
            record.Width = 640;
            record.Height = 352;
            int[] frames = direct ? [25] : variant == "trimmed-exact" ? [17] : [49, 25];
            for (int i = 0; i < frames.Length; i++)
                record.VideoClips.Add(new()
                {
                    FrameCount = frames[i],
                    OutputPath = Path.Combine(directory, $"PaRuX_{runId}_clip_{i + 1}_fixture.mp4")
                });
            if (variant == "wrong-plan") record.VideoClips[1].FrameCount = 29;
            if (variant == "wrong-clip-owner")
                record.VideoClips[1].OutputPath = Path.Combine(directory, "PaRuX_other_clip_2_fixture.mp4");
            if (variant == "folder-case")
            {
                string alias = Path.Combine(OutputRoot, "LOCALAI_VIDEOS");
                record.VideoClips[1].OutputPath = Path.Combine(alias, Path.GetFileName(record.VideoClips[1].OutputPath)!);
                expected = OperatingSystem.IsWindows();
            }
        }

        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { record });
        var runner = NewRunner("http://127.0.0.1:9");
        runner.MediaProcessOverride = (_, _, _) => throw new InvalidOperationException("Recovery must not render.");
        var jobs = NewService(store, runner);
        await jobs.RecoverAsync(runner, CancellationToken.None, TimeSpan.FromSeconds(5));

        MediaJobStatus status = jobs.Get(record.Id)!;
        Assert.Equal(expected ? "completed" : "failed", status.Status);
        Assert.Equal(expected ? null : "media_recovery_output_failed", status.ErrorCode);
        if (expected) Assert.Equal(bytes, Convert.FromBase64String(status.Asset!.Base64Data));
        else Assert.Null(status.Asset);
        Assert.Equal(status.Status, Assert.Single(store.Load()).Status);
        if (variant == "missing-final") Assert.False(File.Exists(path));
        else Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private static string KnownDirectVideo(MediaJobRecord record, string directory, string? family, int fps, int frames)
    {
        record.VideoFamilyId = family;
        record.VideoRunId = Guid.NewGuid().ToString("N");
        record.VideoPrompt = "fixture scene";
        record.VideoRequestedFrames = frames;
        record.Width = 640;
        record.Height = 352;
        record.Fps = fps;
        record.DurationSeconds = frames / (double)fps;
        string path = Path.Combine(directory, "PaRuX_" + record.VideoRunId + "_clip_1_fixture.mp4");
        record.VideoFinalPath = path;
        record.VideoClips = [new() { FrameCount = frames, OutputPath = path }];
        return path;
    }

    private ComfyWorkflowRunner NewRunner(string baseUrl) => new(null!, null!, null!)
    {
        MediaBaseUrl = baseUrl,
        LivePreflightEnabled = false,
        CompanionResolutionEnabled = false,
        MediaOutputRoot = OutputRoot,
        MediaCancelIdleBound = TimeSpan.FromSeconds(10)
    };

    [Fact]
    public async Task Gaming_drains_accepted_and_queued_generation_without_publishing_a_late_result()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var store = new MediaJobStore(StateDir);
        var jobs = new MediaJobService(null!, store, generateOverride: async (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return new MediaAsset { FileName = "ordinary.png", MediaType = "image/png", Base64Data = "AQ==" };
        });
        MediaJobRequest request = new() { Type = "image", Prompt = "An ordinary landscape" };
        MediaJobStatus active = jobs.Create(request);
        await entered.Task.WaitAsync(deadline.Token);
        MediaJobStatus queued = jobs.Create(request);
        Task<bool> drained = jobs.StopForGamingAsync(deadline.Token);
        try
        {
            Assert.False(await jobs.StopForGamingAsync(deadline.Token, TimeSpan.Zero));
            Assert.Equal(MediaJobService.GamingAdmissionRefusal, Assert.Throws<InvalidDataException>(() => jobs.Create(request)).Message);
            Assert.False(drained.IsCompleted);
            Assert.False(jobs.CanReopenAfterGaming);
            Assert.False(jobs.TryReopenAfterGaming());
            Assert.True(jobs.IsGamingAdmissionClosed);
        }
        finally { release.TrySetResult(); }

        Assert.True(await drained);
        Assert.Equal(1, calls);
        Assert.Equal("cancelled", jobs.Get(active.Id)!.Status);
        Assert.Null(jobs.Get(active.Id)!.Asset);
        Assert.Equal("cancelled", jobs.Get(queued.Id)!.Status);
        Assert.True(jobs.CanReopenAfterGaming);
        Assert.True(jobs.TryReopenAfterGaming());
        Assert.Equal(1, calls);
        MediaJobStatus fresh = jobs.Create(request);
        Assert.Equal("completed", (await WaitForTerminalAsync(jobs, fresh.Id)).Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Gaming_waits_for_opaque_startup_collection_and_keeps_unfinished_intent_recoverable()
    {
        await using FakeComfyUi comfy = await FakeComfyUi.StartAsync(startRunning: true);
        string promptId = await PostRawPromptAsync(comfy.BaseUrl, "parux-client-gaming-recovery");
        WriteFakeOutput(promptId);
        comfy.CompleteAll();
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record("job-gaming-recovery", "running", DateTime.UtcNow,
            "parux-client-gaming-recovery", promptId) });
        ComfyWorkflowRunner runner = NewRunner(comfy.BaseUrl);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finishRead = new ManualResetEventSlim();
        var jobs = NewService(store, runner, recoveredOutputReader: _ =>
        {
            entered.TrySetResult();
            finishRead.Wait(deadline.Token);
            return FinishedImage;
        });

        Task recovery = jobs.RecoverAsync(runner, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        Task<bool> drained = jobs.StopForGamingAsync(deadline.Token);
        try
        {
            Assert.False(await jobs.StopForGamingAsync(deadline.Token, TimeSpan.Zero));
            Assert.False(drained.IsCompleted);
            Assert.False(jobs.CanReopenAfterGaming);
            Assert.False(jobs.TryReopenAfterGaming());
            Assert.True(jobs.IsGamingAdmissionClosed);
        }
        finally { finishRead.Set(); }

        Assert.True(await drained);
        await recovery;
        Assert.Null(jobs.Get("job-gaming-recovery")!.Asset);
        MediaJobRecord durable = Assert.Single(store.Load());
        Assert.Equal("running", durable.Status);
        Assert.Equal(promptId, Assert.Single(durable.PromptIds));

        // A Core started while already Gaming hydrates the durable record only.
        int queueReads = comfy.CountRequests("GET /queue");
        var blockedCore = new MediaJobService(null!, store, isGamingActive: () => true);
        await blockedCore.RecoverAsync(runner, deadline.Token);
        Assert.Equal(queueReads, comfy.CountRequests("GET /queue"));
        Assert.Equal("running", blockedCore.Get(durable.Id)!.Status);
        Assert.Equal(promptId, Assert.Single(Assert.Single(store.Load()).PromptIds));
    }

    [Fact]
    public async Task Gaming_cancels_the_initial_recovery_http_probe_without_claiming_the_prompt_stopped()
    {
        const string promptId = "ordinary-saved-prompt";
        const string jobId = "initial-probe-job";
        var store = new MediaJobStore(StateDir);
        store.Save(() => new[] { Record(jobId, "running", DateTime.UtcNow, "ordinary-client", promptId) });

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestAborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication fake = builder.Build();
        fake.MapGet("/queue", async (HttpContext context) =>
        {
            using var registration = context.RequestAborted.Register(() => requestAborted.TrySetResult());
            entered.TrySetResult();
            await Task.WhenAny(requestAborted.Task, finish.Task).ConfigureAwait(false);
        });
        await fake.StartAsync(deadline.Token);
        ComfyWorkflowRunner runner = NewRunner(fake.Urls.Single());
        MediaJobService jobs = NewService(store, runner);

        Task recovery = jobs.RecoverAsync(runner, deadline.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.False(requestAborted.Task.IsCompleted);
            // The provider's own probe timeout is 5 s. Only Gaming cancellation
            // can make this held request drain inside the shorter handoff budget.
            Assert.True(await jobs.StopForGamingAsync(deadline.Token, TimeSpan.FromSeconds(2)));
            await requestAborted.Task.WaitAsync(deadline.Token);
            await recovery.WaitAsync(deadline.Token);
            MediaJobStatus saved = jobs.Get(jobId)!;
            Assert.Equal("running", saved.Status);
            Assert.Null(saved.Error);
            Assert.Null(saved.Asset);
            Assert.Equal(promptId, Assert.Single(Assert.Single(store.Load()).PromptIds));
        }
        finally { finish.TrySetResult(); }
    }

    private static MediaJobService NewService(
        MediaJobStore store,
        ComfyWorkflowRunner runner,
        Func<MediaJobRequest, IProgress<(string Stage, int Percent, int? Eta)>?, CancellationToken, Task<MediaAsset>>? generateOverride = null,
        TimeSpan? reattachPollInterval = null,
        Func<string, byte[]>? recoveredOutputReader = null,
        ILogger<MediaJobService>? logger = null,
        TimeSpan? cancelGateWait = null) =>
        new(new MediaGenerationService(null!, runner), store,
            generateOverride: generateOverride, reattachPollInterval: reattachPollInterval,
            recoveredOutputReader: recoveredOutputReader, logger: logger, cancelGateWait: cancelGateWait);

    private static MediaJobRecord Record(string id, string status, DateTime updated,
        string? clientId = null, string? promptId = null, string type = "image") => new()
    {
        Id = id,
        Type = type,
        Owner = "desktop",
        Status = status,
        Stage = "Generating image",
        CreatedUtc = updated,
        UpdatedUtc = updated,
        Prompt = "a lighthouse at dusk",
        Width = 512,
        Height = 512,
        Fps = 24,
        Steps = 30,
        Seed = 7,
        ClientIds = clientId == null ? new List<string>() : new List<string> { clientId },
        PromptIds = promptId == null ? new List<string>() : new List<string> { promptId }
    };

    // ComfyUI saves a finished prompt's image under the output root; the fake names it after the prompt id.
    private string WriteFakeOutput(string promptId)
    {
        string fileName = "fake-" + promptId + ".png";
        WriteFakeOutput(fileName, FinishedImage);
        return Path.Combine(OutputRoot, fileName);
    }

    private void WriteFakeOutput(string fileName, byte[] bytes)
    {
        Directory.CreateDirectory(OutputRoot);
        File.WriteAllBytes(Path.Combine(OutputRoot, fileName), bytes);
    }

    private void WriteFakeVideoOutput(string fileName, byte[] bytes)
    {
        string videoDirectory = Path.Combine(OutputRoot, "LocalAI_videos");
        Directory.CreateDirectory(videoDirectory);
        File.WriteAllBytes(Path.Combine(videoDirectory, fileName), bytes);
    }

    private string WriteSparseFakeOutput(string promptId, long length)
    {
        Directory.CreateDirectory(OutputRoot);
        string path = Path.Combine(OutputRoot, "fake-" + promptId + ".png");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.SetLength(length);
        return path;
    }

    private static string? ReadStringProperty(object? value, string propertyName) =>
        value?.GetType().GetProperty(propertyName)?.GetValue(value) as string;

    [Fact]
    public void Resumed_clips_use_their_persisted_seeds_and_older_records_keep_the_run_seed_plus_index()
    {
        var clips = new List<MediaVideoClipRecord> { new() { FrameCount = 81 }, new() { FrameCount = 81 } };
        var withSeeds = new MediaJobRecord { Seed = 100, VideoClips = clips, VideoClipSeeds = new List<long> { 100, 5_000 } };
        var older = new MediaJobRecord { Seed = 100, VideoClips = clips };

        Assert.Equal(5_000, ComfyWorkflowRunner.ClipSeedFor(withSeeds, 1));
        Assert.Equal(101, ComfyWorkflowRunner.ClipSeedFor(older, 1));
    }

    [Fact]
    public async Task A_video_job_persists_the_full_live_prompt_and_each_clip_seed()
    {
        var store = new MediaJobStore(StateDir);
        var runner = new ComfyWorkflowRunner(null!, null!, null!)
        {
            LivePreflightEnabled = false,
            MediaOutputRoot = OutputRoot
        };
        string prompt = new string('p', 4_500);
        string livePrompt = string.Empty;
        long[] liveClipSeeds = Array.Empty<long>();
        long liveSeed = 0;
        string midwayPrompt = string.Empty;
        long[] midwayClipSeeds = Array.Empty<long>();

        MediaJobService jobs = NewService(store, runner, (request, _, _) =>
        {
            liveSeed = MediaGenerationService.ResolveSeed(request.Seed);
            int fps = Math.Clamp(request.Fps <= 0 ? 24 : request.Fps, 8, 60);
            int frames = Math.Max(1, (int)Math.Ceiling(MediaGenerationService.NormalizeDuration(request.DurationSeconds) * fps));
            int clipCount = ComfyWorkflowRunner.PlanWanClipFrameCounts(frames).Length;
            (livePrompt, liveClipSeeds) = ComfyWorkflowRunner.BuildVideoPlanAndNotifyObserver(request.Prompt.Trim(), liveSeed, clipCount);
            // Read right after the plan is announced: the job record must already hold it before any clip is submitted.
            MediaJobRecord? midway = new MediaJobStore(StateDir).Load().SingleOrDefault();
            midwayPrompt = midway?.Prompt ?? string.Empty;
            midwayClipSeeds = midway?.VideoClipSeeds.ToArray() ?? Array.Empty<long>();
            return Task.FromResult(new MediaAsset
            {
                FileName = "video.mp4",
                MediaType = "video/mp4",
                Base64Data = "AA==",
                Seed = liveSeed
            });
        });

        var request = new MediaJobRequest { Type = "video", Prompt = prompt };
        MediaJobStatus created = jobs.Create(request);
        MediaJobStatus completed = await WaitForTerminalAsync(jobs, created.Id);

        Assert.Equal("completed", completed.Status);
        Assert.Equal(-1, request.Seed);
        Assert.True(liveSeed > 0);
        Assert.True(livePrompt.Length > 4_000);
        Assert.True(liveClipSeeds.Length > 1);
        Assert.Equal(prompt + "\nContinue one coherent shot; preserve the same subject, setting, lighting and visual style across the entire video.", livePrompt);
        Assert.Equal(livePrompt, midwayPrompt);
        Assert.Equal(liveClipSeeds, midwayClipSeeds);
        Assert.Equal(Enumerable.Range(0, liveClipSeeds.Length).Select(index => liveSeed + index), liveClipSeeds);

        MediaJobRecord persisted = Assert.Single(new MediaJobStore(StateDir).Load());
        Assert.Equal(livePrompt, persisted.Prompt);
        Assert.Equal(liveClipSeeds[0], persisted.Seed);
        Assert.Equal(liveClipSeeds, persisted.VideoClipSeeds);

        JsonObject workflow = JsonNode.Parse(
            """{"prompt":{"4":{"inputs":{"text":"before"}},"8":{"inputs":{"seed":0}}}}""")!.AsObject();
        foreach (long clipSeed in liveClipSeeds)
        {
            ComfyWorkflowRunner.SetVideoPromptAndSeed(workflow, livePrompt, clipSeed);
            Assert.Equal(livePrompt, workflow["prompt"]!["4"]!["inputs"]!["text"]!.GetValue<string>());
            Assert.Equal(clipSeed, workflow["prompt"]!["8"]!["inputs"]!["seed"]!.GetValue<long>());
        }

        Assert.Throws<InvalidDataException>(() => jobs.Create(new MediaJobRequest
        {
            Type = "video",
            Prompt = new string('p', 32_001)
        }));
    }

    private void WriteTemplate() => File.WriteAllText(TemplatePath, "{}");

    private static async Task<string> PostRawPromptAsync(string baseUrl, string clientId)
    {
        using var http = new HttpClient();
        var body = new JsonObject { ["client_id"] = clientId, ["prompt"] = new JsonObject() };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync(baseUrl + "/prompt", content);
        response.EnsureSuccessStatusCode();
        JsonNode root = JsonNode.Parse(await response.Content.ReadAsStringAsync())
            ?? throw new InvalidDataException("The fake ComfyUI returned an empty prompt response.");
        return root["prompt_id"]!.GetValue<string>();
    }

    private static async Task<MediaJobStatus> WaitForTerminalAsync(MediaJobService jobs, string id)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            MediaJobStatus status = jobs.Get(id)!;
            if (status.Status is "completed" or "failed" or "cancelled") return status;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The recovered job did not finish: " + status.Status + " / " + status.Stage);
            await Task.Delay(50);
        }
    }

    private static async Task WaitForRequestCountAsync(FakeComfyUi comfy, string prefix, int count, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (comfy.CountRequests(prefix) < count)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The fake ComfyUI did not receive " + prefix + " within " + timeout.TotalSeconds + " s.");
            await Task.Delay(10);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<Exception> Exceptions { get; } = new();
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception != null) Exceptions.Add(exception);
            Messages.Add(formatter(state, exception));
        }
    }
}
