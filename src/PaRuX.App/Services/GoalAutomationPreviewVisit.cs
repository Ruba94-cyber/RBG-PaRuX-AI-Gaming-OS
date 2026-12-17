using System;

namespace PaRuX.Services;

/// <summary>Retires the local goal preview when its workspace visit ends or is replaced.</summary>
internal sealed class GoalAutomationPreviewVisit
{
    internal sealed record Ticket(object Root);

    private Ticket? _current;

    internal Ticket Begin(object root) => _current = new(root);

    internal void Retire() => _current = null;

    internal bool Owns(Ticket ticket, object? root, bool visibleAndLoaded) =>
        visibleAndLoaded && ReferenceEquals(_current, ticket) && ReferenceEquals(ticket.Root, root);
}
