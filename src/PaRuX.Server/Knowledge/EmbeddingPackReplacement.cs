namespace PaRuX.Server.Knowledge;

/// <summary>Orders a single-native-session switch without owning the service's inference lock.</summary>
internal static class EmbeddingPackReplacement
{
    internal static async Task RunAsync<T>(Task drained, TimeSpan drainBudget, Action retire,
        Func<T> coldProbe, Func<T, Task> activate, Action<T> discard, CancellationToken ct) where T : class
    {
        await drained.WaitAsync(drainBudget, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        retire();
        ct.ThrowIfCancellationRequested();
        T candidate = coldProbe();
        bool committed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            await activate(candidate).ConfigureAwait(false);
            committed = true;
        }
        finally { if (!committed) discard(candidate); }
    }
}
