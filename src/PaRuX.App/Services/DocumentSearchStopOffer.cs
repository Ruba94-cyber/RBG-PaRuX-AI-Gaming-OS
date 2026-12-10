using System;
using System.Threading;

namespace PaRuX.Services;

/// <summary>One view action bound to one exact in-flight local query.</summary>
internal sealed class DocumentSearchStopOffer(CancellationTokenSource request)
{
    private int _claimed;

    internal bool TryStop(CancellationTokenSource? current, Action retire)
    {
        if (!ReferenceEquals(request, current) || Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
            return false;
        retire();
        return true;
    }
}
