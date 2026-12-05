using Microsoft.Extensions.Logging.Abstractions;
using PaRuX.Contracts;
using PaRuX.Server.Automation;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchHostedServiceTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _root = Directory.CreateTempSubdirectory("parux-goal-tick-").FullName;
    private readonly Clock _clock = new();
    private readonly CancellationTokenSource _gaming = new();
    private readonly CancellationTokenSource _internet = new();
    private readonly AutomationPauseSignal _pause = new();
    private bool _available = true;

    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private GoalResearchScheduleStore Schedules => new(Approvals, Path.Combine(_root, "schedules"), _clock);
    private string Approve(bool activate, string query = "public design research")
    {
        var revision = Approvals.Approve(new(new(query, ["one.example.com"], 4), 60, true)).Revision;
        if (activate) Schedules.SetEnabled(revision, true);
        return revision;
    }

    private GoalResearchHostedService Host(Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>>? read = null, TimeSpan? timeout = null)
        => new(Schedules, () => _available && !_pause.IsPaused, () => (_gaming.Token, _internet.Token, _pause.Token),
            search, read ?? Page, _clock, timeout ?? TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance);

    private Task<GoalResearchPage> Page(GoalResearchPageRequest request, CancellationToken _) =>
        Task.FromResult(new GoalResearchPage(request.Url, "Source", "Bounded observation", false, _clock.Now));

    private static List<WebSearchResult> Leads() =>
        [new() { Url = "https://other.example.com/outside" }, new() { Url = "https://one.example.com/article" }];

    [Fact]
    public async Task Tick_uses_only_exact_enabled_scope_and_saves_observed_page_to_its_claim()
    {
        string enabled = Approve(true), disabled = Approve(false, "not enabled");
        var queries = new List<string>();
        var pages = new List<string>();
        using var host = Host((query, _, _) => { queries.Add(query); return Task.FromResult(Leads()); },
            (request, ct) => { pages.Add(request.Url); return Page(request, ct); });
        await host.TickAsync(default);
        Assert.Empty(queries);
        _clock.Now = _clock.Now.AddHours(1);
        await host.TickAsync(default);
        await host.TickAsync(default);
        Assert.Equal("public design research site:one.example.com", Assert.Single(queries));
        Assert.Equal("https://one.example.com/article", Assert.Single(pages));
        Assert.Null(Schedules.Read(disabled));
        var state = Schedules.Read(enabled)!;
        Assert.Equal(GoalResearchRunOutcome.Completed, state.LastOutcome);
        Assert.Equal(state.LastSettledRun, state.LastCollection!.Run);
        Assert.Equal("Bounded observation", Assert.Single(state.LastCollection.Result.Pages).Excerpt);
    }

    [Theory]
    [InlineData("gaming")]
    [InlineData("internet")]
    [InlineData("unavailable")]
    [InlineData("stop")]
    public async Task A_closed_gate_leaves_the_due_slot_unclaimed(string closed)
    {
        var revision = Approve(true);
        var due = _clock.Now = _clock.Now.AddHours(1);
        if (closed == "gaming") _gaming.Cancel();
        if (closed == "internet") _internet.Cancel();
        if (closed == "unavailable") _available = false;
        if (closed == "stop") _pause.IsPaused = true;
        using var host = Host((_, _, _) => throw new Exception("Research must not start."));
        await host.TickAsync(default);
        Assert.Equal(due, Schedules.Read(revision)!.NextDueUtc);
        Assert.Null(Schedules.Read(revision)!.LastOutcome);
    }

    [Theory]
    [InlineData("gaming")]
    [InlineData("internet")]
    [InlineData("stop-and-resume")]
    [InlineData("late-content")]
    public async Task Inflight_shutdown_never_creates_a_successful_receipt(string signal)
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host((_, _, _) => Task.FromResult(Leads()), async (request, ct) =>
        {
            entered.SetResult();
            if (signal == "late-content") await release.Task;
            else await Task.Delay(Timeout.Infinite, ct);
            return await Page(request, ct);
        });
        var ticking = host.TickAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (signal == "gaming") _gaming.Cancel();
        if (signal is "internet" or "late-content") _internet.Cancel();
        if (signal == "stop-and-resume") { _pause.IsPaused = true; _pause.IsPaused = false; }
        release.SetResult();
        await ticking.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(Schedules.Read(revision)!.LastCollection);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);
    }

    [Fact]
    public async Task An_empty_search_is_honest_and_only_one_due_scope_runs_per_tick()
    {
        string a = Approve(true), b = Approve(true, "second topic");
        _clock.Now = _clock.Now.AddHours(1);
        int searchCount = 0;
        using var host = Host((_, _, _) => { searchCount++; return Task.FromResult(new List<WebSearchResult>()); });
        await host.TickAsync(default);
        Assert.Equal(1, searchCount);
        await host.TickAsync(default);
        Assert.Equal(2, searchCount);
        foreach (var revision in new[] { a, b })
        {
            var state = Schedules.Read(revision)!;
            Assert.Equal(GoalResearchRunOutcome.Failed, state.LastOutcome);
            Assert.Empty(state.LastCollection!.Result.Pages);
        }
    }

    [Fact]
    public async Task A_gaming_marker_observed_between_requests_is_latched()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var host = Host((_, _, _) =>
        {
            _available = false;
            return Task.FromResult(Leads());
        }, (_, _) => throw new Exception("The marker must prevent reading."));
        await host.TickAsync(default);
        Assert.Null(Schedules.Read(revision)!.LastCollection);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);
    }

    [Fact]
    public async Task The_tick_deadline_cancels_the_collection_without_success()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var host = Host(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Leads();
        }, timeout: TimeSpan.FromMilliseconds(50));
        await host.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);
        Assert.Null(Schedules.Read(revision)!.LastCollection);
    }

    [Fact]
    public async Task Exact_run_stop_cancels_an_inflight_read_without_pausing_future_runs()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host((_, _, _) => Task.FromResult(Leads()), async (request, ct) =>
        {
            reading.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return await Page(request, ct);
        });
        var ticking = host.TickAsync(default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var active = Schedules.Read(revision)!.ActiveRun!;
        Assert.False(Schedules.RequestRunStop(revision, Guid.NewGuid(), null, default));
        Assert.False(ticking.IsCompleted);
        Assert.True(Schedules.RequestRunStop(revision, active.RunId, null, default));
        await ticking.WaitAsync(TimeSpan.FromSeconds(5));
        var settled = Schedules.Read(revision)!;
        Assert.True(settled.Enabled);
        Assert.Equal(_clock.Now.AddHours(1), settled.NextDueUtc);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
        Assert.Equal(active, settled.LastSettledRun);
        Assert.Null(settled.LastCollection);
        Assert.Null(settled.StopRequestedRunId);
    }

    public void Dispose()
    {
        _gaming.Dispose();
        _internet.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
