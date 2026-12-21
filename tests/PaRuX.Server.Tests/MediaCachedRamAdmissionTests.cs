using System.Net;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("OverheadBenchmarkSerial")]
public sealed class MediaCachedRamAdmissionTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "parux-media-ram-evict-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _root;
    private readonly IDisposable _state;

    public MediaCachedRamAdmissionTests()
    {
        _root = LocalAiPaths.UseRootForTests(Path.Combine(_work, "localai"));
        _state = LocalAiPaths.UseStateDirForTests(Path.Combine(_work, "state"));
    }

    public void Dispose()
    {
        _state.Dispose();
        _root.Dispose();
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static ExecutionResourceDecision RejectedRam(double ramPercent = 91.5) => Guard(ramPercent);

    private static ExecutionResourceDecision AdmittedRam(double ramPercent = 72.0) => Guard(ramPercent);

    private static ExecutionResourceDecision Guard(double? ram, double? temperature = 65, int? vramUsed = 50,
        bool enforceVram = false) =>
        ExecutionResourceGuard.Evaluate(new ExecutionResourceSnapshot(ram,
            [new PaRuX.Contracts.GpuPerformanceTelemetryDto
            {
                TemperatureC = temperature, MemoryTotalMib = 100, MemoryUsedMib = vramUsed
            }]),
            new PaRuX.Contracts.ExecutionResourceBudget
            {
                MaxSystemRamPercent = 86, MaxGpuTemperatureC = 80, MaxVramPercent = 85
            }, enforceCurrentVram: enforceVram);

    [Fact]
    public void GetMediaWorkingSetBytes_returns_zero_when_no_media_process_is_tracked()
    {
        var manager = new LocalAiProcessManager(16384);
        Assert.Equal(0, manager.GetMediaWorkingSetBytes());
    }

    [Fact]
    public async Task The_idle_cache_path_refuses_without_a_managed_media_process()
    {
        int legacyCalls = 0;
        var manager = new LocalAiProcessManager(16384)
        {
            FreeMediaCachedModelsForTests = _ => { legacyCalls++; return Task.FromResult(true); }
        };

        Assert.False(await manager.TryFreeOwnedIdleMediaCacheAsync(CancellationToken.None));
        Assert.Equal(0, legacyCalls);
    }

    [Fact]
    public async Task An_already_cancelled_idle_release_does_not_attempt_a_cache_request()
    {
        var manager = new LocalAiProcessManager(16384);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.TryFreeOwnedIdleMediaCacheAsync(cts.Token));
    }

    [Fact]
    public async Task TryFreeMediaCachedModelsAsync_returns_false_when_media_is_not_healthy()
    {
        var manager = new LocalAiProcessManager(16384)
        {
            MediaPortForTests = FreePort(),
            MediaHealthProbeForTests = _ => Task.FromResult(false)
        };

        bool freed = await manager.TryFreeMediaCachedModelsAsync(CancellationToken.None);

        Assert.False(freed);
    }

    [Fact]
    public async Task TryFreeMediaCachedModelsAsync_posts_unload_and_free_memory_when_healthy()
    {
        int port = FreePort();
        string? capturedMethod = null;
        string? capturedPath = null;
        string? capturedBody = null;

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task server = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                string path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                if (path == "/system_stats")
                {
                    byte[] ok = Encoding.UTF8.GetBytes("{\"system\":{}}");
                    ctx.Response.StatusCode = 200;
                    await ctx.Response.OutputStream.WriteAsync(ok);
                    ctx.Response.Close();
                }
                else if (path == "/free")
                {
                    capturedMethod = ctx.Request.HttpMethod;
                    capturedPath = path;
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    capturedBody = await reader.ReadToEndAsync();
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Close();
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }
            }
        }, cts.Token);

        try
        {
            var manager = new LocalAiProcessManager(16384) { MediaPortForTests = port };
            bool freed = await manager.TryFreeMediaCachedModelsAsync(cts.Token);

            Assert.True(freed);
            Assert.Equal("POST", capturedMethod);
            Assert.Equal("/free", capturedPath);
            Assert.Equal("{\"unload_models\":true,\"free_memory\":true}", capturedBody);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await server; } catch { }
        }
    }

    [Fact]
    public async Task Media_cache_eviction_retries_after_free_and_admits_without_restarting_when_ram_drops()
    {
        int checks = 0;
        int frees = 0;
        int evicts = 0;

        ExecutionResourceDecision decision = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            checkRam: () => Task.FromResult(++checks == 1 ? RejectedRam() : AdmittedRam()),
            getMediaWorkingSetBytes: () => 2_000_000_000L,
            tryFreeMediaCachedModels: _ => { frees++; return Task.FromResult(true); },
            evictStaleMediaRuntime: _ => { evicts++; return Task.FromResult(true); },
            cancellationToken: CancellationToken.None,
            settleDelay: _ => Task.CompletedTask);

        Assert.True(decision.Allowed);
        Assert.Equal(2, checks);
        Assert.Equal(1, frees);
        Assert.Equal(0, evicts);
    }

    [Fact]
    public async Task Media_cache_eviction_restarts_stale_comfy_when_ram_stays_high_and_working_set_exceeds_threshold()
    {
        int checks = 0;
        int frees = 0;
        int evicts = 0;

        ExecutionResourceDecision decision = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            checkRam: () => Task.FromResult(++checks < 3 ? RejectedRam() : AdmittedRam()),
            getMediaWorkingSetBytes: () => 3_000_000_000L,
            tryFreeMediaCachedModels: _ => { frees++; return Task.FromResult(true); },
            evictStaleMediaRuntime: _ => { evicts++; return Task.FromResult(true); },
            cancellationToken: CancellationToken.None,
            settleDelay: _ => Task.CompletedTask);

        Assert.True(decision.Allowed);
        Assert.Equal(3, checks);
        Assert.Equal(1, frees);
        Assert.Equal(1, evicts);
    }

    [Fact]
    public async Task Media_cache_eviction_rejects_honestly_when_ram_stays_over_ceiling_after_eviction()
    {
        int checks = 0;
        int frees = 0;
        int evicts = 0;

        ExecutionResourceDecision decision = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            checkRam: () => { checks++; return Task.FromResult(RejectedRam(90.4)); },
            getMediaWorkingSetBytes: () => 3_000_000_000L,
            tryFreeMediaCachedModels: _ => { frees++; return Task.FromResult(true); },
            evictStaleMediaRuntime: _ => { evicts++; return Task.FromResult(true); },
            cancellationToken: CancellationToken.None,
            settleDelay: _ => Task.CompletedTask);

        Assert.False(decision.Allowed);
        Assert.Equal(90.4, decision.SystemRamUsedPercent);
        Assert.Equal(3, checks);
        Assert.Equal(1, frees);
        Assert.Equal(1, evicts);
    }

    [Fact]
    public async Task Media_cache_eviction_does_not_evict_when_working_set_is_below_threshold()
    {
        int checks = 0;
        int frees = 0;
        int evicts = 0;

        ExecutionResourceDecision decision = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            checkRam: () => { checks++; return Task.FromResult(RejectedRam()); },
            getMediaWorkingSetBytes: () => 1_000_000_000L,
            tryFreeMediaCachedModels: _ => { frees++; return Task.FromResult(true); },
            evictStaleMediaRuntime: _ => { evicts++; return Task.FromResult(true); },
            cancellationToken: CancellationToken.None,
            settleDelay: _ => Task.CompletedTask);

        Assert.False(decision.Allowed);
        Assert.Equal(1, checks);
        Assert.Equal(0, frees);
        Assert.Equal(0, evicts);
    }
    [Theory]
    [InlineData("thermal")]
    [InlineData("ram-thermal")]
    [InlineData("vram")]
    [InlineData("ram-vram")]
    [InlineData("opaque")]
    public async Task Denied_non_ram_only_snapshot_never_touches_the_media_runtime(string reason)
    {
        ExecutionResourceDecision refusal = reason switch
        {
            "thermal" => Guard(72, 81),
            "ram-thermal" => Guard(92, 81),
            "vram" => Guard(72, vramUsed: 86, enforceVram: true),
            "ram-vram" => Guard(92, vramUsed: 86, enforceVram: true),
            _ => new(false, false, null, null, null, "Unknown refusal")
        };
        Assert.False(refusal.Allowed);
        int checks = 0, workingSets = 0, frees = 0, stops = 0, waits = 0;
        var observed = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            () => Task.FromResult(++checks == 1 ? refusal : AdmittedRam()),
            () => { workingSets++; return 3_000_000_000L; },
            _ => { frees++; return Task.FromResult(true); },
            _ => { stops++; return Task.FromResult(true); },
            CancellationToken.None,
            _ => { waits++; return Task.CompletedTask; });
        Assert.Equal((1, 0, 0, 0, 0), (checks, workingSets, frees, stops, waits));
        Assert.Same(refusal, observed);
    }

    [Fact]
    public async Task Ram_reclaim_does_not_restart_the_runtime_when_the_second_snapshot_is_thermal()
    {
        ExecutionResourceDecision refusal = Guard(92, 81);
        int checks = 0, frees = 0, waits = 0, workingSets = 0;
        var observed = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            () => Task.FromResult(++checks == 1 ? RejectedRam() : refusal),
            () => { workingSets++; return 3_000_000_000L; },
            _ => { frees++; return Task.FromResult(true); },
            _ => throw new InvalidOperationException("A thermal refusal must not restart the runtime."),
            CancellationToken.None,
            _ => { waits++; return Task.CompletedTask; });
        Assert.Same(refusal, observed);
        Assert.Equal(2, checks);
        Assert.Equal(1, workingSets);
        Assert.Equal(1, frees);
        Assert.Equal(1, waits);
    }
    [Fact]
    public async Task Known_ram_only_refusal_keeps_existing_reclaim_policy_when_temperature_is_unavailable()
    {
        ExecutionResourceDecision initial = Guard(92, null);
        Assert.False(initial.Allowed);
        Assert.False(initial.TelemetryComplete);
        int checks = 0, frees = 0;
        var observed = await LocalRuntimeService.EvaluateRamWithMediaCacheEvictionAsync(
            () => Task.FromResult(++checks == 1 ? initial : Guard(72, null)),
            () => 3_000_000_000L,
            _ => { frees++; return Task.FromResult(true); },
            _ => throw new InvalidOperationException("Reclaim was enough."),
            CancellationToken.None,
            _ => Task.CompletedTask);
        Assert.True(observed.Allowed);
        Assert.Equal(2, checks);
        Assert.Equal(1, frees);
    }
}
