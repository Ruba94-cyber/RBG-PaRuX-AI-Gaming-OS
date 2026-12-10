using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchStopObservationPresenterTests
{
    private const string Revision = "reviewed-revision";
    private const string Unknown = "The outcome of this exact run could not be confirmed.";
    private static readonly Guid Run = new("731d9493-5046-42db-9bbb-5d22f70e4d14");
    private static readonly Guid OtherRun = new("4a41aea1-2577-40f9-83a8-f05c61034210");

    private static GoalResearchScheduleOverview Read(bool running, Guid? active = null, Guid? settled = null,
        bool stop = false, bool parked = false, string revision = Revision) =>
        new(new(revision, new("fixture", Array.Empty<string>(), 1), 60, default), true, null,
            running, "interrupted", active, stop, settled, WaitingToResume: parked);

    private static string Present(GoalResearchScheduleOverview? observed, bool italian = false) =>
        GoalResearchSavedCollectionPresenter.PresentStopObservation(Revision, Run, observed, italian);

    [Fact]
    public void Only_the_exact_current_active_claim_observes_Stop_and_parked_same_claim_is_not_terminal()
    {
        Assert.Equal("Stop is pending for this run.", Present(Read(true, active: Run, stop: true)));
        Assert.Equal("This run is still active; Stop is not confirmed.", Present(Read(true, active: Run)));
        Assert.Equal("This run is waiting to resume; Stop is not confirmed.", Present(Read(true, active: Run, parked: true)));
        Assert.Equal("Stop is pending for this run.", Present(Read(true, active: Run, stop: true, parked: true)));
        Assert.Equal(Unknown, Present(Read(true, active: OtherRun, stop: true)));
        Assert.Equal(Unknown, Present(Read(true, active: Run, stop: true, revision: "another-revision")));
    }

    [Fact]
    public void Exact_matching_terminal_observation_does_not_infer_causation()
    {
        Assert.Equal("This run has ended. The recorded state does not establish that Stop caused it.",
            Present(Read(false, settled: Run)));
        Assert.Contains("non dimostra", Present(Read(false, settled: Run), italian: true));
    }

    [Fact]
    public void Another_terminal_or_conflicting_activity_does_not_confirm_this_run()
    {
        Assert.Equal(Unknown, Present(null));
        Assert.Equal(Unknown, Present(Read(false, settled: OtherRun)));
        Assert.Equal(Unknown, Present(Read(true, active: OtherRun, settled: Run)));
        Assert.Equal(Unknown, Present(Read(true, active: Run, settled: Run)));
        Assert.Equal(Unknown, Present(Read(true, active: Run, settled: Run, stop: true, parked: true)));
        Assert.Equal(Unknown, Present(Read(false, settled: Run, stop: true)));
        Assert.Equal(Unknown, Present(Read(false, active: OtherRun, settled: Run)));
        Assert.Equal(Unknown, GoalResearchSavedCollectionPresenter.PresentStopObservation(Revision, Guid.Empty,
            Read(false, settled: Guid.Empty), false));
    }

    [Fact]
    public void Desktop_check_uses_only_the_existing_review_scoped_read_and_does_not_replay_stop()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int begin = view.IndexOf("checkRun.Click +=", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("stop.Click +=", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string check = view[begin..end];
        Assert.Contains("GetGoalResearchScheduleAsync(revision, deadline.Token)", check);
        Assert.Contains("revision, runId, observed.Overview", check);
        Assert.Contains("if (reviewOpen)", check);
        Assert.DoesNotContain("StopGoalResearchRunAsync", check);
        Assert.DoesNotContain("SetGoalResearchScheduleAsync", check);
        int afterStop = view.IndexOf("var action = await review.ShowAsync();", end, StringComparison.Ordinal);
        Assert.True(afterStop > end);
        Assert.DoesNotContain("review.Hide()", view[end..afterStop]);
        Assert.Contains("reviewLifetime.Cancel();", view[..begin]);
    }
}
