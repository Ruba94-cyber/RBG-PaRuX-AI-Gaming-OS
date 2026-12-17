using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Atomically publishes the exact displayed history rows with the Core that attested them.</summary>
internal sealed class WorkflowAuthoringSnapshot
{
    internal WorkflowQueueIdentity Core { get; }
    internal IReadOnlyList<WorkflowDto> Rows { get; }

    internal WorkflowAuthoringSnapshot(WorkflowQueueIdentity core, IReadOnlyList<WorkflowDto> rows)
    {
        WorkflowDto[] observed = rows.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (observed.Any(row => row is null || string.IsNullOrWhiteSpace(row.Id) || !ids.Add(row.Id)))
            throw new InvalidDataException("The workflow history did not identify distinct displayed rows.");
        Core = core;
        Rows = Array.AsReadOnly(observed);
    }

    internal bool Owns(WorkflowDto? row) => row is null || Rows.Any(current => ReferenceEquals(current, row));

    internal static bool MatchesBootstrap(WorkflowQueueIdentity? core, ServerBootstrap bootstrap) =>
        core is not null && Uri.TryCreate(bootstrap.Endpoint, UriKind.Absolute, out Uri? endpoint)
        && core.Endpoint == endpoint && core.ProcessId == bootstrap.ProcessId
        && core.BootstrapUtcTicks == bootstrap.StartedUtc.Ticks
        && string.Equals(core.OwnerToken, bootstrap.Token, StringComparison.Ordinal);
}

/// <summary>Exact displayed immutable version for a single ordinary Tools
/// run review. The editor input is frozen only on the existing explicit approval.</summary>
internal sealed class WorkflowToolsRunReview
{
    private readonly WorkflowAuthoringSnapshot _history;
    private readonly WorkflowDto _row;
    private readonly List<WorkflowStepTemplate> _steps;
    private readonly int _version;
    private readonly string _id;
    internal string Name { get; }
    internal int Version => _version;
    internal int StepCount => _steps.Count;

    private WorkflowToolsRunReview(WorkflowAuthoringSnapshot history, WorkflowDto row)
    {
        _history = history;
        _row = row;
        _id = row.Id;
        _version = row.VersionNumber;
        Name = row.Name;
        _steps = WorkflowStepEditor.Copy(row.Steps);
    }

    internal static WorkflowToolsRunReview? Capture(WorkflowAuthoringSnapshot history, WorkflowDto row,
        WorkflowQueueIdentity? currentCore)
    {
        if (currentCore != history.Core || !history.Owns(row) || string.IsNullOrWhiteSpace(row.Name) || row.VersionNumber < 1
            || !Guid.TryParseExact(row.Id, "N", out Guid id) || id == Guid.Empty || row.Id != id.ToString("N")
            || history.Rows.Count(entry => string.Equals(entry.Id, row.Id, StringComparison.OrdinalIgnoreCase)) != 1
            || row.Steps is null || !WorkflowStepEditor.HasBoundedSavedSteps(row.Steps, allowLegacyRunDuplicates: true))
            return null;
        return new(history, row);
    }

    internal bool IsCurrent(WorkflowAuthoringSnapshot? history, WorkflowQueueIdentity? currentCore) =>
        ReferenceEquals(history, _history) && currentCore == _history.Core && _history.Owns(_row)
        && _row.Id == _id && _row.VersionNumber == _version && _row.Name == Name
        && _row.Steps is { } current && current.Count == _steps.Count
        && current.Zip(_steps, (actual, saved) => actual is not null && actual.Name == saved.Name
            && actual.Goal == saved.Goal && actual.Role == saved.Role && actual.DependsOnStepIndexes is { } dependencies
            && dependencies.SequenceEqual(saved.DependsOnStepIndexes)).All(equal => equal);

    internal WorkflowLegacyQueueReview? FreezeInput(string input) =>
        WorkflowLegacyQueueReview.Capture(_history.Core, _id, input, StepCount);
}
