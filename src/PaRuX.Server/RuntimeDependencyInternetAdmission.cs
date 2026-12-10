namespace PaRuX.Server;

/// <summary>One explicitly enabled Internet period for dependency transport and process admission.</summary>
internal sealed class RuntimeDependencyInternetAdmission
{
    private readonly InternetSettingsService _internet;

    private RuntimeDependencyInternetAdmission(InternetSettingsService internet, CancellationToken epoch)
    {
        _internet = internet;
        Epoch = epoch;
    }

    internal CancellationToken Epoch { get; }

    internal bool IsCurrent =>
        !ModelNetworkPolicy.IsOffline() && !Epoch.IsCancellationRequested && _internet.SwitchOffToken == Epoch;

    internal static RuntimeDependencyInternetAdmission? Capture(InternetSettingsService internet,
        CancellationToken? expectedEpoch = null)
    {
        if (ModelNetworkPolicy.IsOffline()) return null;
        CancellationToken epoch = internet.SwitchOffToken;
        if (!epoch.CanBeCanceled || epoch.IsCancellationRequested) return null;
        if (expectedEpoch is { } expected &&
            (!expected.CanBeCanceled || expected.IsCancellationRequested || expected != epoch))
            return null;
        return new(internet, epoch);
    }

    internal T Start<T>(Func<T> launch)
    {
        if (ModelNetworkPolicy.IsOffline())
            throw new InvalidOperationException("Dependency setup is unavailable in offline mode.");
        return _internet.UseEnabledEpoch(Epoch, launch);
    }
}
