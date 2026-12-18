using System;
using System.Collections.Generic;
using System.Globalization;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services
{
    /// <summary>Pure helpers behind the live controller view: which control just moved and how to label raw samples. No UI, no device access.</summary>
    public static class ControllerLiveModel
    {
        public const int VisibleButtonCount = 32;

        public static string? RawAxisPairCaption(int firstAxis, int axisCount, bool italian)
        {
            if (firstAxis < 0 || axisCount < 2 || firstAxis >= axisCount - 1) return null;
            return (italian ? "Assi grezzi " : "Raw axes ")
                + firstAxis.ToString(CultureInfo.InvariantCulture) + " / "
                + (firstAxis + 1).ToString(CultureInfo.InvariantCulture);
        }

        public static string RawSwitchCaption(bool hasSwitch, int? position, bool italian, bool visual = false)
        {
            if (!hasSwitch) return italian ? "Nessun selettore grezzo rilevato." : "No raw switch reported.";
            string label = italian ? "Selettore grezzo 0: " : "Raw switch 0: ";
            if (position == -1) return label + (italian ? "al centro" : "centered");
            if (position is not (>= 0 and <= 7))
                return label + (italian ? "posizione non disponibile" : "position unavailable");
            return label + DirectionLabel(position.Value, italian, visual);
        }

        // Positions are defined by WindowsRawGamepadSource.Hat, not inferred
        // from the device brand or from nearby button/axis positions.
        private static string DirectionLabel(int position, bool italian, bool visual)
        {
            (string en, string it, string glyph) = position switch
            {
                0 => ("up", "su", "↑"),
                1 => ("up-right", "su a destra", "↗"),
                2 => ("right", "destra", "→"),
                3 => ("down-right", "giù a destra", "↘"),
                4 => ("down", "giù", "↓"),
                5 => ("down-left", "giù a sinistra", "↙"),
                6 => ("left", "sinistra", "←"),
                7 => ("up-left", "su a sinistra", "↖"),
                _ => throw new ArgumentOutOfRangeException(nameof(position))
            };
            return (italian ? "posizione " : "position ") + position.ToString(CultureInfo.InvariantCulture)
                + " (" + (visual ? glyph + " " : string.Empty) + (italian ? it : en) + ")";
        }

        /// <summary>Keep an exact measured layout when available. Otherwise use only recognized labels reported for the opened device.</summary>
        public static IReadOnlyList<string?>? LiveButtonLabels(ushort vendorId, ushort productId, int buttonCount,
            int axisCount, int switchCount, bool italian, Func<int, string?> reportedLabel)
        {
            var measured = MeasuredButtonLabels(vendorId, productId, buttonCount, axisCount, switchCount, italian);
            int count = Math.Clamp(buttonCount, 0, VisibleButtonCount);
            if (count == 0) return null;
            var labels = new string?[count];
            bool any = false;
            for (int i = 0; i < count; i++)
            {
                labels[i] = measured?[i] ?? FormatReportedLabel(reportedLabel(i), italian);
                any |= labels[i] is not null;
            }
            return any ? Array.AsReadOnly(labels) : null;
        }

        // Enum names are the WinRT API contract, not a guessed layout or a VID/PID switch.
        // Unknown, blank and newly introduced values leave the raw index visible.
        private static string? FormatReportedLabel(string? label, bool italian) => label switch
        {
            "XboxA" or "LetterA" => "A", "XboxB" or "LetterB" => "B", "LetterC" => "C",
            "LetterL" => "L", "LetterR" => "R", "XboxX" or "LetterX" => "X",
            "XboxY" or "LetterY" => "Y", "LetterZ" => "Z",
            "Cross" => italian ? "Croce" : "Cross", "Circle" => italian ? "Cerchio" : "Circle",
            "Square" => italian ? "Quadrato" : "Square", "Triangle" => italian ? "Triangolo" : "Triangle",
            "XboxLeftBumper" or "LeftBumper" => "LB", "XboxRightBumper" or "RightBumper" => "RB",
            "XboxLeftTrigger" or "LeftTrigger" => "LT", "XboxRightTrigger" or "RightTrigger" => "RT",
            "XboxLeftStickButton" or "LeftStickButton" or "Left3" => "L3",
            "XboxRightStickButton" or "RightStickButton" or "Right3" => "R3",
            "Left1" => "L1", "Left2" => "L2", "Right1" => "R1", "Right2" => "R2",
            "XboxBack" or "Back" => "Back", "XboxStart" or "Start" => "Start",
            "XboxMenu" or "Menu" => "Menu", "XboxView" or "View" => "View",
            "Mode" => italian ? "Modalità" : "Mode", "Select" => "Select",
            "Options" => italian ? "Opzioni" : "Options", "Share" => italian ? "Condividi" : "Share",
            "Plus" => "+", "Minus" => "−",
            "XboxUp" or "Up" => italian ? "Su" : "Up", "XboxDown" or "Down" => italian ? "Giù" : "Down",
            "XboxLeft" or "Left" => italian ? "Sinistra" : "Left", "XboxRight" or "Right" => italian ? "Destra" : "Right",
            "XboxPaddle1" or "Paddle1" => "P1", "XboxPaddle2" or "Paddle2" => "P2",
            "XboxPaddle3" or "Paddle3" => "P3", "XboxPaddle4" or "Paddle4" => "P4",
            _ => null
        };

        /// <summary>
        /// Physical labels are shown only for the matching measured raw layout. The Stadia preset's buttons were measured
        /// even though its stick and hat proposal is still unverified; other preset indexes are only suggestions.
        /// </summary>
        public static IReadOnlyList<string?>? MeasuredButtonLabels(
            ushort vendorId, ushort productId, int buttonCount, int axisCount, int switchCount, bool italian)
        {
            if (PadMappingPresets.Find(vendorId, productId) is not { Id: "stadia" } preset ||
                buttonCount != 15 || axisCount != 6 || switchCount != 1)
                return null;

            var labels = new string?[buttonCount];
            foreach (var (index, bit) in preset.Mapping.Buttons)
            {
                if ((uint)index >= (uint)labels.Length) continue;
                labels[index] = bit switch
                {
                    Xbox360Report.A => "A", Xbox360Report.B => "B", Xbox360Report.X => "X", Xbox360Report.Y => "Y",
                    Xbox360Report.LeftShoulder => "LB", Xbox360Report.RightShoulder => "RB",
                    Xbox360Report.LeftThumb => "L3", Xbox360Report.RightThumb => "R3",
                    Xbox360Report.Back => "Select", Xbox360Report.Start => "Start", Xbox360Report.Guide => "Stadia",
                    _ => null
                };
            }

            SetExtraLabel(PadLogicalButton.Assistant, italian ? "Assistente" : "Assistant");
            SetExtraLabel(PadLogicalButton.Capture, italian ? "Cattura" : "Capture");
            return labels;

            void SetExtraLabel(PadLogicalButton button, string name)
            {
                if (PadLogicalButtons.ControlFor(vendorId, productId, button) is { } control &&
                    PadControlId.TryRawIndex(control, out int index) && (uint)index < (uint)labels.Length)
                    labels[index] = name;
            }
        }

        public static string ButtonIndexLabel(int index, IReadOnlyList<string?>? labels)
        {
            string number = index.ToString(CultureInfo.InvariantCulture);
            return labels is not null && (uint)index < (uint)labels.Count && labels[index] is { } name
                ? $"{number} ({name})"
                : number;
        }

        /// <summary>
        /// Add a visual legend only to a known physical label. Keep the localized words and raw index
        /// visible beside the mark; never infer a button name from device brand or position.
        /// </summary>
        public static string ButtonVisualLabel(int index, IReadOnlyList<string?>? labels)
        {
            if (labels is null || (uint)index >= (uint)labels.Count || labels[index] is not { } name)
                return ButtonIndexLabel(index, labels);

            string? glyph = name switch
            {
                "Cross" or "Croce" => "×",
                "Circle" or "Cerchio" => "○",
                "Square" or "Quadrato" => "□",
                "Triangle" or "Triangolo" => "△",
                "Up" or "Su" => "↑",
                "Down" or "Giù" => "↓",
                "Left" or "Sinistra" => "←",
                "Right" or "Destra" => "→",
                _ => null
            };
            // Lettered, shoulder, and +/− labels are already the physical legend.
            return glyph is null ? ButtonIndexLabel(index, labels)
                : index.ToString(CultureInfo.InvariantCulture) + " (" + glyph + " " + name + ")";
        }

        /// <summary>Current state from the latest raw sample, not the last control touched.</summary>
        public static (string Visual, string Automation) ButtonStateCaption(int index,
            IReadOnlyList<string?>? labels, bool pressed, bool italian)
        {
            string state = pressed ? (italian ? "premuto" : "pressed") : (italian ? "rilasciato" : "released");
            string visual = ButtonVisualLabel(index, labels);
            return (pressed ? visual + " [" + state + "]" : visual,
                (italian ? "Pulsante " : "Button ") + ButtonIndexLabel(index, labels) + ": " + state);
        }

        /// <summary>
        /// Names the control that changed between two readings ("button 3", "axis 2") so the owner can find the index to type into
        /// the mapping boxes. A newly pressed button wins over a changed raw switch direction, which wins over axes.
        /// An axis must move by at least <paramref name="axisDelta"/> to count (noise is ignored).
        /// Returns null when nothing changed.
        /// </summary>
        public static string? DescribeChange(bool[]? previousButtons, double[]? previousAxes, bool[]? buttons, double[]? axes, double axisDelta = 0.35,
            IReadOnlyList<string?>? buttonLabels = null, bool italian = false,
            int? previousSwitchPosition = null, int? switchPosition = null)
        {
            // The first sample only establishes current state. A transition
            // requires two readings with the same button layout.
            if (buttons is not null && previousButtons is not null && buttons.Length == previousButtons.Length)
                for (int i = 0; i < buttons.Length; i++)
                    if (buttons[i] && !previousButtons[i])
                        return (italian ? "pulsante " : "button ") + ButtonIndexLabel(i, buttonLabels);
            // Unknown frames and the first sample after a reconnect are not
            // evidence of movement. Returning to center does not erase the last direction.
            if (previousSwitchPosition is >= -1 and <= 7 && switchPosition is >= 0 and <= 7
                && switchPosition != previousSwitchPosition)
                return (italian ? "selettore grezzo 0: " : "raw switch 0: ")
                    + DirectionLabel(switchPosition.Value, italian, visual: false);
            if (axes is not null && previousAxes is not null)
                for (int i = 0; i < axes.Length && i < previousAxes.Length; i++)
                    if (Math.Abs(axes[i] - previousAxes[i]) >= axisDelta) return (italian ? "asse " : "axis ") + i.ToString(CultureInfo.InvariantCulture);
            return null;
        }

        /// <summary>
        /// Guided mapping ("press the control you want to use"): the index of the button that is newly pressed since the baseline, or
        /// of the axis that moved furthest (at least <paramref name="axisDelta"/>) since the baseline. Null while nothing qualifies.
        /// Comparing with a baseline taken when the step began ignores a stick that rests off-centre.
        /// </summary>
        public static int? DetectIndex(bool[]? baselineButtons, double[]? baselineAxes, bool[]? buttons, double[]? axes, bool wantButton, double axisDelta = 0.5)
        {
            if (wantButton)
            {
                if (buttons is null) return null;
                for (int i = 0; i < buttons.Length; i++)
                    if (buttons[i] && !(baselineButtons is not null && i < baselineButtons.Length && baselineButtons[i])) return i;
                return null;
            }
            if (axes is null) return null;
            int? best = null;
            double bestDelta = axisDelta;
            for (int i = 0; i < axes.Length; i++)
            {
                double before = baselineAxes is not null && i < baselineAxes.Length ? baselineAxes[i] : 0;
                double delta = Math.Abs(axes[i] - before);
                if (delta >= bestDelta) { best = i; bestDelta = delta; }
            }
            return best;
        }

        /// <summary>Stick position for the axis pair starting at <paramref name="firstAxis"/>, each clamped to -1..1; (0,0) when the axes do not exist.</summary>
        public static (double X, double Y) StickPoint(double[]? axes, int firstAxis)
        {
            if (axes is null || firstAxis < 0 || firstAxis + 1 >= axes.Length) return (0, 0);
            static double Clamp(double v) => double.IsFinite(v) ? Math.Clamp(v, -1, 1) : 0;
            return (Clamp(axes[firstAxis]), Clamp(axes[firstAxis + 1]));
        }
    }
}
