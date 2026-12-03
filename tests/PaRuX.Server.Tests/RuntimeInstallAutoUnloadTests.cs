using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeInstallAutoUnloadTests : IDisposable
{
    [Fact]
    public void Maintenance_and_generation_leases_exclude_each_other_and_release()
    {
        var tracker = new GenerationActivityTracker();
        Assert.True(tracker.TryBegin(out var generation));
        Assert.False(tracker.TryBeginMaintenance(out _));
        generation!.Dispose();

        Assert.True(tracker.TryBeginMaintenance(out var maintenance));
        Assert.False(tracker.TryBegin(out _));
        Assert.False(tracker.TryBeginMaintenance(out _));
        maintenance!.Dispose();
        Assert.True(tracker.TryBegin(out var nextGeneration));
        nextGeneration!.Dispose();
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-autounload-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _rootScope;
    private readonly IDisposable _stateScope;

    public RuntimeInstallAutoUnloadTests()
    {
        Directory.CreateDirectory(_root);
        _rootScope = LocalAiPaths.UseRootForTests(Path.Combine(_root, "localai"));
        _stateScope = LocalAiPaths.UseStateDirForTests(Path.Combine(_root, "state"));
    }

    public void Dispose()
    {
        _stateScope.Dispose();
        _rootScope.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> OnSend { get; set; } = default!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await OnSend(request, cancellationToken);
            response.RequestMessage ??= request;
            return response;
        }
    }

    private sealed class NoopLlamaProbe : ILlamaPerformanceProbe
    {
        public Task<LlamaPerformanceProbeMeasurement> RunAsync(
            string modelPath, LlamaPerformanceProfileDto profile, CancellationToken cancellationToken) =>
            Task.FromResult(new LlamaPerformanceProbeMeasurement(50.0, 50.0, "text-vulkan", "test-hardware", 0));
    }

    private static byte[] BuildFakeLlamaZip()
    {
        using var mem = new MemoryStream();
        using (var zip = new ZipArchive(mem, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = zip.CreateEntry(LocalAiPaths.LlamaServerExecutable);
            using Stream s = entry.Open();
            using var writer = new StreamWriter(s);
            writer.Write("fake llama-server");
        }
        return mem.ToArray();
    }

    private static HttpClient CreateLlamaHttpClient(string tag)
    {
        byte[] zip = BuildFakeLlamaZip();
        string sha = "sha256:" + Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        // Inert ZIP names exercise the production current-platform selector; no upstream listing is assumed.
        string platform = RuntimeBuildCatalog.CurrentPlatform() switch
        {
            RuntimeBuildCatalog.RuntimePlatform.WindowsX64 => "win-vulkan-x64",
            RuntimeBuildCatalog.RuntimePlatform.LinuxX64 => "ubuntu-vulkan-x64",
            RuntimeBuildCatalog.RuntimePlatform.LinuxArm64 => "ubuntu-vulkan-arm64",
            RuntimeBuildCatalog.RuntimePlatform.MacArm64 => "macos-vulkan-arm64",
            RuntimeBuildCatalog.RuntimePlatform.MacX64 => "macos-vulkan-x64",
            _ => throw new PlatformNotSupportedException("No synthetic runtime fixture for this host.")
        };
        string assetName = $"llama-{tag}-bin-{platform}.zip";
        string downloadUrl = $"https://github.com/ggml-org/llama.cpp/releases/download/{tag}/{assetName}";
        string releaseJson = $$"""
        {
          "tag_name": "{{tag}}",
          "draft": false,
          "prerelease": true,
          "published_at": "2026-08-01T00:00:00Z",
          "assets": [
            {
              "name": "{{assetName}}",
              "browser_download_url": "{{downloadUrl}}",
              "size": {{zip.LongLength}},
              "digest": "{{sha}}"
            }
          ]
        }
        """;

        var handler = new FakeHandler
        {
            OnSend = (req, _) =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("/releases/tags/"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson) });
                if (url == downloadUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
                throw new InvalidOperationException("Unexpected HTTP request: " + url);
            }
        };
        return new HttpClient(handler);
    }

    private static RuntimeInstallService CreateService(
        HttpClient? http = null,
        GenerationActivityTracker? tracker = null,
        Func<int?>? getTextProcessId = null,
        Func<bool>? stopText = null,
        Func<int?>? getMediaProcessId = null,
        Func<bool>? stopMedia = null,
        Func<string?>? getActiveMediaOwner = null,
        TimeSpan? autoUnloadTimeout = null,
        ComfyRuntimeStore? comfyStore = null,
        Action<IReadOnlyList<RuntimeInstallStatus>>? saveJobSnapshot = null,
        Func<bool>? isGamingActive = null,
        Func<string, CancellationToken, Task<LocalAiProcessManager.RuntimeResult>>? reloadTextModel = null,
        Func<long>? textLifecycleVersion = null)
    {
        var process = new LocalAiProcessManager();
        var guard = new RuntimeUpdateRegressionGuard(
            process,
            new NoopLlamaProbe(),
            new RuntimeRegressionEvidenceStore(Path.Combine(LocalAiPaths.StateDir, "regression-evidence.json")));
        return new RuntimeInstallService(
            process,
            http ?? new HttpClient(new FakeHandler { OnSend = (_, _) => throw new InvalidOperationException("No network expected") }),
            new GpuInventoryService(),
            comfyStore ?? new ComfyRuntimeStore(),
            guard,
            generationActivity: tracker,
            getTextProcessId: getTextProcessId ?? (() => null),
            stopText: stopText ?? (() => throw new InvalidOperationException("No real text runtime is owned by this fixture.")),
            getMediaProcessId: getMediaProcessId ?? (() => null),
            stopMedia: stopMedia ?? (() => throw new InvalidOperationException("No real media runtime is owned by this fixture.")),
            getActiveMediaOwner: getActiveMediaOwner,
            autoUnloadTimeout: autoUnloadTimeout,
            saveJobSnapshot: saveJobSnapshot,
            isGamingActive: isGamingActive,
            reloadTextModel: reloadTextModel ?? ((_, _) => throw new InvalidOperationException("This fixture never reloads a real runtime.")),
            textLifecycleVersion: textLifecycleVersion);
    }

    private static HttpClient CreateHangingReleaseHttpClient() =>
        new(new FakeHandler
        {
            // The release lookup never answers, so the job stays in its "downloading" stage, as if Core stopped mid-download.
            OnSend = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        });

    private static async Task<RuntimeInstallStatus> WaitForStageAsync(RuntimeInstallService service, string id, string stage)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        RuntimeInstallStatus? job = null;
        while (DateTime.UtcNow < deadline)
        {
            job = service.GetJob(id);
            if (job?.Stage == stage) return job;
            await Task.Delay(25);
        }
        throw new TimeoutException($"Job {id} did not reach stage '{stage}'; last stage was '{job?.Stage}'.");
    }

    /// <summary>Waits until the job is terminal and the reload outcome has been written to it (or the wait times out).</summary>
    private static async Task<RuntimeInstallStatus> WaitForReloadOutcomeAsync(RuntimeInstallService service, string id)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        RuntimeInstallStatus? job = null;
        while (DateTime.UtcNow < deadline)
        {
            job = service.GetJob(id);
            bool terminal = job is not null && job.Stage is "completed" or "failed" or "cancelled";
            if (terminal && ((job!.PerformanceMessage ?? string.Empty) + " " + (job.Error ?? string.Empty)).Contains("previous text model"))
                return job;
            await Task.Delay(25);
        }
        return job ?? throw new TimeoutException("Job " + id + " was not found.");
    }

    /// <summary>Installs a llama build over a loaded text model with AutoUnload on, and returns the final job and every reload request.</summary>
    private async Task<(RuntimeInstallStatus Job, List<string> Reloads)> RunAutoUnloadedTextInstallAsync(
        string tag,
        Func<string, CancellationToken, Task<LocalAiProcessManager.RuntimeResult>>? reload = null,
        Func<bool>? isGamingActive = null,
        Func<long>? textLifecycleVersion = null)
    {
        string modelPath = Path.Combine(_root, "models", "active.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.ActiveModelPathFile)!);
        File.WriteAllText(LocalAiPaths.ActiveModelPathFile, modelPath);

        var reloads = new List<string>();
        int? pid = 4242;
        RuntimeInstallService service = CreateService(
            http: CreateLlamaHttpClient(tag),
            tracker: new GenerationActivityTracker(),
            getTextProcessId: () => pid,
            stopText: () =>
            {
                // Like the real stop, which clears the active-model record.
                pid = null;
                File.Delete(LocalAiPaths.ActiveModelPathFile);
                return true;
            },
            isGamingActive: isGamingActive,
            textLifecycleVersion: textLifecycleVersion,
            reloadTextModel: async (path, ct) =>
            {
                reloads.Add(path);
                return reload is null
                    ? new LocalAiProcessManager.RuntimeResult(true, "loaded")
                    : await reload(path, ct);
            });

        RuntimeInstallStatus created = service.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "text-vulkan",
            Tag = tag,
            AutoUnload = true
        });
        RuntimeInstallStatus job = await WaitForReloadOutcomeAsync(service, created.Id);
        return (job, reloads);
    }

    [Fact]
    public void CreateInstall_does_not_unload_the_model_when_the_job_cannot_be_persisted()
    {
        int? pid = 4242;
        int stopCalls = 0;
        RuntimeInstallService service = CreateService(
            tracker: new GenerationActivityTracker(),
            getTextProcessId: () => pid,
            stopText: () => { stopCalls++; pid = null; return true; },
            saveJobSnapshot: _ => throw new IOException("disk full"));

        Assert.Throws<IOException>(() => service.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "text-vulkan",
            Tag = "b9989",
            AutoUnload = true
        }));

        Assert.Equal(0, stopCalls);
        Assert.Equal(4242, pid);
        Assert.Empty(service.ListJobs());
    }

    [Fact]
    public async Task Resumed_job_keeps_auto_unload_and_unloads_a_model_loaded_after_a_core_restart()
    {
        const string tag = "b9990";
        int? firstPid = 4242;
        RuntimeInstallService first = CreateService(
            http: CreateHangingReleaseHttpClient(),
            tracker: new GenerationActivityTracker(),
            getTextProcessId: () => firstPid,
            stopText: () => { firstPid = null; return true; });
        RuntimeInstallStatus created = first.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "text-vulkan",
            Tag = tag,
            AutoUnload = true
        });
        await WaitForStageAsync(first, created.Id, "downloading");

        // Core restarts mid-download; the user has loaded a model again before resuming.
        int? restartedPid = 4343;
        int stopCalls = 0;
        RuntimeInstallService second = CreateService(
            http: CreateLlamaHttpClient(tag),
            tracker: new GenerationActivityTracker(),
            getTextProcessId: () => restartedPid,
            stopText: () => { stopCalls++; restartedPid = null; return true; });
        Assert.Equal("interrupted", second.GetJob(created.Id)!.Stage);

        // Before the fix this threw "A text model is currently loaded" because the resume dropped AutoUnload.
        RuntimeInstallStatus? resumed = second.ResumeJob(created.Id);
        Assert.NotNull(resumed);

        try
        {
            RuntimeInstallStatus final = await WaitForReloadOutcomeOrTerminalAsync(second, created.Id);
            Assert.Equal(1, stopCalls);
            Assert.Equal("completed", final.Stage);
        }
        finally
        {
            // The "crashed" first service still has its hung download running in this process. Cancel it so its install
            // gate and process-wide maintenance leases are released and cannot leak into later tests.
            first.CancelJob(created.Id);
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && first.GetJob(created.Id)?.Stage is not ("completed" or "failed" or "cancelled"))
                await Task.Delay(25);
            // The stage turns "cancelled" before the job's task unwinds and releases its process-wide leases: wait for those too.
            while (DateTime.UtcNow < deadline && MediaExecutionCoordinator.Current.Snapshot().ActiveOwner is not null)
                await Task.Delay(25);
        }
    }

    private static async Task<RuntimeInstallStatus> WaitForReloadOutcomeOrTerminalAsync(RuntimeInstallService service, string id)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        RuntimeInstallStatus? job = null;
        while (DateTime.UtcNow < deadline)
        {
            job = service.GetJob(id);
            if (job is not null && job.Stage is "completed" or "failed" or "cancelled") return job;
            await Task.Delay(25);
        }
        throw new TimeoutException("Job " + id + " did not finish.");
    }

    [Fact]
    public async Task Successful_runtime_update_reloads_the_text_model_that_auto_unload_stopped()
    {
        string modelPath = Path.Combine(_root, "models", "active.gguf");
        (RuntimeInstallStatus job, List<string> reloads) = await RunAutoUnloadedTextInstallAsync("b9988");

        Assert.True(job.Stage == "completed", $"Stage was {job.Stage}: {job.Error}");
        Assert.Equal(new[] { modelPath }, reloads);
        Assert.Contains("previous text model was reloaded", job.PerformanceMessage);
    }

    [Fact]
    public async Task Runtime_update_does_not_reload_the_text_model_while_gaming_is_active()
    {
        (RuntimeInstallStatus job, List<string> reloads) = await RunAutoUnloadedTextInstallAsync("b9987", isGamingActive: () => true);

        Assert.Empty(reloads);
        Assert.Contains("not reloaded because Gaming is active", job.PerformanceMessage);
        Assert.True(job.Stage == "completed", $"Stage was {job.Stage}: {job.Error}");
    }

    [Fact]
    public async Task Runtime_update_does_not_reload_a_model_the_owner_started_or_unloaded_during_the_update()
    {
        long calls = 0;
        // First read records the version right after the auto-unload; any later read sees the owner's start/stop.
        (RuntimeInstallStatus job, List<string> reloads) = await RunAutoUnloadedTextInstallAsync("b9986",
            textLifecycleVersion: () => Interlocked.Increment(ref calls) == 1 ? 7 : 8);

        Assert.Empty(reloads);
        Assert.Contains("started or unloaded during the update", job.PerformanceMessage);
        Assert.True(job.Stage == "completed", $"Stage was {job.Stage}: {job.Error}");
    }

    [Fact]
    public async Task Failed_model_reload_is_reported_on_the_job_and_not_thrown()
    {
        (RuntimeInstallStatus job, List<string> reloads) = await RunAutoUnloadedTextInstallAsync(
            "b9986",
            reload: (_, _) => Task.FromResult(new LocalAiProcessManager.RuntimeResult(false, "model file missing")));

        Assert.Single(reloads);
        Assert.True(job.Stage == "completed", $"Stage was {job.Stage}: {job.Error}");
        Assert.Contains("could not be reloaded: model file missing", job.PerformanceMessage);
    }

    [Fact]
    public void CreateInstall_with_autoUnload_false_throws_when_text_process_is_running()
    {
        bool stopped = false;
        RuntimeInstallService service = CreateService(
            getTextProcessId: () => 4242,
            stopText: () => { stopped = true; return true; });

        var ex = Assert.Throws<InvalidOperationException>(() => service.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "text-vulkan",
            Tag = "b9999",
            AutoUnload = false
        }));

        Assert.Contains("text model is currently loaded", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(stopped);
    }

    [Fact]
    public async Task CreateInstall_with_autoUnload_true_stops_idle_text_process_and_succeeds()
    {
        const string tag = "b9998";
        int? pid = 4242;
        int stopCalls = 0;
        var tracker = new GenerationActivityTracker();
        RuntimeInstallService service = CreateService(
            http: CreateLlamaHttpClient(tag),
            tracker: tracker,
            getTextProcessId: () => pid,
            stopText: () =>
            {
                stopCalls++;
                pid = null;
                return true;
            });

        RuntimeInstallStatus created = service.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "text-vulkan",
            Tag = tag,
            AutoUnload = true
        });

        Assert.Equal(1, stopCalls);
        Assert.Null(pid);

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        RuntimeInstallStatus? final = null;
        while (DateTime.UtcNow < deadline)
        {
            final = service.GetJob(created.Id);
            if (final != null && final.Stage is "completed" or "failed" or "cancelled") break;
            await Task.Delay(25);
        }

        Assert.NotNull(final);
        Assert.Equal("completed", final!.Stage);
    }

    [Fact]
    public void CreateInstall_with_autoUnload_true_throws_friendly_message_when_generation_is_active()
    {
        bool stopped = false;
        var tracker = new GenerationActivityTracker();
        using IDisposable activeLease = tracker.Begin();

        RuntimeInstallService service = CreateService(
            tracker: tracker,
            getTextProcessId: () => 4242,
            stopText: () => { stopped = true; return true; });

        var ex = Assert.Throws<InvalidOperationException>(() => service.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "text-vulkan",
            Tag = "b9999",
            AutoUnload = true
        }));

        Assert.Equal(
            "A chat response is currently generating. Wait for it to finish or cancel it before updating the runtime.",
            ex.Message);
        Assert.False(stopped);
    }

    [Fact]
    public async Task Text_runtime_update_refuses_coordinator_transition_and_releases_activity_reservation()
    {
        var tracker = new GenerationActivityTracker();
        await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-transition:candidate:standard", CancellationToken.None);
        RuntimeInstallService service = CreateService(tracker: tracker, getTextProcessId: () => null);

        var error = Assert.Throws<InvalidOperationException>(() => service.ResetToDefault("text-vulkan"));

        Assert.Contains("text or media runtime operation", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(tracker.TryBegin(out IDisposable? generation));
        generation!.Dispose();
    }

    [Fact]
    public void Text_runtime_update_holds_both_maintenance_gates_until_the_pointer_change_finishes()
    {
        var tracker = new GenerationActivityTracker();
        int? pid = 7172;
        int stopCalls = 0;
        RuntimeInstallService service = CreateService(
            tracker: tracker,
            getTextProcessId: () =>
            {
                Assert.Equal("runtime-maintenance:text", MediaExecutionCoordinator.Current.Snapshot().ActiveOwner);
                Assert.False(tracker.TryBegin(out _));
                return pid;
            },
            stopText: () => { stopCalls++; pid = null; return true; });

        service.ResetToDefault("text-vulkan", autoUnload: true);

        Assert.Equal(1, stopCalls);
        Assert.Null(MediaExecutionCoordinator.Current.Snapshot().ActiveOwner);
        Assert.True(tracker.TryBegin(out IDisposable? generation));
        generation!.Dispose();
    }

    [Fact]
    public void Text_runtime_update_releases_both_maintenance_gates_when_process_probe_fails()
    {
        var tracker = new GenerationActivityTracker();
        RuntimeInstallService service = CreateService(
            tracker: tracker,
            getTextProcessId: () => throw new InvalidOperationException("process probe failed"));

        var error = Assert.Throws<InvalidOperationException>(() => service.ResetToDefault("text-vulkan"));

        Assert.Equal("process probe failed", error.Message);
        Assert.Null(MediaExecutionCoordinator.Current.Snapshot().ActiveOwner);
        Assert.True(tracker.TryBegin(out IDisposable? generation));
        generation!.Dispose();
    }

    [Fact]
    public void Rollback_and_ResetToDefault_with_autoUnload_true_unload_idle_text_process_and_succeed()
    {
        const string tag = "b9997";
        string installedDir = Path.Combine(LocalAiPaths.RuntimeRoot, LocalAiPaths.RuntimeFolderName("text-vulkan", tag));
        Directory.CreateDirectory(installedDir);
        File.WriteAllText(Path.Combine(installedDir, LocalAiPaths.LlamaServerExecutable), "fake");

        int? pid = 5151;
        int stopCalls = 0;
        RuntimeInstallService service = CreateService(
            tracker: new GenerationActivityTracker(),
            getTextProcessId: () => pid,
            stopText: () => { stopCalls++; pid = null; return true; });

        service.Rollback(new RuntimeRollbackRequest
        {
            Backend = "text-vulkan",
            Tag = tag,
            AutoUnload = true
        });

        Assert.Equal(1, stopCalls);
        Assert.Equal(tag, LocalAiPaths.GetActiveRuntimeBuildTag("text-vulkan"));

        pid = 5152;
        service.ResetToDefault("text-vulkan", autoUnload: true);
        Assert.Equal(2, stopCalls);
        Assert.Null(LocalAiPaths.GetActiveRuntimeBuildTag("text-vulkan"));
    }

    [Fact]
    public async Task CreateInstall_with_autoUnload_true_and_active_media_job_throws_friendly_message()
    {
        bool stopped = false;
        await using MediaExecutionCoordinator.Lease activeMedia = await MediaExecutionCoordinator.Current
            .AcquireAsync("image-generation", CancellationToken.None);
        RuntimeInstallService service = CreateService(
            getMediaProcessId: () => 6161,
            stopMedia: () => { stopped = true; return true; },
            getActiveMediaOwner: () => "image-generation");

        var ex = Assert.Throws<InvalidOperationException>(() => service.CreateInstall(new RuntimeInstallRequest
        {
            Backend = "media-comfyui",
            Tag = "v0.34.0",
            AutoUnload = true
        }));

        Assert.Equal(
            "A media generation job is currently running. Wait for it to finish before updating ComfyUI.",
            ex.Message);
        Assert.False(stopped);
    }

    [Fact]
    public void Rollback_requires_autoUnload_and_stops_media_under_maintenance_lease()
    {
        string activeRoot = Path.Combine(_root, "runtime", "ComfyUI_windows_portable");
        string storeRoot = Path.Combine(_root, "runtime", "comfyui-builds");
        Directory.CreateDirectory(Path.Combine(activeRoot, "ComfyUI"));
        Directory.CreateDirectory(Path.Combine(activeRoot, "python_embeded"));
        File.WriteAllText(Path.Combine(activeRoot, "ComfyUI", "main.py"), "# active");
        File.WriteAllText(Path.Combine(activeRoot, "python_embeded", "python.exe"), "python");

        var store = new ComfyRuntimeStore(activeRoot, storeRoot);
        string legacySrc = Path.Combine(_root, "legacy-src");
        Directory.CreateDirectory(Path.Combine(legacySrc, "ComfyUI"));
        Directory.CreateDirectory(Path.Combine(legacySrc, "python_embeded"));
        File.WriteAllText(Path.Combine(legacySrc, "ComfyUI", "main.py"), "# legacy");
        File.WriteAllText(Path.Combine(legacySrc, "python_embeded", "python.exe"), "python");
        store.ActivateExtracted(legacySrc, new ComfyBuildIdentity("v0.33.0", "nvidia"));

        int? mediaPid = 7171;
        int stopMediaCalls = 0;
        RuntimeInstallService service = CreateService(
            getMediaProcessId: () => mediaPid,
            stopMedia: () => { stopMediaCalls++; mediaPid = null; return true; },
            getActiveMediaOwner: () => null,
            comfyStore: store);

        Assert.Throws<InvalidOperationException>(() => service.Rollback(new RuntimeRollbackRequest
        {
            Backend = "media-comfyui",
            Tag = "v0.33.0",
            Variant = "nvidia",
            AutoUnload = false
        }));
        Assert.Equal(0, stopMediaCalls);

        service.Rollback(new RuntimeRollbackRequest
        {
            Backend = "media-comfyui",
            Tag = "v0.33.0",
            Variant = "nvidia",
            AutoUnload = true
        });
        Assert.Equal(1, stopMediaCalls);
        Assert.Null(mediaPid);
    }

    [Fact]
    public void Di_container_resolves_RuntimeInstallService_with_GenerationActivityTracker()
    {
        var services = new ServiceCollection();
        services.AddSingleton<LocalAiProcessManager>();
        services.AddSingleton(_ => new GenerationActivityTracker());
        services.AddSingleton<RuntimeInstallService>();
        using ServiceProvider provider = services.BuildServiceProvider();

        RuntimeInstallService resolved = provider.GetRequiredService<RuntimeInstallService>();
        Assert.NotNull(resolved);
    }
}
