using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserOfflineLifetimeBindingTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Only_offline_admission_requires_positive_job_evidence(bool internetEnabled, bool observed, bool admitted)
    {
        Exception? error = Record.Exception(() => BrowserOfflineEgressPolicy.RequireLifetimeBinding(internetEnabled, observed));
        if (admitted) Assert.Null(error);
        else Assert.IsType<InvalidOperationException>(error);
    }

    [Fact]
    public void Offline_preflight_and_assignment_gate_precede_any_private_control_connection()
    {
        string browser = Read("BrowserDevToolsService.cs");
        int start = browser.IndexOf("_internetEnabledAtLaunch = internetEnabled;", StringComparison.Ordinal);
        int end = browser.IndexOf("_readerTask = ReadLoopAsync", start, StringComparison.Ordinal);
        var startup = browser[start..end];
        InOrder(startup, "if (!internetEnabled)", "ChildProcessJob.IsAvailable", "FindFreeLoopbackPort()",
            "BrowserOfflineEgressSink.Start()", "Process.Start(info)", "ChildProcessJob.Assign(_browser)",
            "BrowserOfflineEgressPolicy.RequireLifetimeBinding(internetEnabled, jobBound)",
            "ConnectedPeerAttestation.TryCaptureIdentity", "WaitForPageWebSocketAsync", "_socket.ConnectAsync");
        int stopStart = browser.IndexOf("private async Task StopBrowserAsync", StringComparison.Ordinal);
        int stopEnd = browser.IndexOf("public async ValueTask DisposeAsync", stopStart, StringComparison.Ordinal);
        InOrder(browser[stopStart..stopEnd], "FinishBrowserShutdownAsync(ct)", "_egressSink?.Dispose()");
        Assert.Contains("StopCoreAsync(cleanup.Token)", browser[end..]);
        Assert.Contains("IsAvailable => Handle != IntPtr.Zero", Read("ChildProcessJob.cs"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Only_a_requested_online_path_needs_a_fresh_positive_observation(bool online, bool current)
    {
        int reads = 0;
        var error = await Record.ExceptionAsync(() => BrowserOfflineEgressPolicy.RequireCurrentInternetOptInAsync(
            online, _ => { reads++; return Task.FromResult(current); }, default));
        Assert.Equal(online ? 1 : 0, reads);
        if (online && !current) Assert.IsType<InvalidOperationException>(error);
        else Assert.Null(error);
    }

    [Fact]
    public async Task An_online_intent_cannot_reuse_an_old_opt_in_after_a_lifecycle_wait()
    {
        bool enabled = true;
        bool requestedOnline = enabled;
        var permit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task AdmissionAsync()
        {
            await permit.Task;
            await BrowserOfflineEgressPolicy.RequireCurrentInternetOptInAsync(requestedOnline,
                _ => Task.FromResult(enabled), default);
        }
        Task pending = AdmissionAsync();
        enabled = false;
        permit.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
    }

    [Fact]
    public async Task An_unreadable_online_status_is_refused_without_raw_transport_details()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BrowserOfflineEgressPolicy.RequireCurrentInternetOptInAsync(true,
                _ => Task.FromException<bool>(new IOException("fixture-private-status")), default));
        Assert.DoesNotContain("fixture-private-status", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_online_lookup_that_ignores_its_deadline_does_not_authorize_late_success()
    {
        var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = BrowserOfflineEgressPolicy.RequireCurrentInternetOptInAsync(true, _ => reading.Task,
            default, TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAsync<InvalidOperationException>(() => decision.WaitAsync(TimeSpan.FromSeconds(2)));
        reading.SetResult(true);
        Assert.True(decision.IsFaulted);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_even_if_a_lookup_ignores_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task decision = BrowserOfflineEgressPolicy.RequireCurrentInternetOptInAsync(true, _ => reading.Task, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decision.WaitAsync(TimeSpan.FromSeconds(2)));
        reading.SetResult(true);
    }

    [Fact]
    public void Online_admission_checks_fresh_policy_before_reuse_launch_and_guard_publication()
    {
        string browser = Read("BrowserDevToolsService.cs");
        int start = browser.IndexOf("private async Task EnsureSessionAsync", StringComparison.Ordinal);
        int end = browser.IndexOf("\n        private ", start + "private ".Length, StringComparison.Ordinal);
        var lifecycle = browser[start..end];
        InOrder(lifecycle, "await _lifecycleGate.WaitAsync(ct)",
            "_onlineCoreAtLaunch == onlinePeer", "ReadInternetAtPeerAsync(scope.Peer, token)", "TryReadReviewedCoreIdentity() != scope.Peer",
            "if (CanReuseSession())", "cleanupOwned = true", "await RequireCurrentInternetOptInAsync()",
            "if (CanReuseSession()) return;", "TryReadReviewedCoreIdentity() != scope.Peer",
            "cleanupOwned = true", "await StopCoreAsync(ct)", "await RequireCurrentInternetOptInAsync()", "Process.Start(info)",
            "Fetch.enable", "await RequireCurrentInternetOptInAsync()", "if (!HasActiveGuardTransport())",
            "_fetchGuardReady = true;", "StartInternetSwitchWatch(onlinePeer)", "if (cleanupOwned)", "StopCoreAsync(cleanup.Token)");
    }

    [Fact]
    public void Navigation_existing_dns_guard_reader_and_watch_use_the_original_core_scope()
    {
        string browser = Read("BrowserDevToolsService.cs");
        int navigation = browser.IndexOf("public async Task<BrowserResult> NavigateAsync", StringComparison.Ordinal);
        int next = browser.IndexOf("public async Task<BrowserResult> GetDomAsync", navigation, StringComparison.Ordinal);
        InOrder(browser[navigation..next], "CaptureInternetScopeAsync(ct)",
            "TryReadReviewedCoreIdentity() != internet.Peer", "BrowserResolvedAddressPolicy.SystemResolver",
            "EnsureSessionAsync(internet, ct)", "Page.navigate", "RejectUnsafeCurrentPageAsync(internet, ct)");
        Assert.Contains("ReadLoopAsync(_socket, onlinePeer, _readerCts.Token)", browser);
        Assert.Contains("ResolvePausedRequestAsync(parameters.Clone(), onlinePeer, ct)", browser);
        Assert.Contains("await ReadInternetAtPeerAsync(onlinePeer, ct)", browser);
        Assert.Contains("TryReadReviewedCoreIdentity() != onlinePeer", browser);
        Assert.Contains("StartInternetSwitchWatch(WorkflowQueueIdentity onlinePeer)", browser);
        Assert.DoesNotContain("GetStatusIfRunningAsync", browser);
        Assert.DoesNotContain("GetStatusAsync", browser);
        Assert.DoesNotContain("EnsureRunningAsync", browser);
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", name);
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string candidate = Path.Combine(root.FullName, path);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        throw new InvalidOperationException("Missing source contract fixture.");
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int next = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(next >= 0, "Missing or out-of-order: " + snippet);
            position = next + snippet.Length;
        }
    }
}
