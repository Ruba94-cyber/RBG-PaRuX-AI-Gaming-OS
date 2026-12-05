using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration;

/// <summary>Local ranking input only. The admitted worker role still determines capability;
/// goal words never reroute a text worker to media or confer tool or provider permissions.</summary>
internal static class AgentStepRouteRequest
{
    internal const int MaximumGoalSignalCharacters = 4096;

    internal static RouteRequest Create(string workerRole, string? goal)
    {
        if (goal is { Length: > MaximumGoalSignalCharacters })
        {
            int length = MaximumGoalSignalCharacters;
            if (char.IsHighSurrogate(goal[length - 1])) length--;
            goal = goal[..length];
        }

        return new RouteRequest
        {
            TaskType = workerRole,
            Mode = RouteMode.Auto,
            PromptText = string.IsNullOrWhiteSpace(goal) ? null : goal,
        };
    }
}
