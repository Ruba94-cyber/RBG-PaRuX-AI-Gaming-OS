using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchExactRunWatchTests
{
    private static readonly Guid Run = new("731d9493-5046-42db-9bbb-5d22f70e4d14");
    private static readonly Guid Other = new("4a41aea1-2577-40f9-83a8-f05c61034210");
    private static readonly GoalResearchScopeApproval Approval = new("fixture-revision",
        new("synthetic research goal", ["docs.example"], 2), 60, DateTimeOffset.UnixEpoch);

    private static GoalResearchScheduleDetails Active(bool parked = false, bool stop = false) =>
        new(new(Approval, true, null, true, null, Run, StopRequested: stop, WaitingToResume: parked), null);

    [Fact]
    public async Task Watch_reports_parked_then_active_then_exact_end_without_adopting_another_run()
    {
        GoalResearchScheduleDetails ended = new(new(Approval, true, null, false, "interrupted", LastSettledRunId: Run), null);
        GoalResearchScheduleDetails[] fixtures = [Active(parked: true), Active(), Active(stop: true), ended];
        int reads = 0, waits = 0;
        var observed = new List<GoalResearchScheduleDetails?>();
        await GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(Approval, Run, follow: true,
            _ => Task.FromResult<GoalResearchScheduleDetails?>(fixtures[reads++]),
            item => { observed.Add(item); return true; }, () => true,
            _ => { waits++; return Task.CompletedTask; }, default);
        Assert.Equal(fixtures, observed);
        Assert.Equal(4, reads);
        Assert.Equal(3, waits);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 1)]
    public async Task Active_or_waiting_never_exceeds_the_explicit_bound(bool follow, int expected)
    {
        int reads = 0, waits = 0, publications = 0;
        await GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(Approval, Run, follow,
            _ => { reads++; return Task.FromResult<GoalResearchScheduleDetails?>(Active(parked: true)); },
            _ => { publications++; return true; }, () => true,
            _ => { waits++; return Task.CompletedTask; }, default);
        Assert.Equal(expected, reads);
        Assert.Equal(expected, publications);
        Assert.Equal(expected - 1, waits);
        Assert.Equal(TimeSpan.FromSeconds(3), GoalResearchSavedCollectionPresenter.WatchCadence);
        Assert.Equal(TimeSpan.FromSeconds(20), GoalResearchSavedCollectionPresenter.WatchBudget);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("different-run")]
    [InlineData("changed-revision")]
    [InlineData("same-revision-different-scope")]
    [InlineData("same-revision-different-approval-time")]
    public async Task An_unconfirmed_or_replaced_run_never_starts_another_read(string change)
    {
        var active = Active();
        GoalResearchScheduleDetails? returned = change switch
        {
            "unavailable" => null,
            "different-run" => active with { Overview = active.Overview with { ActiveRunId = Other } },
            "changed-revision" => active with { Overview = active.Overview with { Approval = Approval with { Revision = "new" } } },
            "same-revision-different-scope" => active with { Overview = active.Overview with
                { Approval = Approval with { Scope = Approval.Scope with { ApprovedHosts = ["other.example"] } } } },
            _ => active with { Overview = active.Overview with { Approval = Approval with { ApprovedUtc = Approval.ApprovedUtc.AddMinutes(1) } } },
        };
        int reads = 0;
        var observed = new List<GoalResearchScheduleDetails?>();
        await GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(Approval, Run, follow: true,
            _ => { reads++; return Task.FromResult(returned); },
            item => { observed.Add(item); return true; }, () => true,
            _ => throw new InvalidOperationException("The status read is no longer exact."), default);
        Assert.Equal(1, reads);
        if (change == "different-run")
        {
            // The caller can still render the original run's exact historical receipt if supplied.
            Assert.Same(returned, Assert.Single(observed));
            Assert.False(GoalResearchSavedCollectionPresenter.MayRequestStop(Approval.Revision, Run, returned!.Overview));
        }
        else Assert.Null(Assert.Single(observed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retirement_while_awaiting_a_response_suppresses_late_publication_and_the_next_read(bool cancel)
    {
        using var lifetime = new CancellationTokenSource();
        var pending = new TaskCompletionSource<GoalResearchScheduleDetails?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool owns = true;
        int reads = 0;
        Task watching = GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(Approval, Run, follow: true,
            _ => { reads++; return pending.Task; },
            _ => throw new InvalidOperationException("The obsolete read cannot publish."), () => owns,
            _ => throw new InvalidOperationException("The obsolete watch cannot repeat."), lifetime.Token);
        Assert.Equal(1, reads);
        if (cancel) await lifetime.CancelAsync();
        else owns = false;
        pending.SetResult(Active());
        await watching;
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Retirement_during_the_cadence_does_not_send_another_read()
    {
        using var lifetime = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, publications = 0;
        Task watching = GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(Approval, Run, follow: true,
            _ => { reads++; return Task.FromResult<GoalResearchScheduleDetails?>(Active()); },
            _ => { publications++; return true; }, () => true,
            ct => { entered.SetResult(); return Task.Delay(Timeout.InfiniteTimeSpan, ct); }, lifetime.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lifetime.CancelAsync();
        await watching;
        Assert.Equal(1, reads);
        Assert.Equal(1, publications);
    }
    [Theory]
    [InlineData("state-unavailable")]
    [InlineData("active")]
    [InlineData("dangling-active-id")]
    [InlineData("parked")]
    [InlineData("stop-pending")]
    [InlineData("legacy")]
    [InlineData("empty-id")]
    [InlineData("unknown-outcome")]
    [InlineData("other-revision")]
    [InlineData("changed-scope")]
    [InlineData("changed-approval-time")]
    public void Reopened_run_requires_an_exact_current_terminal_receipt(string contradiction)
    {
        var overview = new GoalResearchScheduleOverview(Approval, false, null, false,
            "interrupted", LastSettledRunId: Run);
        overview = contradiction switch
        {
            "state-unavailable" => overview with { StateUnavailable = true },
            "active" => overview with { Running = true, ActiveRunId = Other },
            "dangling-active-id" => overview with { ActiveRunId = Other },
            "parked" => overview with { WaitingToResume = true },
            "stop-pending" => overview with { StopRequested = true },
            "legacy" => overview with { LastSettledRunId = null },
            "empty-id" => overview with { LastSettledRunId = Guid.Empty },
            "unknown-outcome" => overview with { LastOutcome = "other" },
            "other-revision" => overview with { Approval = Approval with { Revision = "other" } },
            "changed-scope" => overview with { Approval = Approval with { Scope = Approval.Scope with { ApprovedHosts = ["other.example"] } } },
            _ => overview with { Approval = Approval with { ApprovedUtc = Approval.ApprovedUtc.AddMinutes(1) } }
        };
        Assert.Null(GoalResearchSavedCollectionPresenter.PresentSettledOpening(Approval, new(overview, null), true));
    }

    [Fact]
    public void Reopened_receipt_uses_the_existing_reviewed_details_before_live_run_controls()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int selected = view.IndexOf("var selectedApproval = entries[list.SelectedIndex].Approval;", StringComparison.Ordinal);
        Assert.True(selected >= 0);
        int details = view.IndexOf("GetGoalResearchScheduleReviewedAsync(reviewPeer, revision, deadline.Token)", selected, StringComparison.Ordinal);
        int visit = view.IndexOf("if (!IsCurrentVisit()) return;", details, StringComparison.Ordinal);
        int peer = view.IndexOf("PaRuXServerController.TryReadReviewedCoreIdentity() != reviewPeer", visit, StringComparison.Ordinal);
        int approval = view.IndexOf("MatchesReviewedApproval(selectedApproval, details.Overview)", peer, StringComparison.Ordinal);
        int settled = view.IndexOf("PresentSettledOpening(", approval, StringComparison.Ordinal);
        int render = view.IndexOf("RenderExactRunResult(settled.Result, bringIntoView: false);", settled, StringComparison.Ordinal);
        int separated = view.IndexOf("previousCollection.RunId != settledOpening?.RunId", render, StringComparison.Ordinal);
        int review = view.IndexOf("var review = new ContentDialog", separated, StringComparison.Ordinal);
        Assert.True(details > selected && visit > details && peer > visit && approval > peer
            && settled > approval && render > settled && separated > render && review > separated);
        string exactPath = view[visit..review];
        Assert.DoesNotContain("await ", exactPath);
        Assert.DoesNotContain("StopGoalResearchRunReviewedAsync", exactPath);
        Assert.DoesNotContain("SetGoalResearchScheduleReviewedAsync", exactPath);
        Assert.Contains("Earlier saved evidence, not the result of the run above.", exactPath);
    }
}
