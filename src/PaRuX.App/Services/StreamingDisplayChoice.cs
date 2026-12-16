using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>An optional owner-chosen mode for the streaming screen. Null everywhere means "leave the mode unchanged".</summary>
    public sealed record StreamingDisplayMode(string Kind, string Value, string LabelEn, string LabelIt)
    {
        /// <summary>The modes the Settings list offers, in display order. The server accepts "Resolution" as WxH and "RefreshRate" as N.</summary>
        public static IReadOnlyList<StreamingDisplayMode> Options { get; } = new[]
        {
            new StreamingDisplayMode("RefreshRate", "60", "60 Hz", "60 Hz"),
            new StreamingDisplayMode("RefreshRate", "120", "120 Hz", "120 Hz"),
            new StreamingDisplayMode("Resolution", "1920x1080", "1920x1080", "1920x1080"),
            new StreamingDisplayMode("Resolution", "3840x2160", "3840x2160", "3840x2160"),
            new StreamingDisplayMode("Hdr", "on", "HDR on (Windows 11 24H2+)", "HDR attivo (Windows 11 24H2+)"),
            new StreamingDisplayMode("Hdr", "off", "HDR off (Windows 11 24H2+)", "HDR disattivo (Windows 11 24H2+)"),
        };
    }

    /// <summary>One saved screen, mode and consent choice. Unconfirmed writes restore the prior tuple, except deliberate revocation remains off for this process.</summary>
    internal static class StreamingDisplaySettings
    {
        internal static bool TryCommit(AppSettings settings, string? screen, StreamingDisplayMode? mode, bool consent,
            Func<bool> save, bool revokeForSessionOnFailure = false)
        {
            var previous = (settings.StreamingScreenStableId, settings.StreamingModeKind,
                settings.StreamingModeValue, settings.StreamingDisplayConsent);
            var proposed = (screen ?? string.Empty, mode?.Kind ?? string.Empty, mode?.Value ?? string.Empty,
                consent && screen is not null && mode is not null);
            if (previous == proposed) return true;
            (settings.StreamingScreenStableId, settings.StreamingModeKind,
                settings.StreamingModeValue, settings.StreamingDisplayConsent) = proposed;
            bool saved = false;
            try
            {
                saved = save();
                return saved;
            }
            finally
            {
                if (!saved && proposed == (settings.StreamingScreenStableId, settings.StreamingModeKind,
                    settings.StreamingModeValue, settings.StreamingDisplayConsent))
                    (settings.StreamingScreenStableId, settings.StreamingModeKind,
                        settings.StreamingModeValue, settings.StreamingDisplayConsent) = (previous.Item1, previous.Item2,
                            previous.Item3, previous.Item4 && !(revokeForSessionOnFailure && !proposed.Item4));
            }
        }
    }

    /// <summary>A display the server may try, in owner order, when the chosen one is not connected.</summary>
    public sealed record StreamingKnownDisplay(string DisplayId, string StableId);

    /// <summary>The display part of the streaming start request. Null when nothing changes.</summary>
    public sealed record StreamingDisplayPayload(string DisplayId, string Kind, string Value, string StableId);

    /// <summary>The request body pieces for POST /api/v1/gaming/streaming/start, built from the owner's TV list and choices.</summary>
    public sealed record StreamingStartChoice(bool AllowDisplayChange, StreamingDisplayPayload? Display, IReadOnlyList<StreamingKnownDisplay> KnownDisplays);

    /// <summary>
    /// Pure rules for which screen streaming may switch and how. Only TVs the owner selected with a StableId are used, in the owner's order.
    /// The display changes only when all of these hold: a screen was chosen, a mode was chosen, and the owner gave explicit consent.
    /// Everything else leaves the display alone; the Core then starts streaming without a display change.
    /// The server remains the authority: it matches by StableId, falls back to the known list, and reports a refusal honestly.
    /// </summary>
    public static class StreamingDisplayChoice
    {
        public const int MaxKnownDisplays = 8;

        /// <param name="tvs">The owner's known TVs, in owner order (ConsoleTvs). Unselected entries are ignored.</param>
        /// <param name="chosenStableId">The TV chosen as the streaming screen, or null for "leave the display unchanged".</param>
        /// <param name="mode">The mode to set on the chosen screen, or null for no mode change.</param>
        /// <param name="displayChangeConsent">The owner's explicit consent to change the display while streaming.</param>
        public static StreamingStartChoice Build(IEnumerable<ConsoleTvEntry?>? tvs, string? chosenStableId, StreamingDisplayMode? mode,
            bool displayChangeConsent)
        {
            var ordered = new List<ConsoleTvEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ConsoleTvEntry? tv in tvs ?? Array.Empty<ConsoleTvEntry?>())
            {
                if (tv is null || !tv.Selected || string.IsNullOrWhiteSpace(tv.StableId)) continue;
                string stable = tv.StableId.Trim();
                if (stable.Length > 128 || !seen.Add(stable)) continue;
                ordered.Add(tv);
            }

            string? chosen = string.IsNullOrWhiteSpace(chosenStableId) ? null : chosenStableId.Trim();
            ConsoleTvEntry? target = chosen is null
                ? null
                : ordered.FirstOrDefault(t => string.Equals(t.StableId.Trim(), chosen, StringComparison.OrdinalIgnoreCase));

            IReadOnlyList<StreamingKnownDisplay> known = ordered
                .Where(t => target is null || !ReferenceEquals(t, target))
                .Take(MaxKnownDisplays)
                .Select(t => new StreamingKnownDisplay(DisplayHint(t), t.StableId.Trim()))
                .ToArray();

            if (target is null || mode is null || !displayChangeConsent)
                return new StreamingStartChoice(false, null, known);

            var display = new StreamingDisplayPayload(DisplayHint(target), mode.Kind, mode.Value, target.StableId.Trim());
            // HDR consent is for the selected TV only, never for a fallback.
            return new StreamingStartChoice(true, display, mode.Kind == "Hdr" ? Array.Empty<StreamingKnownDisplay>() : known);
        }

        /// <summary>The Windows device name the TV had last time, or its stable id when no name is known. The server treats it as a hint only.</summary>
        private static string DisplayHint(ConsoleTvEntry tv)
        {
            string hint = string.IsNullOrWhiteSpace(tv.LastDisplayId) ? tv.StableId : tv.LastDisplayId!;
            return hint.Trim().Length > 64 ? tv.StableId.Trim() : hint.Trim();
        }
    }
}
