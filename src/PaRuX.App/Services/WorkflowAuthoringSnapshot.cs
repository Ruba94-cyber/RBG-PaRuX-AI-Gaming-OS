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
