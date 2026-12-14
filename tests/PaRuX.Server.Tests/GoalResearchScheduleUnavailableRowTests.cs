using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchScheduleUnavailableRowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-schedule-unavailable-row-").FullName;
    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private GoalResearchScheduleStore Schedules => new(Approvals, Path.Combine(_root, "schedules"), TimeProvider.System);
    private string Approve(int interval) => Approvals.Approve(
        new(new("public design research", ["one.example.com"], 4), interval, true)).Revision;

    [Theory]
    [InlineData("")]
    [InlineData("{not a journal}")]
    public void One_unreadable_schedule_keeps_verified_rows_reviewable_without_claiming_its_state(string text)
    {
        string broken = Approve(60), enabled = Approve(120), unscheduled = Approve(180);
        string device = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(broken, device, default);
        Schedules.SetPhoneGrant(enabled, device, default);
        Schedules.SetEnabled(broken, true);
        Schedules.SetEnabled(enabled, true);
        string file = Path.Combine(_root, "schedules", broken + ".json");
        var priorBytes = File.ReadAllBytes(file);
        File.WriteAllText(file, text);

        var rows = GoalResearchScheduleView.List(Approvals, Schedules);
        Assert.Equal(3, rows.Count);
        var unavailable = Assert.Single(rows, row => row.Approval.Revision == broken);
        Assert.True(IsStateUnavailable(unavailable));
        Assert.False(unavailable.Enabled);
        Assert.False(unavailable.Running);
        Assert.Null(unavailable.NextDueUtc);
        Assert.Null(unavailable.LastCompletedCheckpoint);
        Assert.Null(unavailable.LastOutcome);
        Assert.True(Assert.Single(rows, row => row.Approval.Revision == enabled).Enabled);
        var inactive = Assert.Single(rows, row => row.Approval.Revision == unscheduled);
        Assert.False(IsStateUnavailable(inactive));
        Assert.False(inactive.Enabled);
        Assert.True(GoalResearchScheduleView.Read(Approvals, Schedules, enabled)!.Overview.Enabled);
        Assert.Throws<InvalidOperationException>(() => GoalResearchScheduleView.Read(Approvals, Schedules, broken));
        Assert.Throws<InvalidOperationException>(() => GoalResearchScheduleView.SetEnabled(Approvals, Schedules, broken, new(false, false)));
        var phone = Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, device, false));
        Assert.Equal(enabled, phone.Schedule.Approval.Revision);
        Assert.False(IsStateUnavailable(phone.Schedule));
        Assert.Equal(text, File.ReadAllText(file));

        File.WriteAllBytes(file, priorBytes);
        var recovered = Assert.Single(GoalResearchScheduleView.List(Approvals, Schedules), row => row.Approval.Revision == broken);
        Assert.False(IsStateUnavailable(recovered));
        Assert.True(recovered.Enabled);
    }

    [Fact]
    public void Invalid_approval_is_not_a_verified_unavailable_schedule_row()
    {
        string broken = Approve(60);
        Approve(120);
        File.WriteAllText(Path.Combine(_root, "approvals", broken + ".json"), "");
        Assert.Throws<InvalidOperationException>(() => GoalResearchScheduleView.List(Approvals, Schedules));
    }

    private static bool IsStateUnavailable(GoalResearchScheduleOverview row)
    {
        var wire = JsonSerializer.SerializeToElement(row);
        return wire.TryGetProperty("StateUnavailable", out var value) && value.GetBoolean();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
