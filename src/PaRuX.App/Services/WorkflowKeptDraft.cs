using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A bounded, in-memory editing snapshot only. It never contains or retries a submitted request.</summary>
internal sealed class WorkflowKeptDraft
{
    private const int MaximumCharacters = 128 * 1024;
    private const int MaximumSavedInputs = 1024;

    private readonly WorkflowDto? _previous;
    private readonly List<WorkflowStepTemplate> _steps;

    internal WorkflowQueueIdentity Core { get; }
    internal string Name { get; }
    internal string Description { get; }

    // The editor borrows a kept snapshot until a deliberate Keep, Discard,
    // or first Save dispatch. Only the exact slot shown to that visit may change.
    internal static bool ReplaceExactSlot<T>(ref T? slot, T? presented, T? replacement) where T : class =>
        ReferenceEquals(Interlocked.CompareExchange(ref slot, replacement, presented), presented);

    private WorkflowKeptDraft(WorkflowQueueIdentity core, WorkflowDto? previous, string name, string description,
        IReadOnlyList<WorkflowStepTemplate> steps)
    {
        Core = core;
        Name = name;
        Description = description;
        _steps = WorkflowStepEditor.Copy(steps);
        _previous = previous is null ? null : new WorkflowDto
        {
            Id = previous.Id, PreviousVersionId = previous.PreviousVersionId,
            Name = previous.Name, Description = previous.Description,
            VersionNumber = previous.VersionNumber, CreatedUtc = previous.CreatedUtc, UpdatedUtc = previous.UpdatedUtc,
            Steps = WorkflowStepEditor.Copy(previous.Steps)
        };
    }

    internal static WorkflowKeptDraft? Capture(WorkflowQueueIdentity core, WorkflowDto? previous, string name,
        string description, IReadOnlyList<WorkflowStepTemplate> steps)
    {
        // Unlike Save validation, a kept draft deliberately accepts incomplete,
        // invalid or whitespace-only text so that it can be corrected on return.
        if (!WithinBounds(name, description, steps)
            || previous is not null && (string.IsNullOrWhiteSpace(previous.Id)
                || !WithinBounds(previous.Name, previous.Description, previous.Steps)))
            return null;
        return new(core, previous, name, description, steps);
    }

    private static bool WithinBounds(string name, string? description, IReadOnlyList<WorkflowStepTemplate> steps)
    {
        if (name is null || steps is not { Count: > 0 and <= WorkflowStepEditor.MaximumSteps }) return false;
        long characters = (long)name.Length + (description?.Length ?? 0);
        int inputs = 0;
        foreach (WorkflowStepTemplate step in steps)
        {
            if (step?.DependsOnStepIndexes is null || step.Name is null || step.Goal is null
                || step.DependsOnStepIndexes.Count > MaximumSavedInputs - inputs) return false;
            inputs += step.DependsOnStepIndexes.Count;
            characters += (long)step.Name.Length + step.Goal.Length + (step.Role?.Length ?? 0);
            if (characters > MaximumCharacters) return false;
        }
        return true;
    }

    internal List<WorkflowStepTemplate> OpenSteps() => WorkflowStepEditor.Copy(_steps);

    internal bool TryResolve(WorkflowQueueIdentity? current, WorkflowAuthoringSnapshot? history, out WorkflowDto? previous)
    {
        previous = null;
        if (current != Core) return false;
        if (_previous is not { } saved) return true;
        if (history?.Core != Core || history.Rows.Any(row => row.PreviousVersionId == saved.Id)) return false;
        WorkflowDto[] matching = history.Rows.Where(row => row.Id == saved.Id).Take(2).ToArray();
        if (matching is not [var exact] || exact.PreviousVersionId != saved.PreviousVersionId || exact.Name != saved.Name
            || exact.Description != saved.Description || exact.VersionNumber != saved.VersionNumber
            || exact.CreatedUtc != saved.CreatedUtc || exact.UpdatedUtc != saved.UpdatedUtc
            || !SameSteps(exact.Steps, saved.Steps))
            return false;
        previous = exact;
        return true;
    }

    private static bool SameSteps(IReadOnlyList<WorkflowStepTemplate> actual, IReadOnlyList<WorkflowStepTemplate> saved)
    {
        if (actual is null || actual.Count != saved.Count) return false;
        for (int i = 0; i < saved.Count; i++)
        {
            var step = actual[i];
            var prior = saved[i];
            if (step?.DependsOnStepIndexes is null || step.Name != prior.Name || step.Goal != prior.Goal
                || step.Role != prior.Role || !step.DependsOnStepIndexes.SequenceEqual(prior.DependsOnStepIndexes))
                return false;
        }
        return true;
    }
}
