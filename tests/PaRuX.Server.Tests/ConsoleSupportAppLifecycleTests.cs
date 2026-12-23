using System.Collections.Concurrent;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleSupportAppLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Exiting_during_preflight_cancels_even_a_late_success_without_starting_or_stopping()
    {
        var sequence = new ConcurrentQueue<string>();
        var lifecycle = new ConsoleSupportAppLifecycle(sequence.Enqueue);
        var preflight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken preflightToken = default;
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            ct => { preflightToken = ct; return preflight.Task; }, Started, Stopped));
        Task ended = session.EndAsync();
        Assert.True(preflightToken.IsCancellationRequested);
        Assert.True(preflightToken.WaitHandle.WaitOne(0));
        Assert.False(ended.IsCompleted);
        Assert.Null(lifecycle.TryBegin(_ => Task.FromResult(true), Started, Stopped));

        preflight.SetResult(true); // Deliberately ignores cancellation.
        await ended.WaitAsync(Timeout);
        Assert.Empty(sequence);
        Assert.Throws<ObjectDisposedException>(() => preflightToken.WaitHandle);

        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), Started, Stopped));
        await next.EndAsync().WaitAsync(Timeout);
        Assert.Equal(new[] { "start", "stop" }, sequence.ToArray());

        Task Started() { sequence.Enqueue("start"); return Task.CompletedTask; }
        Task<bool> Stopped() { sequence.Enqueue("stop"); return Task.FromResult(true); }
    }

    [Fact]
    public async Task Dispatched_start_settles_then_one_stop_completes_before_new_admission()
    {
        var sequence = new ConcurrentQueue<string>();
        var lifecycle = new ConsoleSupportAppLifecycle(sequence.Enqueue);
        var startReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true),
            async () =>
            {
                sequence.Enqueue("start sent");
                await startReply.Task;
                sequence.Enqueue("start answered");
            },
            async () =>
            {
                sequence.Enqueue("stop sent");
                stopSent.SetResult();
                await stopReply.Task;
                sequence.Enqueue("stop answered");
                return true;
            }));
        Task ended = session.EndAsync();
        Assert.Same(ended, session.EndAsync());
        Assert.Equal(new[] { "start sent" }, sequence.ToArray());
        Assert.Null(lifecycle.TryBegin(_ => Task.FromResult(true), NoOp, Confirmed));

        startReply.SetResult();
        await stopSent.Task.WaitAsync(Timeout);
        Assert.False(ended.IsCompleted);
        Assert.Null(lifecycle.TryBegin(_ => Task.FromResult(true), NoOp, Confirmed));

        stopReply.SetResult();
        await ended.WaitAsync(Timeout);
        Assert.Equal(new[] { "start sent", "start answered", "stop sent", "stop answered" }, sequence.ToArray());
        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(false), NoOp, Confirmed));
        await next.EndAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task Ambiguous_start_still_requests_stop_without_permanently_latching_the_shell()
    {
        var sequence = new ConcurrentQueue<string>();
        var lifecycle = new ConsoleSupportAppLifecycle(sequence.Enqueue);
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true),
            () => Task.FromException(new InvalidOperationException("ambiguous response")),
            () => Task.FromException<bool>(new TimeoutException("no confirmation"))));

        await session.EndAsync().WaitAsync(Timeout);
        Assert.Equal(new[]
        {
            "Console support apps start failed: InvalidOperationException",
            "Console support apps stop not confirmed: TimeoutException"
        }, sequence.ToArray());
        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(false), NoOp, Confirmed));
        await next.EndAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task Transport_uncertainty_retries_scoped_stop_once_and_reports_a_real_result()
    {
        int calls = 0;
        var clean = new SupportAppStatus(true, [], [], false, SupportAppLimits.MaxApps, string.Empty);
        var settled = await ConsoleSupportAppLifecycle.RetryStopIfTransportUncertainAsync(() =>
            ++calls == 1 ? Task.FromException<SupportAppStatus>(new TimeoutException("no reply")) : Task.FromResult(clean));
        Assert.Same(clean, settled);
        Assert.Equal(2, calls);

        calls = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => ConsoleSupportAppLifecycle.RetryStopIfTransportUncertainAsync(() =>
        {
            calls++;
            return Task.FromException<SupportAppStatus>(new TimeoutException("no reply"));
        }));
        Assert.Equal(2, calls);

        calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ConsoleSupportAppLifecycle.RetryStopIfTransportUncertainAsync(() =>
        {
            calls++;
            return Task.FromException<SupportAppStatus>(new InvalidOperationException("not a transport failure"));
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Disabled_preflight_does_not_send_a_start_or_stop()
    {
        var lifecycle = new ConsoleSupportAppLifecycle(_ => { });
        int mutations = 0;
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(false), Mutate, Stop));

        await session.EndAsync().WaitAsync(Timeout);
        Assert.Equal(0, mutations);

        Task Mutate() { Interlocked.Increment(ref mutations); return Task.CompletedTask; }
        Task<bool> Stop() { Interlocked.Increment(ref mutations); return Task.FromResult(true); }
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, SupportAppOutcome.Stopped, true)]
    [InlineData(false, SupportAppOutcome.NotStopped, false)]
    [InlineData(false, SupportAppOutcome.Started, false)]
    [InlineData(true, null, false)]
    [InlineData(true, SupportAppOutcome.Stopped, false)]
    public async Task Stop_reports_its_result_honestly_without_permanently_latching_the_shell(
        bool damaged, SupportAppOutcome? outcome, bool expected)
    {
        var status = new SupportAppStatus(true,
            new[] { new SupportAppRow(new SupportAppEntry("helper", "Helper", "placeholder.exe"), ComponentOwnership.USER_MANAGED, null, false) },
            outcome.HasValue
                ? new[] { new SupportAppResult("helper", "Helper", outcome.Value, "Core result", 0) }
                : Array.Empty<SupportAppResult>(),
            damaged, SupportAppLimits.MaxApps, string.Empty);
        var log = new List<string>();
        var lifecycle = new ConsoleSupportAppLifecycle(log.Add);
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), NoOp, () => Task.FromResult(ConsoleSupportAppLifecycle.IsStopConfirmed(status))));

        await session.EndAsync().WaitAsync(Timeout);
        Assert.Equal(expected, log.Count == 0);
        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(false), NoOp, Confirmed));
        await next.EndAsync().WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unconfirmed_early_stop_is_retried_only_at_final_exit(bool finalConfirms)
    {
        var lifecycle = new ConsoleSupportAppLifecycle(_ => { });
        int stops = 0;
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), NoOp, () => Task.FromResult(++stops == 2 && finalConfirms)));

        Assert.False(await session.TryEndAfterStartupAsync(() => true));
        Assert.False(await session.TryEndAfterStartupAsync(() => true));
        Assert.Equal(1, stops);
        Assert.Null(lifecycle.TryBegin(_ => Task.FromResult(true), NoOp, Confirmed));

        var ending = session.EndAsync(retryUnconfirmedEarlyStop: true);
        Assert.Same(ending, session.EndAsync(retryUnconfirmedEarlyStop: true));
        await ending.WaitAsync(Timeout);
        Assert.Equal(2, stops);
        Assert.Equal(finalConfirms, await session.TryEndAfterStartupAsync(() => true));
        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(false), NoOp, Confirmed));
        await next.EndAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task Final_exit_waits_for_an_in_flight_early_stop_before_retrying()
    {
        var lifecycle = new ConsoleSupportAppLifecycle(_ => { });
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0;
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), NoOp, () => Interlocked.Increment(ref stops) == 1 ? reply.Task : Confirmed()));

        Task<bool> early = session.TryEndAfterStartupAsync(() => true);
        Task final = session.EndAsync(retryUnconfirmedEarlyStop: true);
        Assert.False(early.IsCompleted);
        Assert.False(final.IsCompleted);
        Assert.Equal(1, stops);
        reply.SetResult(false);

        Assert.False(await early.WaitAsync(Timeout));
        await final.WaitAsync(Timeout);
        Assert.Equal(2, stops);
        Assert.True(await session.TryEndAfterStartupAsync(() => true));
    }

    [Fact]
    public async Task Unknown_exit_does_not_retry_and_a_retired_session_cannot_stop_a_new_one()
    {
        var lifecycle = new ConsoleSupportAppLifecycle(_ => { });
        var requests = new List<string>();
        var old = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), NoOp, () => { requests.Add("old"); return Task.FromResult(false); }));

        Assert.False(await old.TryEndAfterStartupAsync(() => true));
        await old.EndAsync(retryUnconfirmedEarlyStop: false).WaitAsync(Timeout);
        Assert.Equal(new[] { "old" }, requests);
        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), NoOp, () => { requests.Add("new"); return Confirmed(); }));

        // A delayed callback from the previous watch cannot add or retarget cleanup.
        await old.EndAsync(retryUnconfirmedEarlyStop: true).WaitAsync(Timeout);
        Assert.False(await old.TryEndAfterStartupAsync(() => true));
        Assert.Equal(new[] { "old" }, requests);

        await next.EndAsync().WaitAsync(Timeout);
        Assert.Equal(new[] { "old", "new" }, requests);
    }

    [Fact]
    public async Task Early_release_never_queues_stop_behind_start_or_bypasses_the_live_game_guard()
    {
        var lifecycle = new ConsoleSupportAppLifecycle(_ => { });
        var startReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0;
        var session = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), () => startReply.Task,
            () => { Interlocked.Increment(ref stops); return Task.FromResult(true); }));

        Assert.False(await session.TryEndAfterStartupAsync(() => true));
        Assert.Equal(0, stops);
        startReply.SetResult();

        // With a live game, the early-release permission cannot become true even as Start settles.
        Assert.False(await session.TryEndAfterStartupAsync(() => false));
        Assert.Equal(0, stops);
        await session.EndAsync().WaitAsync(Timeout);
        Assert.True(await session.TryEndAfterStartupAsync(() => true));
        Assert.Equal(1, stops);

        // A synchronous Start makes the second scenario deterministically eligible, so a
        // false game guard (not an unsettled startup) is what prevents early Stop.
        var next = Assert.IsType<ConsoleSupportAppLifecycle.Session>(lifecycle.TryBegin(
            _ => Task.FromResult(true), NoOp,
            () => { Interlocked.Increment(ref stops); return Task.FromResult(true); }));
        Assert.False(await next.TryEndAfterStartupAsync(() => false));
        Assert.Equal(1, stops);
        Assert.True(await next.TryEndAfterStartupAsync(() => true));
        await next.EndAsync().WaitAsync(Timeout);
        Assert.Equal(2, stops); // The normal close must not issue Stop again.
    }

    [Fact]
    public void The_console_watch_ends_its_own_session_before_releasing_handoff_admission()
    {
        string view = ReadSource("src", "PaRuX.App", "MainWindow.PlayniteStartup.cs");

        Assert.Contains("_consoleSupportApps.TryBegin(", view);
        Assert.Contains("consoleHandoffWatcher: true, support: support", view);
        Assert.Contains("if (!consoleHandoffWatcher &&", view);
        Assert.Contains("mayReleaseOnOwnedDesktop: anchor != null && explicitRequest && result.Value!.Outcome == \"started\"", view);
        Assert.Contains("support.TryEndAfterStartupAsync(() => CanReturn() && !GamingManager.Current.IsActive)", view);
        Assert.Contains("outcome is PlayniteReturnWatchOutcome.Returned or PlayniteReturnWatchOutcome.SettledNoReturn", view);
        int end = view.IndexOf("await support.EndAsync(retryUnconfirmedEarlyStop: confirmedConsoleExit)", StringComparison.Ordinal);
        int release = view.LastIndexOf("_playniteConsoleHandoffActive = false;", StringComparison.Ordinal);
        Assert.InRange(end, 0, release - 1);
    }

    [Theory]
    [InlineData("start", "StartAsync")]
    [InlineData("stop", "StopAsync")]
    public void Mutation_routes_report_their_own_results_not_the_runners_shared_latest(string route, string method)
    {
        string endpoints = ReadSource("src", "PaRuX.Server", "Orchestration", "Gaming", "SupportAppEndpoints.cs");
        string marker = $"app.MapPost(\"/api/v1/gaming/support-apps/{route}\"";
        int start = endpoints.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string body = endpoints[start..endpoints.IndexOf("}).RequireDesktopOwner()", start, StringComparison.Ordinal)];
        Assert.Contains($"var results = await runner.{method}(ct);", body);
        Assert.Contains("BuildStatus(store.Load(), runner, results)", body);
        Assert.DoesNotContain("BuildStatus(store.Load(), runner))", body);
        Assert.Contains("operationResults ?? runner.LastRun", endpoints);
        Assert.Contains("Results.Ok(BuildStatus(store.Load(), runner))).RequireDesktopOwner();", endpoints);
    }

    [Fact]
    public void Fullscreen_handoff_routes_start_and_stop_to_the_same_scoped_owner_operation()
    {
        string handoff = ReadSource("src", "PaRuX.App", "MainWindow.PlayniteStartup.cs");
        string startup = ReadSource("src", "PaRuX.App", "MainWindow.LogonStartup.cs");
        string client = ReadSource("src", "PaRuX.App", "Services", "SupportAppClient.cs");
        string routes = ReadSource("src", "PaRuX.Server", "Orchestration", "Gaming", "SupportAppEndpoints.cs");
        Assert.Contains("Guid supportSession = Guid.NewGuid();", handoff);
        Assert.Contains("() => StartConsoleSupportAppsAsync(supportSession)", handoff);
        Assert.Contains("() => StopConsoleSupportAppsAsync(supportSession)", handoff);
        Assert.Contains("Current.StartConsoleAsync(session, CancellationToken.None)", startup);
        Assert.Contains("Current.StopConsoleAsync(session, timeout.Token)", startup);
        foreach (string verb in new[] { "start", "stop" })
        {
            Assert.Contains($"""Base + "/console/{verb}", new ConsoleSupportAppRequest(session)""", client);
            string marker = "app.MapPost(" + (char)34 + $"/api/v1/gaming/support-apps/console/{verb}" + (char)34;
            int start = routes.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(start >= 0);
            int end = routes.IndexOf("}).RequireDesktopOwner()", start, StringComparison.Ordinal);
            Assert.True(end > start);
            string body = routes[start..end];
            Assert.Contains("request.SessionId == Guid.Empty", body);
            Assert.Contains("BuildStatus(store.Load(), runner, results)", body);
        }
    }

    private static string ReadSource(params string[] relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(new[] { root.FullName }.Concat(relative).ToArray()));
    }

    private static Task NoOp() => Task.CompletedTask;
    private static Task<bool> Confirmed() => Task.FromResult(true);
}
