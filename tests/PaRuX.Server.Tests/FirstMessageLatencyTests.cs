using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("OverheadBenchmarkSerial")]
public sealed class FirstMessageLatencyTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "parux-first-msg-latency-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _rootScope;
    private readonly IDisposable _stateScope;
    private readonly IDisposable _modelsScope;
    private readonly IDisposable _portScope;
    private readonly int _port;

    public FirstMessageLatencyTests()
    {
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        _rootScope = LocalAiPaths.UseRootForTests(Path.Combine(_work, "localai"));
        _stateScope = LocalAiPaths.UseStateDirForTests(Path.Combine(_work, "state"));
        _modelsScope = ModelDownloadService.UseModelsDirectoryForTests(Path.Combine(_work, "models"));
        _portScope = LocalAiPaths.UseTextPortForTests(_port);
        ReasoningEffortCompatibility.Invalidate();
        GgufMetadataReader.InvalidateCache();
    }

    public void Dispose()
    {
        try { new LocalAiProcessManager(0).StopText(); } catch { }
        LocalAiProcessManager.ClearTextLaunchIdentity();
        ReasoningEffortCompatibility.Invalidate();
        GgufMetadataReader.InvalidateCache();
        _portScope.Dispose();
        _modelsScope.Dispose();
        _stateScope.Dispose();
        _rootScope.Dispose();
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string StageStubRuntime(string runtimeFolder)
    {
        string staged = Path.Combine(AppContext.BaseDirectory, "runtime-stub");
        Assert.True(File.Exists(Path.Combine(staged, LocalAiPaths.LlamaServerExecutable)),
            "PaRuX.RuntimeStub was not staged; this test requires the real child process stub.");
        Directory.CreateDirectory(runtimeFolder);
        foreach (string source in Directory.EnumerateFiles(staged, "llama-server*"))
            File.Copy(source, Path.Combine(runtimeFolder, Path.GetFileName(source)), overwrite: true);
        return Path.Combine(runtimeFolder, LocalAiPaths.LlamaServerExecutable);
    }

    private static void WriteModelBytes(string path, byte[] bytes, DateTime? lastWriteUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        if (lastWriteUtc is { } dt)
            File.SetLastWriteTimeUtc(path, dt);
    }

    [Fact]
    public void Sanity_probe_cache_persists_and_invalidates_on_file_or_runtime_change()
    {
        string runtimeV1 = Path.Combine(LocalAiPaths.RuntimeRoot, "llama.cpp-b10549-vulkan");
        string runtimeV2 = Path.Combine(LocalAiPaths.RuntimeRoot, "llama.cpp-b12000-vulkan");
        string runtimeCuda = Path.Combine(LocalAiPaths.RuntimeRoot, "llama.cpp-b10549-cuda12.4");
        string modelPath = Path.Combine(ModelDownloadService.ModelsDirectory, "cached-model.gguf");
        WriteModelBytes(modelPath, new byte[] { 1, 2, 3, 4 }, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(RuntimeSanityCache.TryCreateKey(runtimeV1, modelPath, out RuntimeSanityCache.Key key1));
        Assert.Equal("b10549", key1.RuntimeTag);
        Assert.Equal("text-vulkan", key1.Backend);
        Assert.False(RuntimeSanityCache.IsVerified(key1));

        RuntimeSanityCache.MarkVerified(key1);
        Assert.True(File.Exists(Path.Combine(LocalAiPaths.StateDir, RuntimeSanityCache.CacheFileName)));
        Assert.True(RuntimeSanityCache.IsVerified(key1));

        // Clearing in-memory state still reloads the persisted verification from disk.
        RuntimeSanityCache.Invalidate(deleteDiskFile: false);
        Assert.True(RuntimeSanityCache.IsVerified(key1));

        // Changing runtime tag or backend invalidates the key.
        Assert.True(RuntimeSanityCache.TryCreateKey(runtimeV2, modelPath, out RuntimeSanityCache.Key keyV2));
        Assert.False(RuntimeSanityCache.IsVerified(keyV2));
        Assert.True(RuntimeSanityCache.TryCreateKey(runtimeCuda, modelPath, out RuntimeSanityCache.Key keyCuda));
        Assert.False(RuntimeSanityCache.IsVerified(keyCuda));

        // Modifying the model file (size or timestamp) invalidates the key.
        WriteModelBytes(modelPath, new byte[] { 1, 2, 3, 4, 5, 6 }, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(RuntimeSanityCache.TryCreateKey(runtimeV1, modelPath, out RuntimeSanityCache.Key keyModified));
        Assert.False(RuntimeSanityCache.IsVerified(keyModified));

        // Deleting the disk cache file invalidates existing keys.
        RuntimeSanityCache.MarkVerified(keyModified);
        Assert.True(RuntimeSanityCache.IsVerified(keyModified));
        RuntimeSanityCache.Invalidate(deleteDiskFile: true);
        Assert.False(RuntimeSanityCache.IsVerified(keyModified));
    }

    [Fact]
    public async Task Sanity_probe_request_disables_thinking_with_budget_zero_and_max_tokens_8()
    {
        using var server = RecordingLoopbackServer.Start((_, _) =>
            (200, "{\"choices\":[{\"message\":{\"content\":\"4\"}}]}"));
        using var http = new HttpClient();

        RuntimeOutputSanity.Verdict verdict = await RuntimeOutputSanity.ProbeAsync(
            server.Endpoint, http, CancellationToken.None);

        Assert.True(verdict.Plausible, verdict.Reason);
        RecordingLoopbackServer.RecordedRequest req = Assert.Single(server.Requests);
        using JsonDocument body = JsonDocument.Parse(req.Body);
        Assert.Equal(8, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(body.RootElement.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(0, body.RootElement.GetProperty("reasoning_budget").GetInt32());
        Assert.False(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    [Fact]
    public async Task Verified_runtime_and_model_skips_blocking_sanity_probe_on_subsequent_launch()
    {
        StageStubRuntime(LocalAiPaths.RuntimeVulkanPath);
        string modelPath = Path.Combine(ModelDownloadService.ModelsDirectory, "verified-skip.gguf");
        WriteModelBytes(modelPath, new byte[64]);

        int probeCalls = 0;
        var manager = new LocalAiProcessManager(0)
        {
            InventoryProbe = () => GpuInventoryFixtures.Inventory(GpuInventoryFixtures.SoftwareRenderer()),
            TextHealthProbeForTests = _ => Task.FromResult(true),
            TextOutputSanityProbeForTests = _ =>
            {
                Interlocked.Increment(ref probeCalls);
                return Task.FromResult(new RuntimeOutputSanity.Verdict(true, "plausible"));
            }
        };

        try
        {
            LocalAiProcessManager.RuntimeResult first = await manager.StartArbitraryTextModelAsync(
                modelPath, "First", "Role: ", CancellationToken.None);
            Assert.True(first.Success, first.Message);
            Assert.Equal(1, probeCalls);

            Assert.True(manager.StopText());

            // Second launch of the exact same verified (runtime, model) must skip the sanity probe completely.
            LocalAiProcessManager.RuntimeResult second = await manager.StartArbitraryTextModelAsync(
                modelPath, "Second", "Role: ", CancellationToken.None);
            Assert.True(second.Success, second.Message);
            Assert.Equal(1, probeCalls);
        }
        finally
        {
            manager.StopText();
        }
    }

    [Fact]
    public async Task Ensure_launch_of_unverified_model_returns_after_health_without_blocking_on_sanity_probe()
    {
        StageStubRuntime(LocalAiPaths.RuntimeVulkanPath);
        WriteModelBytes(LocalAiPaths.SmallModel, new byte[64]);
        Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.TextProfileFile)!);
        File.WriteAllText(LocalAiPaths.TextProfileFile, "STANDARD");

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProbeFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new LocalAiProcessManager(0)
        {
            InventoryProbe = () => GpuInventoryFixtures.Inventory(GpuInventoryFixtures.SoftwareRenderer()),
            TextHealthProbeForTests = _ => Task.FromResult(true),
            TextOutputSanityProbeForTests = async ct =>
            {
                probeEntered.TrySetResult();
                await allowProbeFinish.Task.WaitAsync(ct).ConfigureAwait(false);
                return new RuntimeOutputSanity.Verdict(true, "plausible");
            }
        };

        try
        {
            // Ensure must return immediately after /health even while the unverified sanity probe is still pending.
            LocalAiProcessManager.RuntimeResult result = await manager.StartTextAsync(
                CancellationToken.None, modelPathOverride: null, intent: TextStartIntent.Ensure);
            Assert.True(result.Success, result.Message);

            // Background sanity probe runs asynchronously and marks the cache once it finishes.
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            allowProbeFinish.TrySetResult();

            Assert.True(RuntimeSanityCache.TryCreateKey(LocalAiPaths.RuntimeVulkanPath, LocalAiPaths.SmallModel, out RuntimeSanityCache.Key key));
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!RuntimeSanityCache.IsVerified(key) && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            Assert.True(RuntimeSanityCache.IsVerified(key));
        }
        finally
        {
            allowProbeFinish.TrySetResult();
            manager.StopText();
        }
    }

    [Fact]
    public async Task StartFreshExactTextModelAsync_restarts_healthy_resident_even_for_same_model()
    {
        StageStubRuntime(LocalAiPaths.RuntimeVulkanPath);
        WriteModelBytes(LocalAiPaths.SmallModel, new byte[] { 10, 20, 30, 40 }, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.TextProfileFile)!);
        File.WriteAllText(LocalAiPaths.TextProfileFile, "STANDARD");

        var manager = new LocalAiProcessManager(0)
        {
            InventoryProbe = () => GpuInventoryFixtures.Inventory(GpuInventoryFixtures.SoftwareRenderer()),
            TextOutputSanityProbeForTests = _ => Task.FromResult(new RuntimeOutputSanity.Verdict(true, "plausible"))
        };
        manager.TextHealthProbeForTests = _ => Task.FromResult(manager.GetTextProcessId() is not null);

        try
        {
            LocalAiProcessManager.RuntimeResult initial = await manager.StartTextAsync(CancellationToken.None);
            Assert.True(initial.Success, initial.Message);
            int? initialPid = manager.GetTextProcessId();
            Assert.NotNull(initialPid);

            LocalAiProcessManager.RuntimeResult restarted = await manager.StartFreshExactTextModelAsync(
                LocalAiPaths.SmallModel, "Standard", CancellationToken.None);
            Assert.True(restarted.Success, restarted.Message);
            int? restartedPid = manager.GetTextProcessId();
            Assert.NotNull(restartedPid);
            Assert.NotEqual(initialPid, restartedPid);

            // Modifying the file invalidates exact identity and triggers a real restart.
            WriteModelBytes(LocalAiPaths.SmallModel, new byte[] { 10, 20, 30, 40, 50, 60 }, new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
            LocalAiProcessManager.RuntimeResult restartedAfterChange = await manager.StartFreshExactTextModelAsync(
                LocalAiPaths.SmallModel, "Standard", CancellationToken.None);
            Assert.True(restartedAfterChange.Success, restartedAfterChange.Message);
            Assert.NotEqual(restartedPid, manager.GetTextProcessId());
        }
        finally
        {
            manager.StopText();
        }
    }

    [Fact]
    public async Task SmartRouterService_prewarms_and_memoizes_gguf_metadata_and_hardware_fit_until_file_changes()
    {
        string modelPath = Path.Combine(ModelDownloadService.ModelsDirectory, "Qwen3.5-4B-Q4_K_M.gguf");
        WriteModelBytes(modelPath, new byte[4096], new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));

        var process = new LocalAiProcessManager(0)
        {
            InventoryProbe = () => GpuInventoryFixtures.Inventory(GpuInventoryFixtures.SoftwareRenderer())
        };
        var runtimeManager = new RuntimeManagerService(process);
        var benchmarks = new ModelBenchmarkService(
            new ModelBenchmarkStore(Path.Combine(LocalAiPaths.StateDir, "bench")),
            new StubBenchmarkRunner());
        var profiler = new CapabilityProfiler.CapabilityProfilerStore(Path.Combine(LocalAiPaths.StateDir, "profiler"));
        var router = new SmartRouterService(runtimeManager, benchmarks, profiler);

        SmartRouterService.PrewarmCandidateMetadata();
        GgufModelInfo prewarmed = GgufMetadataReader.Read(modelPath);
        Assert.Same(prewarmed, GgufMetadataReader.Read(modelPath));

        long stamp = LocalAiPaths.RoutingInputsStamp();
        HardwareFitEstimate? firstFit = await router.EstimateHardwareFitMemoizedAsync(
            modelPath, gpuDetected: false, stamp, CancellationToken.None);
        Assert.NotNull(firstFit);

        HardwareFitEstimate? secondFit = await router.EstimateHardwareFitMemoizedAsync(
            modelPath, gpuDetected: false, stamp, CancellationToken.None);
        Assert.Same(firstFit, secondFit);

        // Changing file size + mtime invalidates both GGUF reader and SmartRouter fit memoization.
        WriteModelBytes(modelPath, new byte[1024 * 1024], new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc));
        GgufModelInfo reloaded = GgufMetadataReader.Read(modelPath);
        Assert.NotSame(prewarmed, reloaded);

        HardwareFitEstimate? updatedFit = await router.EstimateHardwareFitMemoizedAsync(
            modelPath, gpuDetected: false, stamp, CancellationToken.None);
        Assert.NotNull(updatedFit);
        Assert.NotSame(firstFit, updatedFit);
        Assert.True(updatedFit!.NeededMib > firstFit!.NeededMib);
    }

    [Fact]
    public async Task PrepareProviderPayloadAsync_disables_thinking_and_does_not_upgrade_minimal_to_low_for_trivial_greeting()
    {
        const string qwen38Template =
            "{%- if enable_thinking is defined and enable_thinking is false %}\n" +
            "{%- set resolved_reasoning_effort = reasoning_effort|default('xhigh') %}\n" +
            "{%- if resolved_reasoning_effort not in ('xhigh', 'medium', 'low') %}\n" +
            "{{- raise_exception('Unexpected reasoning effort ' ~ reasoning_effort) }}";

        using var propsServer = RecordingLoopbackServer.Start((method, path) =>
            method == "GET" && path == "/props"
                ? (200, JsonSerializer.Serialize(new { chat_template = qwen38Template }))
                : (404, "{}"));
        using var propsPortScope = LocalAiPaths.UseTextPortForTests(propsServer.Port);

        var process = new LocalAiProcessManager(0);
        var runtime = new LocalRuntimeService(null!, process, null!);
        var models = new ModelDownloadService();
        var chatProxy = new ChatProxyService(
            runtime,
            new StubRoleRouter(),
            null!,
            null!,
            null!,
            null!,
            null!,
            models,
            process,
            null!);

        // Case A: "ciao" with PreferLowLatency=true against a template supporting enable_thinking and ('xhigh','medium','low').
        var fastCiao = new ChatCompletionRequest
        {
            PreferLowLatency = true,
            Messages = [new ChatCompletionMessage { Role = "user", Content = "ciao" }]
        };
        JsonObject fastPayload = await chatProxy.PrepareProviderPayloadAsync(fastCiao, stream: true, CancellationToken.None);
        Assert.Equal(0, fastPayload["reasoning_budget"]!.GetValue<int>());
        Assert.Equal(0, fastPayload["thinking_budget_tokens"]!.GetValue<int>());
        JsonObject fastKwargs = fastPayload["chat_template_kwargs"]!.AsObject();
        Assert.False(fastKwargs["enable_thinking"]!.GetValue<bool>());
        Assert.NotEqual("low", fastKwargs["reasoning_effort"]?.GetValue<string>());
        Assert.False(fastKwargs.ContainsKey("reasoning_effort"));

        // Case B: "ciao" with PreferLowLatency=false (Budget == 0 from adaptive policy).
        var normalCiao = new ChatCompletionRequest
        {
            PreferLowLatency = false,
            Messages = [new ChatCompletionMessage { Role = "user", Content = "ciao" }]
        };
        JsonObject normalPayload = await chatProxy.PrepareProviderPayloadAsync(normalCiao, stream: true, CancellationToken.None);
        Assert.Equal(0, normalPayload["reasoning_budget"]!.GetValue<int>());
        Assert.Equal(0, normalPayload["thinking_budget_tokens"]!.GetValue<int>());
        Assert.False(normalPayload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());

        // Case C: Template that explicitly includes 'none' maps minimal -> none (never 'low').
        ReasoningEffortCompatibility.Invalidate();
        const string templateWithNone =
            "{%- if enable_thinking is defined %}\n" +
            "{%- if reasoning_effort not in ('none', 'low', 'medium', 'high') %}{{- raise_exception('bad') }}";
        using var nonePropsServer = RecordingLoopbackServer.Start((method, path) =>
            method == "GET" && path == "/props"
                ? (200, JsonSerializer.Serialize(new { chat_template = templateWithNone }))
                : (404, "{}"));
        using var nonePortScope = LocalAiPaths.UseTextPortForTests(nonePropsServer.Port);

        JsonObject nonePayload = await chatProxy.PrepareProviderPayloadAsync(fastCiao, stream: true, CancellationToken.None);
        Assert.Equal(0, nonePayload["reasoning_budget"]!.GetValue<int>());
        Assert.False(nonePayload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("none", nonePayload["chat_template_kwargs"]!["reasoning_effort"]!.GetValue<string>());
    }

    [WindowsFact("Uses Windows TCP listener ownership to verify cold routing runs before EnsureReadyAsync.")]
    public async Task Cold_proxy_resolves_target_model_before_EnsureReadyAsync_without_starting_standard_model()
    {
        WriteModelBytes(LocalAiPaths.StandardModel, new byte[64]);
        string candidatePath = Path.Combine(ModelDownloadService.ModelsDirectory, "candidate-fast.gguf");
        WriteModelBytes(candidatePath, new byte[64]);

        var process = new LocalAiProcessManager(0)
        {
            LaunchInterceptForTests = (exe, args) =>
                throw new InvalidOperationException("EnsureReadyAsync should not cold-start StandardModel: " + exe)
        };

        WebApplication? candidateListener = null;
        bool resolveCalledBeforeColdStart = false;
        int resolveCount = 0;

        try
        {
            using var baseFactory = new ApiSecurityTests.PaRuXFactory();
            using WebApplicationFactory<global::Program> factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<LocalAiProcessManager>();
                    services.AddSingleton(process);
                    services.RemoveAll<IRoleRouter>();
                    services.AddSingleton<IRoleRouter>(new CallbackRoleRouter(async (_, ct) =>
                    {
                        Interlocked.Increment(ref resolveCount);
                        // At the moment SmartRouterService.ResolveAsync is entered on a cold system,
                        // EnsureReadyAsync must NOT have started StandardModel yet.
                        Assert.Null(process.GetTextProcessId());
                        resolveCalledBeforeColdStart = true;

                        WebApplicationBuilder appBuilder = WebApplication.CreateBuilder();
                        appBuilder.Logging.ClearProviders();
                        appBuilder.WebHost.UseUrls("http://127.0.0.1:" + _port);
                        WebApplication app = appBuilder.Build();
                        app.MapGet("/health", () => Results.Json(new { status = "ok" }));
                        app.MapGet("/props", () => Results.Json(new
                        {
                            default_generation_settings = new { n_ctx = 8192 },
                            chat_template = "{%- if enable_thinking is defined %}{%- endif %}"
                        }));
                        app.MapPost("/v1/chat/completions", async ctx =>
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentType = "text/event-stream";
                            await ctx.Response.WriteAsync(
                                "data: {\"choices\":[{\"delta\":{\"content\":\"Ciao!\"}}]}\n\ndata: [DONE]\n\n", ct);
                        });
                        await app.StartAsync(ct);
                        candidateListener = app;

                        return new RouteDecisionDto
                        {
                            Mode = RouteMode.Auto,
                            FellBackToStandard = false,
                            Success = true,
                            Swapped = true,
                            ResolvedRole = "standard",
                            ModelPath = candidatePath,
                            Message = "Resolved candidate directly.",
                            DurationMs = 1,
                            DecidedUtc = DateTime.UtcNow
                        };
                    }));
                }));

            using HttpClient client = factory.CreateClient();
            ServerState serverState = factory.Services.GetRequiredService<ServerState>();
            client.DefaultRequestHeaders.Add("X-PaRuX-Token", serverState.Token);

            using HttpResponseMessage response = await client.PostAsJsonAsync(
                "/api/v1/chat/completions",
                new ChatCompletionRequest
                {
                    Model = "parux-auto:balanced",
                    Stream = true,
                    PreferLowLatency = true,
                    Messages = [new ChatCompletionMessage { Role = "user", Content = "ciao" }]
                });

            string body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(resolveCalledBeforeColdStart);
            Assert.Equal(1, resolveCount);
            Assert.Contains("Ciao!", body, StringComparison.Ordinal);
        }
        finally
        {
            if (candidateListener != null)
                await candidateListener.DisposeAsync();
        }
    }

    private sealed class StubBenchmarkRunner : IModelBenchmarkRunner
    {
        public Task<ModelBenchmarkMeasurement> RunAsync(string modelPath, CancellationToken ct) =>
            Task.FromResult(new ModelBenchmarkMeasurement(10.0, 1, 1, "stub", "stub-hw"));
    }

    private sealed class CallbackRoleRouter(Func<RouteRequest, CancellationToken, Task<RouteDecisionDto>> onResolve) : IRoleRouter
    {
        public Task<RouteDecisionDto> ResolveAsync(RouteRequest request, CancellationToken ct) => onResolve(request, ct);

        public Task<List<CandidateEvidenceDto>> GetCandidateEvidenceAsync(string role, CancellationToken ct) =>
            Task.FromResult(new List<CandidateEvidenceDto>());

        public List<RouteDecisionDto> ListDecisions() => new();
    }

    private sealed class StubRoleRouter : IRoleRouter
    {
        public Task<RouteDecisionDto> ResolveAsync(RouteRequest request, CancellationToken ct) =>
            Task.FromResult(new RouteDecisionDto
            {
                Mode = RouteMode.Auto,
                FellBackToStandard = false,
                Success = true,
                Swapped = false,
                ResolvedRole = "standard",
                Message = "stub",
                DurationMs = 0,
                DecidedUtc = DateTime.UtcNow
            });

        public Task<List<CandidateEvidenceDto>> GetCandidateEvidenceAsync(string role, CancellationToken ct) =>
            Task.FromResult(new List<CandidateEvidenceDto>());

        public List<RouteDecisionDto> ListDecisions() => new();
    }

    private sealed class RecordingLoopbackServer : IDisposable
    {
        internal sealed record RecordedRequest(string Method, string Path, string Body);

        private readonly TcpListener _listener;
        private readonly Func<string, string, (int Status, string Body)> _handler;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _acceptLoop;

        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string Endpoint => "http://127.0.0.1:" + Port;

        private RecordingLoopbackServer(TcpListener listener, Func<string, string, (int Status, string Body)> handler)
        {
            _listener = listener;
            _handler = handler;
            _acceptLoop = Task.Run(AcceptAsync);
        }

        public static RecordingLoopbackServer Start(Func<string, string, (int Status, string Body)> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new RecordingLoopbackServer(listener, handler);
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
                catch { return; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(requestLine)) return;
                    string[] parts = requestLine.Split(' ');
                    string method = parts.Length > 0 ? parts[0] : "GET";
                    string path = parts.Length > 1 ? parts[1] : "/";

                    int contentLength = 0;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
                    {
                        const string clHeader = "Content-Length:";
                        if (line.StartsWith(clHeader, StringComparison.OrdinalIgnoreCase))
                            contentLength = int.Parse(line[clHeader.Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }

                    string body = string.Empty;
                    if (contentLength > 0)
                    {
                        var buf = new char[contentLength];
                        int readTotal = 0;
                        while (readTotal < contentLength)
                        {
                            int n = await reader.ReadAsync(buf.AsMemory(readTotal, contentLength - readTotal)).ConfigureAwait(false);
                            if (n == 0) break;
                            readTotal += n;
                        }
                        body = new string(buf, 0, readTotal);
                    }

                    Requests.Enqueue(new RecordedRequest(method, path, body));
                    (int status, string responseBody) = _handler(method, path);
                    byte[] payload = Encoding.UTF8.GetBytes(responseBody);
                    string head = "HTTP/1.1 " + status + " " + (status == 200 ? "OK" : "Error") + "\r\n"
                        + "Content-Type: application/json\r\n"
                        + "Content-Length: " + payload.Length + "\r\n"
                        + "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
                    await stream.WriteAsync(payload).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(5)); } catch { }
            _stop.Dispose();
        }
    }
}
