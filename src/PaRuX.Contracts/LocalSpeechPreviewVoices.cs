namespace PaRuX.Contracts;

/// <summary>Existing named local speech presets, not a model catalog or readiness signal.</summary>
internal static class LocalSpeechPreviewVoices
{
    internal const string Automatic = "automatic";
    internal const string Custom = "custom";
    internal const string English = "af_heart";
    internal const string Italian = "if_sara";
    internal const string Spanish = "ef_dora";
    internal const string French = "ff_siwis";
    internal const string Portuguese = "pf_dora";

    internal static bool TryGetRequestVoice(string? selection, out string? voice)
    {
        voice = selection is English or Italian or Spanish or French or Portuguese ? selection : null;
        return selection == Automatic || voice is not null;
    }

    // Create uses the existing single-preset streaming protocol, not the
    // separate legacy voice-blend path. Empty custom text never becomes automatic.
    internal static bool TryGetCreateRequestVoice(string? selection, string? custom, out string? voice)
    {
        if (selection != Custom) return TryGetRequestVoice(selection, out voice);
        string candidate = custom?.Trim() ?? string.Empty;
        voice = null;
        if (candidate.Length is < 1 or > 80
            || candidate.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')))
            return false;
        voice = candidate;
        return true;
    }
}
