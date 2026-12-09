using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Passive discovery for already armed forwarding. Missing/foreign observations never
/// mean a game ended; restoration is handled by the shared exact-receipt tracker.</summary>
internal static class PlayniteArmedPadObserver
{
    internal static async Task RunAsync(
        Func<bool> armed,
        Func<CancellationToken, Task<ManualGamePadSessionReceipt?>> observe,
        Func<ManualGamePadSessionReceipt, CancellationToken, Task<bool>> accept,
        CancellationToken stop, Func<CancellationToken, Task>? wait = null, TimeSpan? budget = null)
    {
        wait ??= ct => Task.Delay(TimeSpan.FromSeconds(2), ct);
        ManualGamePadSessionIdentity? last = null;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await wait(stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                if (!armed()) continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(budget ?? TimeSpan.FromSeconds(4));
                var receipt = await observe(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                if (receipt?.Identity is not { } identity || identity == last || !armed()) continue;
                // The shared tracker checks the same Core epoch and refuses stale sessions again.
                if (await accept(receipt, deadline.Token).ConfigureAwait(false)) last = identity;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception) { if (stop.IsCancellationRequested) return; /* No evidence: keep the current mapping. */ }
        }
    }
}
