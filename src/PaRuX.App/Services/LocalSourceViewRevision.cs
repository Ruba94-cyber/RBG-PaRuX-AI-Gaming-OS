using System.Threading;

namespace PaRuX.Services;

/// <summary>Fences a local Settings view, not Core authorization or provider connection state.</summary>
internal sealed class LocalSourceViewRevision
{
    internal readonly record struct Refresh(long Scan, long Selection);
    private long _scan;
    private long _selection;
    private int _pendingMutations;

    internal Refresh BeginRefresh() => new(Interlocked.Increment(ref _scan), Interlocked.Read(ref _selection));
    internal bool IsCurrent(Refresh refresh) =>
        refresh.Scan == Interlocked.Read(ref _scan) && IsCurrentSelection(refresh.Selection);
    internal bool IsCurrentSelection(long selection) => selection == Interlocked.Read(ref _selection);

    internal long? BeginPreview()
    {
        long selection = Interlocked.Read(ref _selection);
        return Volatile.Read(ref _pendingMutations) != 0 ? null : selection;
    }

    internal long BeginMutation()
    {
        Interlocked.Increment(ref _pendingMutations);
        return Interlocked.Increment(ref _selection);
    }

    internal void ObserveMutationResult() => Interlocked.Increment(ref _selection);
    internal void EndMutation() => Interlocked.Decrement(ref _pendingMutations);
}
