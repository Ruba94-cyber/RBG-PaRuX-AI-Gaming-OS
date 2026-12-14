using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Per-game, purely observational HDR gate. It cannot change system HDR, WCG,
/// monitor modes, refresh or VRR. Default is no request; "prefer" is advisory;
/// "require" refuses before process start unless the exact selected display
/// explicitly reports HDR active (not just WCG or older Advanced Color).
/// </summary>
internal static class GameHdrReadinessPolicy
{
    internal const string System = "system", Prefer = "prefer", Require = "require";
    internal const string NotRequested = "", Ready = "hdr-ready",
        PreferredUnavailable = "hdr-preference-not-ready";

    internal sealed record Verdict(bool MayLaunch, string Status, string? Refusal)
    {
        internal string? RequiredStableDisplayId { get; init; }
    }

    internal static Verdict Check(string? mode, string? displayId, GamingDisplaySnapshotDto? topology,
        string? reviewedStableDisplayId = null)
    {
        if (mode is null or System) return new(true, NotRequested, null);
        if (mode is not (Prefer or Require))
            return new(false, "invalid", "Invalid saved HDR launch preference.");

        // A required HDR target must have been chosen explicitly. On a dual
        // monitor setup, the primary display is not necessarily the game TV.
        if (mode == Require && !ConsoleDisplaySelectionPolicy.ValidDisplayId(displayId))
            return new(false, "display-not-selected",
                "Choose an exact connected display before requiring HDR for this game.");

        GamingDisplayModeDto? selected = null;
        // A read-only topology can show a normalized row even when aliases
        // collided or another monitor could not be enumerated.
        if (topology is { Supported: true, InventoryIncomplete: false, Displays: { } displays }
            && !displays.Any(d => d is null))
        {
            if (ConsoleDisplaySelectionPolicy.ValidDisplayId(displayId))
            {
                GamingDisplayModeDto[] matches = displays.Where(d =>
                    string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (matches.Length == 1) selected = matches[0];
            }
            else
            {
                GamingDisplayModeDto[] primary = displays.Where(d => d.Primary)
                    .Take(2).ToArray();
                if (primary.Length == 1) selected = primary[0];
            }
        }

        bool ready = selected is { HdrSupported: true, HdrEnabled: true, ColorMode: "hdr" };
        if (ready && mode == Require)
        {
            string? stable = selected!.StableId;
            // Windows can reuse its DISPLAY alias between preflight and final
            // dispatch, even if the replacement display also reports HDR.
            if (selected is not { Width: > 0, Height: > 0 } || !PlayniteTvConnectionGate.IsStrongDisplayId(stable) ||
                !PlayniteTvConnectionGate.Matches(topology, new(selected.DisplayId, stable!)) ||
                (reviewedStableDisplayId is not null &&
                    !string.Equals(stable, reviewedStableDisplayId, StringComparison.OrdinalIgnoreCase)))
                return new(false, "hdr-not-ready",
                    "The required HDR display identity could not be verified or changed during launch. "
                    + "PaRuX did not change Windows HDR settings or start the game.");
            return new(true, Ready, null) { RequiredStableDisplayId = stable };
        }
        if (ready) return new(true, Ready, null);
        if (mode == Prefer) return new(true, PreferredUnavailable, null);

        string reason = selected switch
        {
            null when topology?.InventoryIncomplete == true =>
                "The Windows display inventory is incomplete; the selected HDR display could not be verified.",
            null => "The selected HDR display is disconnected or its identity could not be verified.",
            { HdrSupported: false } => "Windows reports that the selected display does not support HDR.",
            { ColorMode: "wcg" } => "The selected display is using WCG, not HDR.",
            { HdrSupported: true, HdrEnabled: false } =>
                "HDR is supported but not enabled in Windows on the selected display.",
            _ => "Windows did not confirm that HDR is enabled on the selected display."
        };
        return new(false, "hdr-not-ready", reason +
            " PaRuX did not change Windows HDR settings or start the game.");
    }
}
