using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Checks only the registered benchmark target the operator actually reviewed.
/// The existing probe remains responsible for network and remote policy admission.</summary>
internal static class BenchmarkTargetReachability
{
    internal static async Task<ExternalTextProviderStatus?> CheckAsync(SetExternalTextProviderRequest expected,
        Func<ExternalTextProviderStatus> readSelection, Func<string, CancellationToken, Task<bool>> probe,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ExternalTextProviderStatus observed = readSelection();
        if (!Matches(expected, observed)) return null;

        bool reachable = await probe(observed.Endpoint!, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        ExternalTextProviderStatus current = readSelection();
        if (!Matches(expected, current) || current.IsRemote != observed.IsRemote) return null;

        current.Reachable = reachable;
        return current;
    }

    private static bool Matches(SetExternalTextProviderRequest expected, ExternalTextProviderStatus observed) =>
        observed.Configured && !string.IsNullOrEmpty(observed.ProviderName) && !string.IsNullOrEmpty(observed.Endpoint)
        && string.Equals(expected.ProviderName, observed.ProviderName, StringComparison.Ordinal)
        && string.Equals(expected.Endpoint, observed.Endpoint, StringComparison.Ordinal);
}
