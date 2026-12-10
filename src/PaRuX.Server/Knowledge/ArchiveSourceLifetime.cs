namespace PaRuX.Server.Knowledge;

/// <summary>Single synchronous owning scope for an extraction stream, not borrowed streams.</summary>
internal sealed class ArchiveSourceLifetime(Stream stream) : IDisposable
{
    private Stream? _owned = stream;
    private Task? _pendingRead;

    internal Stream Stream => _owned ?? throw new ObjectDisposedException(nameof(ArchiveSourceLifetime));

    // Only the exact supervisor ingress task can outlive the synchronous read.
    // Record it before projecting the result; never reuse/reposition this source.
    internal void DeferUntil(Task? pendingRead) => _pendingRead = pendingRead;

    public void Dispose()
    {
        Stream? owned = Interlocked.Exchange(ref _owned, null);
        if (owned is null) return;
        if (_pendingRead is not { IsCompleted: false } pending)
        {
            if (_pendingRead is { } settled) _ = settled.Exception;
            owned.Dispose();
            return;
        }

        // Never block the caller or reopen the path. The task owns the exact
        // stream until ingress completion, even when cancellation was ignored.
        _ = pending.ContinueWith(static (settled, state) =>
        {
            _ = settled.Exception;
            try { ((Stream)state!).Dispose(); }
            catch (Exception) { /* Detached cleanup cannot publish new results. */ }
        }, owned, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
