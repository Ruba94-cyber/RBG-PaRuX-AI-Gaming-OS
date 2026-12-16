namespace PaRuX.Contracts;

/// <summary>What a launch does with the Console/TV start preference.</summary>
public enum ConsoleStartupDecision
{
    /// <summary>Start exactly as before (the AI window in desktop mode).</summary>
    Normal,
    /// <summary>Open directly in Console/TV mode on the chosen TV (the Gaming library).</summary>
    EnterConsole,
    /// <summary>Start minimized.</summary>
    Minimize
}

/// <summary>
/// Pure decision for the opt-in "start in TV mode when the TV is on" preference. The preference is off by default; when it is on, a
/// TV that is chosen AND connected opens Console/TV mode. The owner's fallback ("normal" or "minimized") applies when
/// no TV is chosen or the selected TV is confirmed absent; an inconclusive startup probe keeps the normal window visible.
/// </summary>
public static class ConsoleStartupPolicy
{
    public const string FallbackNormal = "normal";
    public const string FallbackMinimized = "minimized";

    /// <summary>Recheck the particular automatic preference that admitted this startup,
    /// not another preference selected while its observations were pending.</summary>
    public static bool PreferenceStillEnabled(bool reviewedAlwaysConsole, bool currentAlwaysConsole, bool currentTvStartup) =>
        reviewedAlwaysConsole ? currentAlwaysConsole : !currentAlwaysConsole && currentTvStartup;

    /// <summary>Apply the ordinary desktop startup preference without treating unknown topology as disconnection.</summary>
    public static ConsoleStartupDecision DecideFromTvProbe(bool startOnTvWhenPresent,
        ConsoleStartupTvProbe.Result probe, string? withoutTvFallback)
    {
        if (probe.HasSelection && !probe.TvPresent && !probe.TvAbsenceConfirmed)
            return ConsoleStartupDecision.Normal;

        return Decide(startOnTvWhenPresent, probe.DisplayId, probe.TvPresent, withoutTvFallback);
    }

    public static ConsoleStartupDecision Decide(bool startOnTvWhenPresent, string? targetDisplayId, bool tvPresent, string? withoutTvFallback)
    {
        if (!startOnTvWhenPresent) return ConsoleStartupDecision.Normal;
        if (!string.IsNullOrWhiteSpace(targetDisplayId) && tvPresent) return ConsoleStartupDecision.EnterConsole;
        return string.Equals(withoutTvFallback, FallbackMinimized, System.StringComparison.Ordinal)
            ? ConsoleStartupDecision.Minimize
            : ConsoleStartupDecision.Normal;
    }
}
