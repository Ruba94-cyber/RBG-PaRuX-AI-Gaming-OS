using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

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

    internal bool CanPreview(Refresh rendered) =>
        Volatile.Read(ref _pendingMutations) == 0 && IsCurrent(rendered);

    internal void Retire()
    {
        Interlocked.Increment(ref _scan);
        Interlocked.Increment(ref _selection);
    }

    // Acquisition may suspend in the native picker, unlike selection of the
    // exact detected path already displayed in the reviewed row.
    internal static async Task<bool> WithCurrentConnectionPathAsync(Func<bool> ownsReview,
        Func<Task<string?>> acquirePath, Func<string, Task> apply)
    {
        if (!ownsReview()) return false;
        string? path = await acquirePath();
        if (!ownsReview() || !IsExplicitLocalSelection(path)) return false;
        await apply(path!);
        return true;
    }

    internal static bool IsExplicitLocalSelection(string? path) =>
        !string.IsNullOrWhiteSpace(path) && string.Equals(path, path.Trim(), StringComparison.Ordinal)
        && Path.IsPathFullyQualified(path);

    internal long BeginMutation()
    {
        Interlocked.Increment(ref _pendingMutations);
        return Interlocked.Increment(ref _selection);
    }

    internal void ObserveMutationResult() => Interlocked.Increment(ref _selection);
    internal void EndMutation() => Interlocked.Decrement(ref _pendingMutations);
}
