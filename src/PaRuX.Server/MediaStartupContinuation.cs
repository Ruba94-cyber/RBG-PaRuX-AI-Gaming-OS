using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Holds the existing media gate through a startup video continuation and its completion receipt.</summary>
internal static class MediaStartupContinuation
{
    internal static async Task RunAsync(SemaphoreSlim executionGate, CancellationToken jobCancellation,
        CancellationToken recoveryCancellation, Func<bool> stopRequested,
        Func<CancellationToken, Task<MediaAsset>> continueVideo, Action<MediaAsset> complete)
    {
        // Host shutdown and Gaming stop startup recovery without setting the
        // separate per-job token used for an explicit user's Cancel.
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(jobCancellation, recoveryCancellation);
        await executionGate.WaitAsync(admission.Token).ConfigureAwait(false);
        try
        {
            admission.Token.ThrowIfCancellationRequested();
            if (stopRequested()) return;
            MediaAsset recovered = await continueVideo(admission.Token).ConfigureAwait(false);
            admission.Token.ThrowIfCancellationRequested();
            if (!stopRequested()) complete(recovered);
        }
        finally
        {
            executionGate.Release();
        }
    }
}
