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

    private static GoalResearchScheduleOverview Overview(GoalResearchScopeApproval approval,
        GoalResearchScheduleState? state) =>
        new(approval, state?.Enabled == true, state?.NextDueUtc, state?.ActiveRun is not null,
            state?.LastOutcome switch
            {
                GoalResearchRunOutcome.Completed => "collected",
                GoalResearchRunOutcome.Failed => "failed",
                GoalResearchRunOutcome.Interrupted => "interrupted",
                _ => null
            });

    private static GoalResearchScheduleDetails Details(GoalResearchScopeApproval approval, GoalResearchScheduleState? state)
    {
        var result = state?.LastCollection;
        return new(Overview(approval, state), result is null ? null : new(result.Run.RunId, result.SavedUtc, result.Result));
    }
}
