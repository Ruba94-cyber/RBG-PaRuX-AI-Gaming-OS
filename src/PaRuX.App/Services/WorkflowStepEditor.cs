using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class WorkflowStepEditor
{
    // The Core remains authoritative. Match its existing limits for inline feedback.
    internal const int MaximumSteps = 64;
    internal const int MaximumGoalCharacters = 16_000;

    internal static List<WorkflowStepTemplate> Copy(IEnumerable<WorkflowStepTemplate> source) =>
        source.Select(step => new WorkflowStepTemplate
        {
            Name = step.Name, Goal = step.Goal, Role = step.Role,
            DependsOnStepIndexes = new List<int>(step.DependsOnStepIndexes)
        }).ToList();

    // Remove only after the user has cleared the edges targeting this step.
    // Later indexes shift, but the dependencies still refer to the same steps.
    internal static bool TryRemove(List<WorkflowStepTemplate> steps, int index)
    {
        if (steps.Count <= 1 || index < 0 || index >= steps.Count ||
            steps.Any(step => step.DependsOnStepIndexes.Contains(index))) return false;
        steps.RemoveAt(index);
        foreach (WorkflowStepTemplate step in steps)
            for (int i = 0; i < step.DependsOnStepIndexes.Count; i++)
                if (step.DependsOnStepIndexes[i] > index)
                    step.DependsOnStepIndexes[i]--;
        return true;
    }

    internal static string? Validate(string? name, IReadOnlyList<WorkflowStepTemplate> steps, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (string.IsNullOrWhiteSpace(name)) return Text("Enter a workflow name.", "Inserisci il nome del workflow.");
        if (steps.Count is < 1 or > MaximumSteps)
            return Text("A workflow needs between 1 and 64 steps.", "Un workflow deve contenere da 1 a 64 passaggi.");
        for (int i = 0; i < steps.Count; i++)
        {
            string label = Text("Step ", "Passaggio ") + (i + 1) + ": ";
            if (string.IsNullOrWhiteSpace(steps[i].Goal))
                return label + Text("enter a goal.", "inserisci un obiettivo.");
            if (steps[i].Goal.Length > MaximumGoalCharacters)
                return label + Text("the goal exceeds 16,000 characters.", "l’obiettivo supera i 16.000 caratteri.");
            foreach (int dependency in steps[i].DependsOnStepIndexes)
                if (dependency < 0 || dependency >= i)
                    return label + Text("dependency ", "la dipendenza ") + ((long)dependency + 1)
                        + Text(" must point to an earlier step.", " deve indicare un passaggio precedente.");
        }
        return null;
    }
}
