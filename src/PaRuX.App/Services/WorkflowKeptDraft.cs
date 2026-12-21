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
    internal bool IsImportedTemplate { get; }
    internal RestorationReview? Restoration { get; }

    /// <summary>The exact reviewed head and source. This carries no save or run authority.</summary>
    internal sealed class RestorationReview
    {
        private readonly WorkflowDto _head;
        private readonly WorkflowDto _source;

        internal WorkflowQueueIdentity Core { get; }

        private RestorationReview(WorkflowQueueIdentity core, WorkflowDto head, WorkflowDto source)
        {
            Core = core;
            _head = CopyVersion(head);
            _source = CopyVersion(source);
        }

        internal static RestorationReview? Capture(WorkflowQueueIdentity? core, WorkflowAuthoringSnapshot? history,
            WorkflowDto head, WorkflowDto source) =>
            core is not null && history?.Core == core && history.Owns(head) && history.Owns(source)
                && WithinBounds(head.Name, head.Description, head.Steps)
                && WithinBounds(source.Name, source.Description, source.Steps)
                && WorkflowStepEditor.CanRestorePreviousSteps(history.Rows, head, source)
                    ? new(core, head, source) : null;

        internal bool Matches(WorkflowQueueIdentity? current, WorkflowAuthoringSnapshot? history, WorkflowDto? head) =>
            current == Core && history?.Core == Core && head is not null && SameVersion(head, _head)
            && HasUniqueId(history, head.Id) && HasUniqueId(history, _source.Id)
            && MatchPrevious(history, _source) is { } source
            && WorkflowStepEditor.CanRestorePreviousSteps(history.Rows, head, source);
    }

    // The editor borrows a kept snapshot until a deliberate Keep, Discard,
    // or first Save dispatch. Only the exact slot shown to that visit may change.
    internal static bool ReplaceExactSlot<T>(ref T? slot, T? presented, T? replacement) where T : class =>
        ReferenceEquals(Interlocked.CompareExchange(ref slot, replacement, presented), presented);

    private WorkflowKeptDraft(WorkflowQueueIdentity core, WorkflowDto? previous, string name, string description,
        IReadOnlyList<WorkflowStepTemplate> steps, bool importedTemplate = false, RestorationReview? restoration = null)
    {
        Core = core;
        IsImportedTemplate = importedTemplate;
        Restoration = restoration;
        Name = name;
        Description = description;
        _steps = WorkflowStepEditor.Copy(steps);
        _previous = previous is null ? null : CopyVersion(previous);
    }

    private static WorkflowDto CopyVersion(WorkflowDto version) => new()
    {
        Id = version.Id, PreviousVersionId = version.PreviousVersionId,
        Name = version.Name, Description = version.Description,
        VersionNumber = version.VersionNumber, CreatedUtc = version.CreatedUtc, UpdatedUtc = version.UpdatedUtc,
        Steps = WorkflowStepEditor.Copy(version.Steps)
    };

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

    internal static WorkflowKeptDraft? CaptureImportedTemplate(WorkflowQueueIdentity core, string name,
        string description, IReadOnlyList<WorkflowStepTemplate> steps) =>
        WithinBounds(name, description, steps)
            ? new(core, previous: null, name, description, steps, importedTemplate: true)
            : null;

    internal static WorkflowKeptDraft? CaptureRestored(RestorationReview restoration, WorkflowQueueIdentity? current,
        WorkflowAuthoringSnapshot? history, WorkflowDto? head, string name, string description, IReadOnlyList<WorkflowStepTemplate> steps) =>
        head is not null && WithinBounds(name, description, steps) && restoration.Matches(current, history, head)
            ? new(restoration.Core, head, name, description, steps, restoration: restoration) : null;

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
        // An aliased predecessor or duplicate history ID is not a unique current
        // basis. Keep the local draft intact without reopening the old revision.
        if (history?.Core != Core || !HasUniqueId(history, saved.Id)
            || history.Rows.Any(row => string.Equals(row.PreviousVersionId, saved.Id, StringComparison.OrdinalIgnoreCase)))
            return false;
        var exact = MatchPrevious(history, saved);
        if (exact is null || Restoration is { } restoration && !restoration.Matches(current, history, exact))
            return false;
        previous = exact;
        return true;
    }

    /// <summary>Detach unsent edits only from a proved superseded basis. This
    /// makes a new in-memory draft, never a request, revision or restored run.</summary>
    internal WorkflowKeptDraft? DetachSuperseded(WorkflowQueueIdentity? current, WorkflowAuthoringSnapshot? history,
        out WorkflowDto? exactSuccessor)
    {
        exactSuccessor = null;
        if (Restoration is not null || current != Core || history?.Core != Core || _previous is not { } saved
            || !CanonicalId(saved.Id) || saved.VersionNumber is < 1 or int.MaxValue
            || MatchPrevious(history, saved) is null || !HasUniqueId(history, saved.Id))
            return null;

        var successors = history.Rows.Where(row =>
            string.Equals(row.PreviousVersionId, saved.Id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (successors is not [var successor] || successor.PreviousVersionId != saved.Id
            || !CanonicalId(successor.Id) || successor.Id == saved.Id || !HasUniqueId(history, successor.Id)
            || successor.VersionNumber != saved.VersionNumber + 1
            || successor.Steps is not { } successorSteps || !WorkflowStepEditor.HasBoundedSavedSteps(successorSteps))
            return null;

        exactSuccessor = CopyVersion(successor);
        return new(Core, previous: null, Name, Description, _steps);
    }

    private static bool CanonicalId(string id) =>
        Guid.TryParseExact(id, "N", out Guid parsed) && parsed != Guid.Empty && id == parsed.ToString("N");

    private static bool HasUniqueId(WorkflowAuthoringSnapshot history, string id) =>
        history.Rows.Count(row => string.Equals(row.Id, id, StringComparison.OrdinalIgnoreCase)) == 1;

    private static WorkflowDto? MatchPrevious(WorkflowAuthoringSnapshot history, WorkflowDto saved)
    {
        WorkflowDto[] matching = history.Rows.Where(row => row.Id == saved.Id).Take(2).ToArray();
        return matching is [var exact] && SameVersion(exact, saved) ? exact : null;
    }

    internal static bool SameVersion(WorkflowDto? current, WorkflowDto? reviewed) =>
        current is not null && reviewed is not null && current.Id == reviewed.Id
        && current.PreviousVersionId == reviewed.PreviousVersionId && current.Name == reviewed.Name
        && current.Description == reviewed.Description && current.VersionNumber == reviewed.VersionNumber
        && current.CreatedUtc == reviewed.CreatedUtc && current.UpdatedUtc == reviewed.UpdatedUtc
        && SameSteps(current.Steps, reviewed.Steps);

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
