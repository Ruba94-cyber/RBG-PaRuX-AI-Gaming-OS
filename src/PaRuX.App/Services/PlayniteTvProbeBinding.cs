using System;
using System.Threading;

namespace PaRuX.Services;

/// <summary>One nonrenewable TV observation scope. Only the exact watcher and ticket may carry its selection.</summary>
internal sealed class PlayniteTvProbeBinding(object watcher, CancellationTokenSource ticket, string normalizedSelection)
{
    internal bool IsCurrent(object? currentWatcher, CancellationTokenSource? currentTicket,
        string? armedSelection, string? liveSelection) =>
        ReferenceEquals(watcher, currentWatcher) && ReferenceEquals(ticket, currentTicket)
        && !ticket.IsCancellationRequested
        && string.Equals(normalizedSelection, armedSelection, StringComparison.Ordinal)
        && string.Equals(normalizedSelection, liveSelection, StringComparison.Ordinal);
}
