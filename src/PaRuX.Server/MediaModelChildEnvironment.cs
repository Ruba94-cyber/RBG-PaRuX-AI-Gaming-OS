using System.Diagnostics;

namespace PaRuX.Server;

/// <summary>Applies Hub library privacy defaults only to PaRuX voice and depth children, not to the
/// parent process or a user's own Python environment. These are client flags, not an OS sandbox.</summary>
internal static class MediaModelChildEnvironment
{
    internal static (bool CacheOnly, CancellationToken SwitchOff) Capture(
        InternetSettingsService internet, bool onlyLocalProbe = false)
    {
        if (onlyLocalProbe || ModelNetworkPolicy.IsOffline()) return (true, CancellationToken.None);
        CancellationToken epoch = internet.SwitchOffToken;
        return epoch.IsCancellationRequested ? (true, CancellationToken.None) : (false, epoch);
    }

    internal static void Apply(ProcessStartInfo info, bool onlyLocalProbe = false)
    {
        info.Environment.Remove("HF_TOKEN");
        info.Environment.Remove("HUGGING_FACE_HUB_TOKEN");
        info.Environment.Remove("HF_DEBUG");
        info.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"] = "1";
        info.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        info.Environment["DO_NOT_TRACK"] = "1";
        if (onlyLocalProbe || ModelNetworkPolicy.IsOffline())
        {
            info.Environment["HF_HUB_OFFLINE"] = "1";
            info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        }
    }
}
