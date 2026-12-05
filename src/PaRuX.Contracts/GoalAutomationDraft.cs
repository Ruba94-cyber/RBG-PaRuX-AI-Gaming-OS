namespace PaRuX.Contracts;

/// <summary>A display-only, local draft. This is not a task, permission grant, or executable workflow.</summary>
public sealed record GoalAutomationDraft(string Goal, bool WantsPublicResearch, IReadOnlyList<GoalAutomationDraftStep> Steps)
{
    public const int MaximumGoalCharacters = 2000;

    public static GoalAutomationDraft Create(string? goal, bool wantsPublicResearch)
    {
        if (goal is null || goal.Length > MaximumGoalCharacters)
            throw new ArgumentException("Enter a non-empty goal within the length limit.", nameof(goal));
        string bounded = goal.Trim();
        if (bounded.Length == 0 || bounded.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new ArgumentException("Enter a non-empty goal without unsupported control characters.", nameof(goal));

        // Use the preference only to describe the input step. Neither the goal
        // text nor this choice authorizes network reads, writes or scheduling.
        GoalAutomationDraftStep[] steps =
        [
            new(wantsPublicResearch ? GoalAutomationDraftStage.CollectPublicSources : GoalAutomationDraftStage.AcceptSuppliedMaterial,
                GoalAutomationLocalModel.None, []),
            new(GoalAutomationDraftStage.OrganizeEvidence, GoalAutomationLocalModel.None, [0]),
            new(GoalAutomationDraftStage.AnalyzeEvidence, GoalAutomationLocalModel.Auto, [1]),
            new(GoalAutomationDraftStage.PrepareDeliverable, GoalAutomationLocalModel.Auto, [2])
        ];
        return new GoalAutomationDraft(bounded, wantsPublicResearch, steps);
    }
}

public enum GoalAutomationDraftStage
{
    CollectPublicSources,
    AcceptSuppliedMaterial,
    OrganizeEvidence,
    AnalyzeEvidence,
    PrepareDeliverable
}

public enum GoalAutomationLocalModel { None, Auto }

public sealed record GoalAutomationDraftStep(
    GoalAutomationDraftStage Stage, GoalAutomationLocalModel Model, IReadOnlyList<int> DependsOn);
