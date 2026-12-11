using System;
using System.Threading;

namespace PaRuX.Services;

/// <summary>Owner-view request lifetime. Cancellation retires the reply, not a confirmed stop on Core.</summary>
internal sealed class PreparedEvidenceReadLifetime : IDisposable
{
    private readonly CancellationTokenSource _source;
    internal CancellationToken Token => _source.Token;
    internal bool OwnerStopRequested { get; private set; }

    internal PreparedEvidenceReadLifetime(CancellationToken viewToken, TimeSpan readTimeout)
    {
        _source = CancellationTokenSource.CreateLinkedTokenSource(viewToken);
        _source.CancelAfter(readTimeout);
    }

    internal bool TryStopFromOwner(bool ownsCurrentRead)
    {
        if (!ownsCurrentRead || _source.IsCancellationRequested) return false;
        OwnerStopRequested = true;
        _source.Cancel();
        return true;
    }

    internal void Retire() => _source.Cancel();

    public void Dispose() => _source.Dispose();
}
