using System;
using System.IO;

namespace PaRuX.Contracts;

/// <summary>Shared literal expansion used for Core queuing and local read-only review.</summary>
public static class WorkflowRunExpansion
{
    public const int MaximumGoalCharacters = 16_000;
    public const int MaximumInputCharacters = 64_000;

    public static string NormalizeInput(string? input)
    {
        input ??= string.Empty;
        if (input.Length > MaximumInputCharacters)
            throw new InvalidDataException($"Workflow input exceeds the {MaximumInputCharacters}-character limit.");
        return input;
    }

    public static string ExpandGoal(string goal, string input) => ExpandGoal(goal, input, out _);

    public static string ExpandGoal(string goal, string input, out int substitutions)
    {
        const string placeholder = "{{input}}";
        substitutions = 0;
        if (input.Length == 0) return goal;
        const int maxExpanded = MaximumGoalCharacters + MaximumInputCharacters;
        long expandedLength = goal.Length;
        for (int offset = 0; ;)
        {
            int next = goal.IndexOf(placeholder, offset, StringComparison.Ordinal);
            if (next < 0) break;
            substitutions++;
            expandedLength += input.Length - placeholder.Length;
            if (expandedLength > maxExpanded)
                throw new InvalidDataException("Expanded workflow step goal is too large to execute safely.");
            offset = next + placeholder.Length;
        }
        return goal.Replace(placeholder, input, StringComparison.Ordinal);
    }
}
