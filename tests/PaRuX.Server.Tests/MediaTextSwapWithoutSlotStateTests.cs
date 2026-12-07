using System.Net;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Real-app regression: with a tuned (speculative / large-context) chat model resident, Create > Image
/// failed because /slots gave no trustworthy state, and later because RAM admission counted the
/// outgoing 12.8 GB text process.
/// </summary>
public sealed class MediaTextSwapWithoutSlotStateTests
{
    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static HttpListener ServeSlotsAs(int port, HttpStatusCode status)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = await listener.GetContextAsync();
                    ctx.Response.StatusCode = (int)status;
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });
        return listener;
    }

    [Fact]
    public async Task Server_without_slot_endpoint_and_idle_parux_leases_does_not_block_the_swap()
    {
        int port = FreePort();
        using IDisposable portScope = LocalAiPaths.UseTextPortForTests(port);
        using IDisposable evidence = TextInferenceQuiescence.OverrideBusyEvidenceForTests(_ => Task.FromResult(false));
        using HttpListener server = ServeSlotsAs(port, HttpStatusCode.NotFound);

        await TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [Fact]
    public async Task Server_without_slot_endpoint_but_positive_busy_evidence_still_refuses_after_bounded_wait()
    {
        int port = FreePort();
        using IDisposable portScope = LocalAiPaths.UseTextPortForTests(port);
        using IDisposable evidence = TextInferenceQuiescence.OverrideBusyEvidenceForTests(_ => Task.FromResult(true));
        using HttpListener server = ServeSlotsAs(port, HttpStatusCode.Forbidden);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromMilliseconds(600), CancellationToken.None));
    }

    [Fact]
    public async Task Server_without_slot_endpoint_waits_for_active_parux_text_lease()
    {
        int port = FreePort();
        using IDisposable portScope = LocalAiPaths.UseTextPortForTests(port);
        using IDisposable evidence = TextInferenceQuiescence.OverrideBusyEvidenceForTests(_ => Task.FromResult(false));
        using HttpListener server = ServeSlotsAs(port, HttpStatusCode.NotFound);

        await using (await MediaExecutionCoordinator.Current.AcquireTextAsync("test:chat", CancellationToken.None))
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromMilliseconds(600), CancellationToken.None));
        }
        await TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    private static HttpListener ServeProps(int port, string propsJson, List<string> requested)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = await listener.GetContextAsync();
                    string path = ctx.Request.Url!.AbsolutePath;
                    lock (requested) requested.Add(path);
                    if (path == "/props")
                    {
                        byte[] body = System.Text.Encoding.UTF8.GetBytes(propsJson);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else if (path == "/slots")
                    {
                        byte[] body = System.Text.Encoding.UTF8.GetBytes("[{\"id\":0,\"is_processing\":false}]");
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });
        return listener;
    }

    [Fact]
    public async Task A_sleeping_text_server_is_idle_and_is_not_woken_by_the_media_takeover()
    {
        // Live 2026-12-07: llama-server slept after 10 idle minutes; /slots woke it, the 2.3 s model reload outran the 2 s
        // probe and Create > Edit was refused. A sleeping server holds no request, so /props alone must settle it.
        int port = FreePort();
        using IDisposable portScope = LocalAiPaths.UseTextPortForTests(port);
        var requested = new List<string>();
        using HttpListener server = ServeProps(port, "{\"is_sleeping\":true,\"total_slots\":1}", requested);

        TextInferenceQuiescence.SlotProbe probe = await TextInferenceQuiescence.ProbeAsync(CancellationToken.None);
        await TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(TextInferenceQuiescence.SlotState.Idle, probe.State);
        lock (requested) Assert.DoesNotContain("/slots", requested);
    }

    [Fact]
    public async Task An_awake_text_server_is_still_judged_by_its_slots()
    {
        int port = FreePort();
        using IDisposable portScope = LocalAiPaths.UseTextPortForTests(port);
        var requested = new List<string>();
        using HttpListener server = ServeProps(port, "{\"is_sleeping\":false,\"total_slots\":1}", requested);

        TextInferenceQuiescence.SlotProbe probe = await TextInferenceQuiescence.ProbeAsync(CancellationToken.None);

        Assert.Equal(TextInferenceQuiescence.SlotState.Idle, probe.State);
        Assert.Equal(1, probe.Slots);
        lock (requested) Assert.Contains("/slots", requested);
    }

    [Fact]
    public async Task Ram_preflight_failure_is_reported_before_the_media_runtime_is_started()
    {
        bool started = false;
        // 98.4% used and the outgoing resident only explains 5%: still over budget, refuse at once.
        ExecutionResourceDecision rejected = ExecutionResourceGuard.Evaluate(
            new ExecutionResourceSnapshot(98.4, Array.Empty<GpuPerformanceTelemetryDto>(), 5),
            Budget(86), enforceCurrentVram: false);
        Assert.False(rejected.Allowed);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalRuntimeService.StartMediaRuntimeAfterPreflightAsync(
                () => Task.FromResult(Allowed()),
                () => Task.FromResult(rejected),
                () => { started = true; return Task.FromResult(new LocalAiProcessManager.RuntimeResult(true, "ok")); }));

        Assert.Contains("system RAM", error.Message);
        Assert.False(started);
    }

    [Fact]
    public async Task Outgoing_text_resident_is_discounted_so_the_media_runtime_starts()
    {
        bool started = false;
        // 98.4% used, of which the 12.8 GB chat server is 20%: 78.4% after it exits is admitted.
        ExecutionResourceDecision admitted = ExecutionResourceGuard.Evaluate(
            new ExecutionResourceSnapshot(98.4, Array.Empty<GpuPerformanceTelemetryDto>(), 20),
            Budget(86), enforceCurrentVram: false);
        Assert.True(admitted.Allowed);

        await LocalRuntimeService.StartMediaRuntimeAfterPreflightAsync(
            () => Task.FromResult(Allowed()),
            () => Task.FromResult(admitted),
            () => { started = true; return Task.FromResult(new LocalAiProcessManager.RuntimeResult(true, "ok")); });
        Assert.True(started);
    }

    private static ExecutionResourceDecision Allowed() =>
        new(true, true, null, null, null, "ok");

    private static ExecutionResourceBudget Budget(int ram) => new()
    {
        MaxSystemRamPercent = ram,
        MaxVramPercent = 92,
        MaxGpuTemperatureC = 85
    };
}
