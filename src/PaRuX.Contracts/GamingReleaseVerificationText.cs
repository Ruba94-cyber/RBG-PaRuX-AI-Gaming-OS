namespace PaRuX.Contracts;

/// <summary>Separate owned-process shutdown from any independent whole-card telemetry.</summary>
public static class GamingReleaseVerificationText
{
    public static string English(GamingStatusDto status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return Normalize(status.AiReleaseVerification) switch
        {
            "verified" => status.AiVramUsedChangeMib switch
            {
                >= -int.MaxValue and < 0 and long mib => $"PaRuX AI stopped · same NVIDIA card: {-mib} MiB less used (whole card)",
                > 0 and <= int.MaxValue and long mib => $"PaRuX AI stopped · same NVIDIA card: {mib} MiB more used (whole card)",
                0 => "PaRuX AI stopped · same NVIDIA card: used memory unchanged",
                _ => "PaRuX AI stopped · no comparable GPU memory measurement"
            },
            "unverified" => "PaRuX AI stopped · GPU memory measurement unverified",
            "not_released" => "PaRuX AI shutdown NOT confirmed",
            _ => string.Empty,
        };
    }

    public static string Italian(GamingStatusDto status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return Normalize(status.AiReleaseVerification) switch
        {
            "verified" => status.AiVramUsedChangeMib switch
            {
                >= -int.MaxValue and < 0 and long mib => $"IA PaRuX arrestata · stessa scheda NVIDIA: {-mib} MiB in meno (intera scheda)",
                > 0 and <= int.MaxValue and long mib => $"IA PaRuX arrestata · stessa scheda NVIDIA: {mib} MiB in più (intera scheda)",
                0 => "IA PaRuX arrestata · stessa scheda NVIDIA: memoria occupata invariata",
                _ => "IA PaRuX arrestata · nessuna misura GPU comparabile"
            },
            "unverified" => "IA PaRuX arrestata · misurazione GPU non verificata",
            "not_released" => "Arresto IA PaRuX NON confermato",
            _ => string.Empty,
        };
    }

    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}
