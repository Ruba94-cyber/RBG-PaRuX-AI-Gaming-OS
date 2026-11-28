using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Centralized offline/network gate for model discovery and online search.
/// </summary>
internal static class ModelNetworkPolicy
{
    private static readonly AsyncLocal<bool?> TestOfflineOverride = new();

    internal static bool IsOffline()
    {
        if (TestOfflineOverride.Value is bool testOverride) return testOverride;
        string? env = Environment.GetEnvironmentVariable("PARUX_OFFLINE_MODE");
        if (string.Equals(env, "1", StringComparison.Ordinal)
            || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        return CorporateMode.IsActive && !CorporateMode.ModelDownloadsAllowed;
    }

    internal static IDisposable OverrideForTests(bool offline) => new Scope(offline);

    private sealed class Scope : IDisposable
    {
        private readonly bool? _previous = TestOfflineOverride.Value;
        public Scope(bool offline) => TestOfflineOverride.Value = offline;
        public void Dispose() => TestOfflineOverride.Value = _previous;
    }
}
