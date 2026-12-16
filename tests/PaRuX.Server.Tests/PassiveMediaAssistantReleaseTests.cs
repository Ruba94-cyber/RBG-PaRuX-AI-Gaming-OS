using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PassiveMediaAssistantReleaseTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void Retained_root_requires_root_only_termination_and_observed_exit(
        bool terminationReported, bool observedExit, bool confirmed)
    {
        int stopCalls = 0, exitChecks = 0;
        bool result = PassiveMediaAssistantRelease.StopRetainedRoot(
            entireTree => { Assert.False(entireTree); stopCalls++; return terminationReported; },
            () => { exitChecks++; return observedExit; });
        Assert.Equal(confirmed, result);
        Assert.Equal(1, stopCalls);
        Assert.Equal(terminationReported ? 1 : 0, exitChecks);
    }

    [Fact]
    public void Passive_release_wires_only_the_still_bound_root_and_keeps_foreground_defaults()
    {
        string? source = null;
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.Server", "LocalAiProcessManager.cs");
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            source = File.ReadAllText(path);
            break;
        }
        Assert.NotNull(source);
        int start = source.IndexOf("private bool TryStopObservedAssistant(", StringComparison.Ordinal);
        int end = source.IndexOf("private static bool TryStopExactPrewarmedMedia(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string passive = source[start..end];
        int fence = passive.IndexOf("if (!canCommit()) return false;", StringComparison.Ordinal);
        int stop = passive.IndexOf("PassiveMediaAssistantRelease.StopRetainedRoot(", StringComparison.Ordinal);
        int observed = passive.IndexOf("if (!exited) return false;", StringComparison.Ordinal);
        int binding = passive.IndexOf("if (ReferenceEquals(launch, ReadTextLaunchBinding()))", StringComparison.Ordinal);
        int clean = passive.IndexOf("ClearStoppedTextRuntime();", StringComparison.Ordinal);
        Assert.True(fence >= 0 && fence < stop && stop < observed && observed < binding && binding < clean);
        Assert.Contains("entireTree => TryTerminate(process, TimeSpan.FromSeconds(15), entireTree)", passive);
        Assert.Contains("() => process.HasExited", passive);
        Assert.Contains("bool entireProcessTree = true", source);
        Assert.Contains("process.Kill(entireProcessTree);", source);
        Assert.Contains("if (!TryTerminate(lookup.Process, TimeSpan.FromSeconds(15))) return false;", source);
    }

    [Theory]
    [InlineData(true, true, true, 1, 1)]
    [InlineData(false, true, false, 0, 0)]
    [InlineData(true, false, false, 1, 0)]
    public async Task Idle_observation_cannot_retire_a_replaced_or_unverified_assistant(
        bool initiallyOwned, bool stillSame, bool result, int probes, int stops)
    {
        bool owned = initiallyOwned;
        int reads = 0, attempts = 0;
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> retirement = PassiveMediaAssistantRelease.TryStopAsync(
            () => owned, _ => { reads++; return probe.Task; }, canCommit => { if (!canCommit()) return false; attempts++; return true; }, default, default);
        owned = stillSame;
        probe.SetResult();
        Assert.Equal(result, await retirement);
        Assert.Equal(probes, reads);
        Assert.Equal(stops, attempts);
    }

    [Theory]
    [InlineData("Busy", true, false, "DeferredBusy", 0)]
    [InlineData("Busy", false, false, "Unconfirmed", 0)]
    [InlineData("Busy", true, true, "Unconfirmed", 0)]
    [InlineData("Unavailable", true, false, "Unconfirmed", 0)]
    [InlineData("Idle", true, false, "Unconfirmed", 1)]
    public async Task Only_a_current_busy_observation_defers_and_a_failed_stop_never_defers(
        string state, bool ownedAfter, bool expires, string expected, int expectedStops)
    {
        using var budget = new CancellationTokenSource();
        int stops = 0;
        bool current = true;
        var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(() => current, _ =>
        {
            current = ownedAfter;
            if (expires) budget.Cancel();
            return Task.FromResult(Enum.Parse<PassiveMediaAssistantRelease.Observation>(state));
        }, canCommit => { Assert.True(canCommit()); stops++; return false; }, default, budget.Token);
        Assert.Equal(expected, result.ToString());
        Assert.Equal(expectedStops, stops);
    }

    [Fact]
    public async Task Idle_answer_after_probe_budget_expires_does_not_authorize_stop()
    {
        using var budget = new CancellationTokenSource();
        int stops = 0;
        bool actual = await PassiveMediaAssistantRelease.TryStopAsync(() => true,
            _ => { budget.Cancel(); return Task.CompletedTask; }, canCommit => { if (!canCommit()) return false; stops++; return true; }, default, budget.Token);
        Assert.False(actual);
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task Idle_answer_does_not_swallow_caller_cancellation()
    {
        using var caller = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PassiveMediaAssistantRelease.TryStopAsync(
            () => true, _ => { caller.Cancel(); return Task.CompletedTask; },
            _ => throw new InvalidOperationException("Cancelled callers cannot initiate stop."), caller.Token, default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Caller_cancellation_during_an_ownership_observation_never_commits_stop(int cancelRead)
    {
        using var caller = new CancellationTokenSource();
        int reads = 0, probes = 0, stops = 0;
        bool StillOwned()
        {
            if (++reads == cancelRead) caller.Cancel();
            return true;
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PassiveMediaAssistantRelease.TryStopAsync(
            StillOwned,
            _ => { probes++; return Task.CompletedTask; },
            canCommit => { if (!canCommit()) return false; stops++; return true; },
            caller.Token, default));
        Assert.Equal(cancelRead, reads);
        Assert.Equal(cancelRead == 1 ? 0 : 1, probes);
        Assert.Equal(0, stops);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Probe_budget_expiry_during_an_ownership_observation_stays_unconfirmed(int expiryRead)
    {
        using var budget = new CancellationTokenSource();
        int reads = 0, probes = 0, stops = 0;
        bool StillOwned()
        {
            if (++reads == expiryRead) budget.Cancel();
            return true;
        }

        bool released = await PassiveMediaAssistantRelease.TryStopAsync(
            StillOwned,
            _ => { probes++; return Task.CompletedTask; },
            canCommit => { if (!canCommit()) return false; stops++; return true; },
            default, budget.Token);
        Assert.False(released);
        Assert.Equal(expiryRead, reads);
        Assert.Equal(expiryRead == 1 ? 0 : 1, probes);
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task Retained_handle_cannot_commit_after_it_observes_replacement_or_gaming()
    {
        int reads = 0, stops = 0;
        bool released = await PassiveMediaAssistantRelease.TryStopAsync(
            () => ++reads < 3, _ => Task.CompletedTask,
            canCommit => { if (!canCommit()) return false; stops++; return true; },
            default, default);
        Assert.False(released);
        Assert.Equal(3, reads);
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task An_independent_probe_cancellation_is_unconfirmed_not_shared_cancellation()
    {
        bool released = await PassiveMediaAssistantRelease.TryStopAsync(
            () => true, _ => Task.FromCanceled(new CancellationToken(canceled: true)),
            _ => throw new InvalidOperationException("An unconfirmed probe cannot start a stop."),
            default, default);
        Assert.False(released);
    }

    [Fact]
    public async Task Once_committed_the_exact_stop_keeps_its_observed_result()
    {
        using var caller = new CancellationTokenSource();
        using var budget = new CancellationTokenSource();
        bool released = await PassiveMediaAssistantRelease.TryStopAsync(
            () => true, _ => Task.CompletedTask,
            canCommit =>
            {
                if (!canCommit()) return false;
                caller.Cancel();
                budget.Cancel();
                return true; // Cancellation cannot retract a completed native action.
            },
            caller.Token, budget.Token);
        Assert.True(released);
    }
}
