namespace PaRuX.Server;

/// <summary>Brackets display-only health evidence with fresh identity and ownership checks.
/// This neither attests the health response nor changes the runtime's traffic admission.</summary>
internal static class ManagedRuntimeStatusObservation
{
    internal static async Task<bool> ObserveAsync<TLaunch>(
        TLaunch launch, int port,
        Func<TLaunch?> readLaunch, Func<int> readPort,
        Func<TLaunch, int, bool> verifyOwned, Func<CancellationToken, Task<bool>> readHealth,
        CancellationToken ct) where TLaunch : class
    {
        if (!IsCurrent()) return false;
        try
        {
            if (!await readHealth(ct).ConfigureAwait(false)) return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        return IsCurrent();

        bool SameBinding() => ReferenceEquals(launch, readLaunch()) && readPort() == port;

        bool IsCurrent() => !ct.IsCancellationRequested && port is > 0 and <= 65535
            && SameBinding() && verifyOwned(launch, port) && SameBinding() && !ct.IsCancellationRequested;
    }
}
