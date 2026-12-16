using System;

namespace PaRuX.Shell;

/// <summary>UI-thread state. A private visit owns no Quick Chat input, output or completion.</summary>
internal sealed class QuickChatVisitState
{
    internal sealed record Visit(object Owner, string OwnerId, long Revision, bool Incognito)
    {
        internal bool IsSame(Visit other) => ReferenceEquals(Owner, other.Owner)
            && string.Equals(OwnerId, other.OwnerId, StringComparison.Ordinal)
            && Revision == other.Revision && Incognito == other.Incognito;
    }

    private Visit? _visit;
    // One ordinary draft, retained in memory across a private visit. Typing in
    // another ordinary chat replaces this slot, but simply visiting it does not.
    private string? _draftOwnerId;
    private string _draftText = string.Empty;
    private object? _busyReply;

    internal bool Observe(Visit visit)
    {
        if (_visit?.IsSame(visit) == true) return false;
        _visit = visit;
        _busyReply = null;
        return true;
    }

    internal bool Allows(Visit visit) => !visit.Incognito && _visit?.IsSame(visit) == true;

    internal string Draft(Visit visit) => Allows(visit)
        && string.Equals(_draftOwnerId, visit.OwnerId, StringComparison.Ordinal) ? _draftText : string.Empty;

    internal void UpdateDraft(Visit visit, string text)
    {
        if (!Allows(visit)) return;
        if (text.Length == 0 && !string.Equals(_draftOwnerId, visit.OwnerId, StringComparison.Ordinal)) return;
        _draftOwnerId = visit.OwnerId;
        _draftText = text;
    }

    internal void ObserveStreamingReply(Visit visit, object reply)
    {
        if (Allows(visit)) _busyReply = reply;
    }

    internal bool OwnsStreamingReply(Visit visit, object? reply) =>
        Allows(visit) && reply is not null && ReferenceEquals(reply, _busyReply);

    internal bool TryCompleteBusyCycle(Visit visit, object? reply)
    {
        if (!OwnsStreamingReply(visit, reply)) return false;
        _busyReply = null;
        return true;
    }

    internal void ForgetBusyCycle() => _busyReply = null;
}
