using System;
using System.IO;

namespace PaRuX.Contracts;

/// <summary>Shared literal expansion used for Core queuing and local read-only review.</summary>
public static class WorkflowRunExpansion
{
    public const string InputPlaceholder = "{{input}}";
    public const int MaximumGoalCharacters = 16_000;
    public const int MaximumInputCharacters = 64_000;

    public static string NormalizeInput(string? input)
    {
        input ??= string.Empty;
        if (input.Length > MaximumInputCharacters)
            throw new InvalidDataException($"Workflow input exceeds the {MaximumInputCharacters}-character limit.");
        return input;
    }

    /// <summary>Counts exact shared-input markers without supplying input or expanding a goal.</summary>
    public static int CountInputPlaceholders(string goal)
    {
        int count = 0;
        for (int offset = 0; ;)
        {
            int after = FindEndOfNextInputPlaceholder(goal, offset);
            if (after < 0) return count;
            count++;
            offset = after;
        }
    }

    private static int FindEndOfNextInputPlaceholder(string goal, int offset)
    {
        int start = goal.IndexOf(InputPlaceholder, offset, StringComparison.Ordinal);
        return start < 0 ? -1 : start + InputPlaceholder.Length;
    }

    public static string ExpandGoal(string goal, string input) => ExpandGoal(goal, input, out _);

    public static string ExpandGoal(string goal, string input, out int substitutions)
    {
        substitutions = 0;
        if (input.Length == 0) return goal;
        const int maxExpanded = MaximumGoalCharacters + MaximumInputCharacters;
        long expandedLength = goal.Length;
        for (int offset = 0; ;)
        {
            int after = FindEndOfNextInputPlaceholder(goal, offset);
            if (after < 0) break;
            substitutions++;
            expandedLength += input.Length - InputPlaceholder.Length;
            if (expandedLength > maxExpanded)
                throw new InvalidDataException("Expanded workflow step goal is too large to execute safely.");
            offset = after;
        }
        return goal.Replace(InputPlaceholder, input, StringComparison.Ordinal);
    }
}
