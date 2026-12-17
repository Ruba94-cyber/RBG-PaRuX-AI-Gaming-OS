using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManualRuntimeInstallAdmissionTests : IDisposable
{
    private const string Backend = "text-vulkan";
    private const string TextTag = "b-synthetic-runtime";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("manual-runtime-install-admission-");
    private readonly IDisposable _localAi;
    private readonly IDisposable _state;

    public ManualRuntimeInstallAdmissionTests()
    {
        _localAi = LocalAiPaths.UseRootForTests(_root.CreateSubdirectory("localai").FullName);
        _state = LocalAiPaths.UseStateDirForTests(_root.CreateSubdirectory("state").FullName);
    }

    public void Dispose()
    {
        _state.Dispose();
        _localAi.Dispose();
        if (_root.Exists) _root.Delete(recursive: true);
    }

    [Fact]
    public void Cold_Internet_off_does_not_unload_or_persist_a_fresh_job()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(false);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        int unloads = 0, persisted = 0;
        var installer = Service(http, stop: () => { unloads++; return true; }, save: _ => persisted++);

        Assert.Contains("Internet permission", Assert.ThrowsAny<InvalidOperationException>(() =>
            installer.CreateManualInstall(Request(autoUnload: true), internet)).Message, StringComparison.Ordinal);

        Assert.Equal(0, unloads);
        Assert.Equal(0, persisted);
        Assert.Equal(0, transport.Requests);
        Assert.Empty(installer.ListJobs());
    }

    [Fact]
    public void Retired_admission_after_queue_persistence_cannot_unload_or_borrow_the_next_period()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        int unloads = 0;
        var installer = Service(http, stop: () => { unloads++; return true; }, save: snapshot =>
        {
            if (snapshot.Count == 0) return;
            internet.SetEnabled(false);
            internet.SetEnabled(true);
        });

        Assert.ThrowsAny<InvalidOperationException>(() => installer.CreateManualInstall(Request(autoUnload: true), internet));

        Assert.Equal(0, unloads);
        Assert.Equal(0, transport.Requests);
        Assert.Empty(installer.ListJobs());
    }

    [Fact]
    public void Offline_resume_retains_interrupted_status_and_original_partial_bytes()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        string id = Guid.NewGuid().ToString("N");
        byte[] prefix = [1, 2, 3];
        string partial = SeedInterrupted(id, prefix);
        var internet = Internet(false);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        int unloads = 0;
        var installer = Service(http, stop: () => { unloads++; return true; });
        var before = Assert.IsType<RuntimeInstallStatus>(installer.GetJob(id));
        string persisted = File.ReadAllText(LocalAiPaths.RuntimeInstallJobsFile);

        Assert.ThrowsAny<InvalidOperationException>(() => installer.ResumeManualJob(id, internet));

        var after = Assert.IsType<RuntimeInstallStatus>(installer.GetJob(id));
        Assert.Equal(RuntimeInstallJobStore.InterruptedStage, after.Stage);
        Assert.Equal(before.BytesDownloaded, after.BytesDownloaded);
        Assert.Equal(before.UpdatedUtc, after.UpdatedUtc);
        Assert.Equal(persisted, File.ReadAllText(LocalAiPaths.RuntimeInstallJobsFile));
        Assert.Equal(prefix, File.ReadAllBytes(partial));
        Assert.Equal(0, unloads);
        Assert.Equal(0, transport.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offline_attempt_reuses_the_existing_exact_build_without_a_release_request(bool comfy)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(false);
        var transport = new InertTransport();
        using var http = new HttpClient(transport);
        var store = Comfy();
        var installer = Service(http, store);

        RuntimeInstallStatus accepted;
        if (comfy)
        {
            var identity = new ComfyBuildIdentity("v1.0", "nvidia-cu126");
            string incoming = _root.CreateSubdirectory("incoming").FullName;
            Directory.CreateDirectory(Path.Combine(incoming, "ComfyUI"));
            Directory.CreateDirectory(Path.Combine(incoming, "python_embeded"));
            File.WriteAllText(Path.Combine(incoming, "ComfyUI", "main.py"), "# inert fixture");
            File.WriteAllText(Path.Combine(incoming, "python_embeded", "python.exe"), "not executable");
            store.StageExtracted(incoming, identity);
            accepted = installer.CreateManualInstall(new RuntimeInstallRequest
            {
                Backend = "media-comfyui", Tag = identity.Tag, Variant = identity.Variant
            }, internet);
        }
        else
        {
            string folder = Path.Combine(LocalAiPaths.RuntimeRoot, LocalAiPaths.RuntimeFolderName(Backend, TextTag));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, LocalAiPaths.LlamaServerExecutable), "not executable");
            LocalAiPaths.SetActiveRuntimeBuildTag(Backend, TextTag);
            accepted = installer.CreateManualInstall(Request(), internet);
        }

        Assert.Equal("completed", (await TerminalAsync(installer, accepted.Id)).Stage);
        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task Fresh_request_retires_its_held_release_lookup_when_Internet_is_cycled()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        var transport = new InertTransport(holdMetadata: true);
        using var http = new HttpClient(transport);
        var installer = Service(http);
        var accepted = installer.CreateManualInstall(Request(), internet);
        await transport.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));

        internet.SetEnabled(false);
        internet.SetEnabled(true);

        Assert.Equal(RuntimeInstallJobStore.InterruptedStage, (await TerminalAsync(installer, accepted.Id)).Stage);
        Assert.Equal(1, transport.Requests);
        Assert.True(transport.ObservedCancellation);
    }

    [Fact]
    public async Task An_install_already_waiting_in_the_queue_cannot_start_after_Internet_cycles()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        var transport = new InertTransport(holdMetadata: true);
        using var http = new HttpClient(transport);
        var installer = Service(http);
        var first = installer.CreateManualInstall(Request(), internet);
        await transport.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = installer.CreateManualInstall(new RuntimeInstallRequest
        {
            Backend = Backend, Tag = "b-synthetic-second"
        }, internet);

        internet.SetEnabled(false);
        internet.SetEnabled(true);

        Assert.Equal(RuntimeInstallJobStore.InterruptedStage, (await TerminalAsync(installer, first.Id)).Stage);
        var refused = await TerminalAsync(installer, queued.Id);
        Assert.Equal(RuntimeInstallJobStore.InterruptedStage, refused.Stage);
        Assert.Contains("Internet permission", refused.Error, StringComparison.Ordinal);
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task Resumed_range_request_is_canceled_and_preserves_partial_when_Internet_is_cycled()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        string id = Guid.NewGuid().ToString("N");
        byte[] prefix = [1, 2, 3];
        string partial = SeedInterrupted(id, prefix);
        var internet = Internet(false);
        var transport = new InertTransport(holdAsset: true);
        using var http = new HttpClient(transport);
        var installer = Service(http);
        internet.SetEnabled(true);
        Assert.Equal(id, installer.ResumeManualJob(id, internet)!.Id);
        await transport.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));

        internet.SetEnabled(false);
        internet.SetEnabled(true);

        Assert.Equal(RuntimeInstallJobStore.InterruptedStage, (await TerminalAsync(installer, id)).Stage);
        Assert.Equal(2, transport.Requests);
        Assert.True(transport.ObservedCancellation);
        Assert.Equal(3L, transport.RangeStart);
        Assert.Equal(prefix, File.ReadAllBytes(partial));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_restore_finishes_before_the_job_can_resume_and_user_cancel_wins(bool cancelDuringRestore)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        var transport = new InertTransport(holdMetadata: true);
        using var http = new HttpClient(transport);
        int? fakeResident = 42;
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = Service(http,
            stop: () => { fakeResident = null; return true; }, textProcess: () => fakeResident,
            activePath: () => "synthetic-resident-model",
            reload: async (_, token) =>
            {
                restoring.TrySetResult();
                await releaseRestore.Task.WaitAsync(token);
                return new LocalAiProcessManager.RuntimeResult(true, "Inert restore completed.");
            });
        var accepted = installer.CreateManualInstall(Request(autoUnload: true), internet);
        try
        {
            await transport.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            internet.SetEnabled(false);
            internet.SetEnabled(true);
            await restoring.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("downloading", installer.GetJob(accepted.Id)!.Stage);
            Assert.Throws<InvalidOperationException>(() => installer.ResumeManualJob(accepted.Id, internet));
            if (cancelDuringRestore) Assert.True(installer.CancelJob(accepted.Id));
        }
        finally { releaseRestore.TrySetResult(); }

        var finished = await TerminalAsync(installer, accepted.Id);
        Assert.Equal(cancelDuringRestore ? "cancelled" : RuntimeInstallJobStore.InterruptedStage, finished.Stage);
        Assert.Contains("previous text model was reloaded", finished.PerformanceMessage, StringComparison.Ordinal);
        Assert.Equal(1, transport.Requests);
        if (!cancelDuringRestore)
        {
            Assert.Equal(accepted.Id, installer.ResumeManualJob(accepted.Id, internet)!.Id);
            Assert.Equal("failed", (await TerminalAsync(installer, accepted.Id)).Stage);
            Assert.Equal(2, transport.Requests);
        }
    }

    [Fact]
    public async Task Explicit_cancel_during_transport_is_not_a_resumable_Internet_interruption()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        var transport = new InertTransport(holdMetadata: true);
        using var http = new HttpClient(transport);
        var installer = Service(http);
        var accepted = installer.CreateManualInstall(Request(), internet);
        await transport.Held.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(installer.CancelJob(accepted.Id));

        Assert.Equal("cancelled", (await TerminalAsync(installer, accepted.Id)).Stage);
        Assert.Throws<InvalidOperationException>(() => installer.ResumeManualJob(accepted.Id, internet));
        Assert.True(internet.GetEnabled());
        Assert.Equal(1, transport.Requests);
    }

    [Theory]
    [InlineData(0, true, "failed")]
    [InlineData(1, true, "interrupted")]
    [InlineData(2, true, "interrupted")]
    [InlineData(1, false, "cancelled")]
    [InlineData(2, false, "cancelled")]
    public async Task A_provider_cancellation_is_recoverable_only_if_permission_also_ended(
        int failureKind, bool retirePermission, string expectedStage)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        var touched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new IndependentFailure(touched, finish, failureKind));
        var installer = Service(http);
        var accepted = installer.CreateManualInstall(Request(), internet);
        try
        {
            await touched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (retirePermission)
            {
                internet.SetEnabled(false);
                internet.SetEnabled(true);
            }
        }
        finally { finish.TrySetResult(); }

        var terminal = await TerminalAsync(installer, accepted.Id);
        Assert.Equal(expectedStage, terminal.Stage);
        if (failureKind == 0)
            Assert.Contains("Synthetic unrelated metadata fault", terminal.Error, StringComparison.Ordinal);
        else if (retirePermission)
            Assert.Equal("The transfer did not finish. The original Internet permission also ended; resume explicitly if needed.",
                terminal.Error);
        else
            Assert.DoesNotContain("permission", terminal.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Desktop_routes_wire_manual_admission_without_changing_existing_owner_checks()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string program = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "Program.cs"));
        AssertRoute("/api/v1/runtime/builds/install", "installer.CreateManualInstall(request, internet)");
        AssertRoute("/api/v1/runtime/builds/install/{id}/resume", "installer.ResumeManualJob(id, internet)");

        void AssertRoute(string route, string handler)
        {
            int start = program.IndexOf("app.MapPost(\"" + route + "\"", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int next = program.IndexOf("\napp.Map", start + 1, StringComparison.Ordinal);
            Assert.True(next > start);
            string block = program[start..next];
            Assert.Contains(handler, block, StringComparison.Ordinal);
            Assert.Contains("}).RequireDesktopOwner();", block, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    public async Task Reviewed_comfy_variant_never_falls_back_on_start_or_resume(
        bool reviewed, bool resume, int expectedAssetRequests)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var internet = Internet(true);
        const string tag = "v-test-reviewed";
        const string variant = "nvidia";
        int? version = reviewed ? ReviewedComfyRuntimeProtocol.Version : null;
        var transport = new ComfyCompatibilityOnly(tag);
        using var http = new HttpClient(transport);
        string id = Guid.NewGuid().ToString("N");
        if (resume)
        {
            DateTime now = DateTime.UtcNow;
            RuntimeInstallJobStore.Save(LocalAiPaths.RuntimeInstallJobsFile, [new RuntimeInstallStatus
            {
                Id = id, Backend = ReviewedComfyRuntimeProtocol.Backend, Tag = tag, Variant = variant,
                ReviewedComfyVariantVersion = version, Stage = "downloading", CreatedUtc = now, UpdatedUtc = now
            }]);
        }

        var installer = Service(http);
        var accepted = resume ? installer.ResumeManualJob(id, internet)! : installer.CreateManualInstall(new RuntimeInstallRequest
        {
            Backend = ReviewedComfyRuntimeProtocol.Backend, Tag = tag, Variant = variant, ReviewedComfyVariantVersion = version
        }, internet);
        if (resume) Assert.Equal(id, accepted.Id);
        Assert.Equal(version, accepted.ReviewedComfyVariantVersion);
        var terminal = await TerminalAsync(installer, accepted.Id);
        Assert.Equal("failed", terminal.Stage);
        Assert.Equal(version, terminal.ReviewedComfyVariantVersion);
        Assert.Equal(reviewed ? "nvidia" : "nvidia-cu126", terminal.Variant);
        Assert.Equal(1, transport.Metadata);
        Assert.Equal(expectedAssetRequests, transport.AssetRequests);
        var reopened = Service(http).GetJob(accepted.Id);
        Assert.NotNull(reopened);
        Assert.Equal(version, reopened.ReviewedComfyVariantVersion);
        Assert.Equal(terminal.Variant, reopened.Variant);
        Assert.Null(Comfy().GetActiveIdentity());
    }

    [Theory]
    [InlineData("media-comfyui", null, 1)]
    [InlineData("media-comfyui", "NVIDIA", 1)]
    [InlineData("media-comfyui", "nvidia", 2)]
    [InlineData("text-vulkan", null, 1)]
    public void Misbound_review_never_admits_a_job(string backend, string? variant, int version)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        using var http = new HttpClient(new InertTransport());
        var installer = Service(http);
        Assert.Throws<InvalidDataException>(() => installer.CreateManualInstall(new RuntimeInstallRequest
        {
            Backend = backend, Tag = "v-test-reviewed", Variant = variant,
            ReviewedComfyVariantVersion = version
        }, Internet(true)));
        Assert.Empty(installer.ListJobs());
    }

    private sealed class ComfyCompatibilityOnly(string tag) : HttpMessageHandler
    {
        public int Metadata;
        public int AssetRequests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string name = "ComfyUI_windows_portable_nvidia_cu126.7z";
            string asset = $"https://github.com/Comfy-Org/ComfyUI/releases/download/{tag}/{name}";
            if (request.RequestUri?.AbsolutePath.EndsWith("/releases/tags/" + tag, StringComparison.Ordinal) == true)
            {
                Interlocked.Increment(ref Metadata);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        tag_name = tag, draft = false, prerelease = false,
                        assets = new[] { new { name, browser_download_url = asset, size = 5, digest = "sha256:" + new string('a', 64) } }
                    }))
                });
            }
            Assert.Equal(asset, request.RequestUri?.AbsoluteUri);
            Interlocked.Increment(ref AssetRequests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { RequestMessage = request });
        }
    }

    private InternetSettingsService Internet(bool enabled)
    {
        var internet = new InternetSettingsService(_root.FullName);
        internet.SetEnabled(enabled);
        return internet;
    }

    private ComfyRuntimeStore Comfy() => new(Path.Combine(_root.FullName, "active"), Path.Combine(_root.FullName, "store"));

    private RuntimeInstallService Service(HttpClient http, ComfyRuntimeStore? store = null,
        Func<bool>? stop = null, Action<IReadOnlyList<RuntimeInstallStatus>>? save = null,
        Func<int?>? textProcess = null, Func<string?>? activePath = null,
        Func<string, CancellationToken, Task<LocalAiProcessManager.RuntimeResult>>? reload = null)
    {
        var process = new LocalAiProcessManager();
        var regression = new RuntimeUpdateRegressionGuard(process, new NoProbe(), new RuntimeRegressionEvidenceStore(
            Path.Combine(_root.FullName, "regression.json")));
        return new RuntimeInstallService(process, http, new GpuInventoryService(), store ?? Comfy(), regression,
            saveJobSnapshot: save, generationActivity: new GenerationActivityTracker(),
            getTextProcessId: textProcess ?? (() => stop is null ? null : 42), stopText: stop,
            getActiveTextModelPath: activePath ?? (() => null), autoUnloadTimeout: TimeSpan.Zero,
            getMediaProcessId: () => null, isGamingActive: () => false, reloadTextModel: reload);
    }

    private static RuntimeInstallRequest Request(bool autoUnload = false) => new()
    {
        Backend = Backend, Tag = TextTag, AutoUnload = autoUnload
    };

    private static string SeedInterrupted(string id, byte[] prefix)
    {
        DateTime now = DateTime.UtcNow;
        RuntimeInstallJobStore.Save(LocalAiPaths.RuntimeInstallJobsFile, [new RuntimeInstallStatus
        {
            Id = id, Backend = Backend, Tag = TextTag, Stage = "downloading",
            BytesDownloaded = prefix.Length, TotalBytes = 10, CreatedUtc = now, UpdatedUtc = now
        }]);
        Directory.CreateDirectory(LocalAiPaths.RuntimeRoot);
        string partial = Path.Combine(LocalAiPaths.RuntimeRoot, ".staging-" + id + ".zip.partial");
        File.WriteAllBytes(partial, prefix);
        return partial;
    }

    private static async Task<RuntimeInstallStatus> TerminalAsync(RuntimeInstallService installer, string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var status = Assert.IsType<RuntimeInstallStatus>(installer.GetJob(id));
            if (status.Stage is "completed" or "cancelled" or "failed" or RuntimeInstallJobStore.InterruptedStage
                && RuntimeInstallJobStore.Load(LocalAiPaths.RuntimeInstallJobsFile).Any(persisted =>
                    persisted.Id == id && persisted.Stage == status.Stage && persisted.UpdatedUtc == status.UpdatedUtc))
                return status;
            await Task.Delay(10, deadline.Token);
        }
    }

    private sealed class NoProbe : ILlamaPerformanceProbe
    {
        public Task<LlamaPerformanceProbeMeasurement> RunAsync(string modelPath,
            LlamaPerformanceProfileDto profile, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An isolated installed reuse fixture must not run a benchmark.");
    }

    private sealed class IndependentFailure(TaskCompletionSource touched, TaskCompletionSource finish, int failureKind) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            touched.TrySetResult();
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var unrelated = new CancellationToken(canceled: true);
            if (failureKind == 1) throw new OperationCanceledException("Synthetic independent cancellation.", unrelated);
            if (failureKind == 2) throw new TaskCanceledException("Synthetic independent task cancellation.", null, unrelated);
            throw new InvalidDataException("Synthetic unrelated metadata fault.");
        }
    }

    private sealed class InertTransport(bool holdMetadata = false, bool holdAsset = false) : HttpMessageHandler
    {
        private int _requests;
        private int _cancelled;
        public int Requests => Volatile.Read(ref _requests);
        public bool ObservedCancellation => Volatile.Read(ref _cancelled) != 0;
        public long? RangeStart { get; private set; }
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _requests);
            bool metadata = request.RequestUri!.Host == "api.github.com";
            if ((metadata && holdMetadata && Requests == 1) || (!metadata && holdAsset))
            {
                RangeStart = request.Headers.Range?.Ranges.Single().From;
                Held.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _cancelled, 1);
                    throw;
                }
            }

            if (metadata && holdMetadata)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
            Assert.True(metadata);
            string name = PlatformAssetNames.For(TextTag, Backend);
            string download = "https://github.com/ggml-org/llama.cpp/releases/download/" + TextTag + "/" + name;
            string json = JsonSerializer.Serialize(new
            {
                tag_name = TextTag, assets = new[] { new { name, browser_download_url = download,
                    size = 10, digest = "sha256:" + new string('a', 64) } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
