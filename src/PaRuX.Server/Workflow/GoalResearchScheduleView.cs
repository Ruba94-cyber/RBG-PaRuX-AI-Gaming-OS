using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

/// <summary>Owner-only projection; no collection text in the inventory itself.</summary>
internal static class GoalResearchScheduleView
{
    internal static IReadOnlyList<GoalResearchScheduleOverview> List(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules)
    {
        var items = new List<GoalResearchScheduleOverview>();
        foreach (var revision in approvals.ListRevisions())
            if (approvals.Read(revision) is { } approval)
                items.Add(Overview(approval, schedules.Read(revision)));
        return items.OrderByDescending(row => row.Approval.ApprovedUtc).ThenBy(row => row.Approval.Revision, StringComparer.Ordinal).ToArray();
    }

    internal static GoalResearchScheduleDetails? Read(GoalResearchApprovalStore approvals,
        GoalResearchScheduleStore schedules, string revision) =>
        approvals.Read(revision) is { } approval ? Details(approval, schedules.Read(revision)) : null;

    internal static GoalResearchScheduleDetails? SetEnabled(GoalResearchApprovalStore approvals,
        GoalResearchScheduleStore schedules, string revision, SetGoalResearchScheduleRequest? request)
    {
        if (request?.Enabled is not { } enabled || enabled && !request.ConfirmEnable)
            throw new InvalidGoalResearchRequestException("Review the exact saved revision before enabling its schedule.");
        return approvals.Read(revision) is { } approval ? Details(approval, schedules.SetEnabled(revision, enabled)) : null;
    }

    internal static IReadOnlyList<MobileGoalResearchOverview> ListForPhone(GoalResearchApprovalStore approvals,
        GoalResearchScheduleStore schedules, string deviceId, bool canChange) =>
        schedules.ListRevisions().Select(revision => ReadForPhone(approvals, schedules, revision, deviceId, canChange)?.Overview)
            .OfType<MobileGoalResearchOverview>().OrderByDescending(item => item.Schedule.Approval.ApprovedUtc)
            .ThenBy(item => item.Schedule.Approval.Revision, StringComparer.Ordinal).ToArray();

    internal static MobileGoalResearchDetails? ReadForPhone(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
        string revision, string deviceId, bool canChange) =>
        approvals.Read(revision) is { } approval && schedules.ReadForPhone(revision, deviceId) is { } state
            ? MobileDetails(approval, state, canChange) : null;

    internal static MobileGoalResearchDetails? SetEnabledFromPhone(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
        string revision, string deviceId, SetGoalResearchScheduleRequest? request, CancellationToken ct)
    {
        if (request?.Enabled is not { } enabled || enabled && !request.ConfirmEnable)
            throw new InvalidGoalResearchRequestException("Review the exact saved revision before enabling its schedule.");
        return approvals.Read(revision) is { } approval && schedules.SetEnabledFromPhone(revision, deviceId, enabled, ct) is { } state
            ? MobileDetails(approval, state, true) : null;
    }

    private static MobileGoalResearchDetails MobileDetails(GoalResearchScopeApproval approval,
        GoalResearchScheduleState state, bool canChange)
    {
        var details = Details(approval, state);
        return new(new(details.Overview, canChange), details.LastCollection);
    }

    private static GoalResearchScheduleOverview Overview(GoalResearchScopeApproval approval,
        GoalResearchScheduleState? state) =>
        new(approval, state?.Enabled == true, state?.NextDueUtc, state?.ActiveRun is not null,
            state?.LastOutcome switch
            {
                GoalResearchRunOutcome.Completed => "collected",
                GoalResearchRunOutcome.Failed => "failed",
                GoalResearchRunOutcome.Interrupted => "interrupted",
                _ => null
            }, state?.ActiveRun?.RunId, state?.StopRequestedRunId is not null, state?.LastSettledRun?.RunId);

    private static GoalResearchScheduleDetails Details(GoalResearchScopeApproval approval, GoalResearchScheduleState? state)
    {
        var result = state?.LastCollection;
        return new(Overview(approval, state), result is null ? null : new(result.Run.RunId, result.SavedUtc, result.Result));
    }
}
