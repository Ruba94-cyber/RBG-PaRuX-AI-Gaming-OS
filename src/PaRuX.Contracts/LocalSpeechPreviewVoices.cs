namespace PaRuX.Contracts;

/// <summary>Fixed existing speech presets for audition only, not a model catalog or readiness signal.</summary>
internal static class LocalSpeechPreviewVoices
{
    internal const string Automatic = "automatic";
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
}
