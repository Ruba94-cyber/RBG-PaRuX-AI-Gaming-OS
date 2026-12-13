using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>A two-read comparison must use its original cancellation scope and stop publishing when it no longer owns the view.</summary>
internal static class CandidateUtilityReadFence
{
    internal static async Task<T?> ReadAsync<T>(
        Func<CancellationToken, Task<T>> read,
        CancellationToken originalScope,
        Func<bool> ownsView) where T : class
    {
        if (originalScope.IsCancellationRequested || !ownsView()) return null;
        T value = await read(originalScope);
        return originalScope.IsCancellationRequested || !ownsView() ? null : value;
    }
}

/// <summary>One visit to the Text tab, not a Core or model-evidence authority.</summary>
internal sealed class CandidateMeasuredShortlistVisit
{
    private object _current = new();

    internal object Capture() => _current;
    internal void Retire() => _current = new();

    internal bool Owns(object receipt, bool textVisible) =>
        textVisible && ReferenceEquals(receipt, _current);
}
