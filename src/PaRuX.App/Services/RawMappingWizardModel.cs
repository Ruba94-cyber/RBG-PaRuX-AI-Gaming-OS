using System;
using System.Collections.Generic;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services
{
    /// <summary>What the guided mapping asks the owner to touch.</summary>
    public enum WizardControl { Button, Axis, StickUp, Trigger, Dpad }

    public enum DetectedKind { None, Button, Axis, Hat }

    /// <summary>One control found by the guided mapping. <see cref="Direction"/> is the sign of the axis movement (+1 / -1);
    /// for a hat it is the hat direction (0 = up ... 7 = up-left); <see cref="Rest"/> is the axis value before the touch.</summary>
    public readonly record struct DetectedControl(DetectedKind Kind, int Index, int Direction = 0, double Rest = 0)
    {
        public bool IsNone => Kind == DetectedKind.None;
    }

    public enum DpadDirection { Up, Down, Left, Right }

    /// <summary>Bounded consecutive read evidence for a single wizard step.</summary>
    internal sealed class RawMappingSampleWindow
    {
        private static readonly TimeSpan Settling = TimeSpan.FromMilliseconds(600);
        private static readonly TimeSpan MaximumSampleGap = TimeSpan.FromMilliseconds(120);
        private TimeSpan? _previous;
        private DetectedControl _candidate;
        private int _count;
        private sealed record HeldAxis(DetectedControl Control, int AxisCount, int ButtonCount);
        private HeldAxis? _heldAxis;
        private int _restReads;

        internal static bool IsSettling(TimeSpan elapsed) => elapsed < Settling;

        private bool Interrupted(TimeSpan elapsed) =>
            _previous is { } previous && (elapsed <= previous || elapsed - previous > MaximumSampleGap);

        internal bool Observe(DetectedControl hit, TimeSpan elapsed)
        {
            if (Interrupted(elapsed)) _count = 0;
            _previous = elapsed;
            if (IsSettling(elapsed) || hit.IsNone)
            {
                _count = 0;
                return false;
            }
            if (_count > 0 && RawMappingWizardModel.SameControl(_candidate, hit)) _count++;
            else { _candidate = hit; _count = 1; }
            return _count >= 3;
        }

        internal bool ObserveGesture(DetectedControl hit, RawGamepadState state, TimeSpan elapsed,
            out DetectedControl confirmed)
        {
            confirmed = default;
            if (_heldAxis is { } axis)
            {
                bool wasInterrupted = Interrupted(elapsed);
                _previous = elapsed;
                if (wasInterrupted || IsSettling(elapsed) || axis.AxisCount != state.Axes.Count
                    || axis.ButtonCount != state.Buttons.Count
                    || (!hit.IsNone && !RawMappingWizardModel.SameControl(axis.Control, hit)))
                {
                    _heldAxis = null;
                    _restReads = 0;
                    return false;
                }

                // Moving away from an accidentally held settling baseline can
                // look just like intended travel. Do not write polarity/range
                // until this exact axis also returns to its observed rest.
                double raw = state.Axes[axis.Control.Index];
                if (!double.IsFinite(raw))
                {
                    _heldAxis = null;
                    _restReads = 0;
                    return false;
                }
                const double returnTolerance = 0.125;
                _restReads = hit.IsNone && Math.Abs(raw - axis.Control.Rest) <= returnTolerance
                    ? _restReads + 1 : 0;
                if (_restReads < 2) return false;
                _heldAxis = null;
                _restReads = 0;
                confirmed = axis.Control;
                return true;
            }

            if (!Observe(hit, elapsed)) return false;
            if (hit.Kind != DetectedKind.Axis)
            {
                confirmed = hit; // digital buttons and hats keep their ordinary confirmation
                return true;
            }
            _count = 0;
            if (hit.Index >= 0 && hit.Index < state.Axes.Count && double.IsFinite(hit.Rest))
                _heldAxis = new(hit, state.Axes.Count, state.Buttons.Count);
            return false;
        }
    }

    /// <summary>Button evidence from one guided visit. Manual and preset bindings are not observations.</summary>
    internal sealed class RawMappingDpadVisit
    {
        private sealed record ButtonEvidence(int Index, int? Axis, bool Invert);
        private readonly ButtonEvidence?[] _buttons = new ButtonEvidence?[4];

        internal void Reset() => Array.Clear(_buttons);

        internal bool Apply(PadMapping mapping, DpadDirection requested, DetectedControl hit)
        {
            if (!Enum.IsDefined(requested)) return false;
            DpadDirection opposite = requested switch
            {
                DpadDirection.Up => DpadDirection.Down,
                DpadDirection.Down => DpadDirection.Up,
                DpadDirection.Left => DpadDirection.Right,
                _ => DpadDirection.Left
            };
            bool keepOtherHat = mapping.HatIsDpad && mapping.HatTarget is (PadHatTarget.LeftStick or PadHatTarget.RightStick)
                && hit.Kind is (DetectedKind.Button or DetectedKind.Axis);
            bool fullHat = RawMappingWizardModel.ApplyDpad(mapping, requested, hit);
            if (keepOtherHat) mapping.HatIsDpad = true;
            if (fullHat) Reset();
            else if (hit.Kind == DetectedKind.Axis)
            {
                _buttons[(int)requested] = null;
                _buttons[(int)opposite] = null;
            }
            else if (hit.Kind == DetectedKind.Button)
            {
                bool vertical = requested is DpadDirection.Up or DpadDirection.Down;
                int? axis = vertical ? mapping.DpadYAxis : mapping.DpadXAxis;
                bool invert = vertical ? mapping.InvertDpadY : mapping.InvertDpadX;
                _buttons[(int)requested] = new(hit.Index, axis, invert);
                if (axis is not null && _buttons[(int)opposite] is { } first
                    && first.Index != hit.Index && first.Axis == axis && first.Invert == invert
                    && mapping.Buttons.TryGetValue(first.Index, out ushort oppositeBit)
                    && oppositeBit == RawMappingWizardModel.DpadBit(opposite)
                    && mapping.Buttons.TryGetValue(hit.Index, out ushort requestedBit)
                    && requestedBit == RawMappingWizardModel.DpadBit(requested))
                {
                    // Both directions on this plane were relearned as buttons.
                    // Do not OR an obsolete digital axis with those buttons.
                    if (vertical)
                    {
                        mapping.DpadYAxis = null;
                        mapping.InvertDpadY = false;
                    }
                    else
                    {
                        mapping.DpadXAxis = null;
                        mapping.InvertDpadX = false;
                    }
                }
            }
            return fullHat;
        }
    }

    /// <summary>
    /// Pure logic behind the guided mapping wizard, so that any layout (hat or digital-axis D-pad, triggers as axes or buttons,
    /// any VID/PID) can be detected and written into a <see cref="PadMapping"/> without a window or a device. The wizard only
    /// feeds it consecutive raw states; nothing here talks to hardware, games or the virtual pad.
    /// </summary>
    public static class RawMappingWizardModel
    {
        // Forwarding can OR multiple physical buttons into the same output.
        // The editor instead has just one input box for each displayed bit.
        internal static bool CanRepresentStoredButtons(PadMapping mapping, IEnumerable<ushort> displayedOutputs)
        {
            var available = new HashSet<ushort>(displayedOutputs);
            foreach (ushort target in mapping.Buttons.Values)
                if (!available.Remove(target)) return false; // unsupported or already represented
            return true;
        }

        internal enum StoredEditResult { Saved, Failed, Unrepresentable }

        internal static StoredEditResult SaveWithoutFlatteningStoredButtons(
            Func<(PadMapping? Mapping, string? Error)> readExactTarget,
            IEnumerable<ushort> displayedOutputs, Func<bool> save)
        {
            var existing = readExactTarget();
            if (existing.Error is not null) return StoredEditResult.Failed;
            if (existing.Mapping is { } stored && !CanRepresentStoredButtons(stored, displayedOutputs))
                return StoredEditResult.Unrepresentable;
            return save() ? StoredEditResult.Saved : StoredEditResult.Failed;
        }

        internal static (int[] Rows, int SelectedIndex, bool RequiresChoice) ProjectDeviceSelection(
            IReadOnlyList<string> ids, string? previous, bool requiresChoice)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                counts[id] = counts.GetValueOrDefault(id) + 1;
            }
            var rows = new List<int>();
            int selectedIndex = -1;
            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[i];
                if (string.IsNullOrWhiteSpace(id) || counts[id] != 1) continue;
                if (string.Equals(id, previous, StringComparison.Ordinal)) selectedIndex = rows.Count;
                rows.Add(i);
            }
            if (previous is not null && selectedIndex < 0) requiresChoice = true;
            if (!requiresChoice && previous is null && rows.Count > 0) selectedIndex = 0;
            return (rows.ToArray(), selectedIndex, requiresChoice);
        }

        internal static bool HideConsentApplies(bool checkedByOwner, string? reviewedId, string? selectedId) =>
            checkedByOwner && reviewedId is { Length: > 0 } &&
            string.Equals(reviewedId, selectedId, StringComparison.Ordinal);

        public const double AxisDelta = 0.5;

        public static DetectedControl Detect(WizardControl want, RawGamepadState baseline, RawGamepadState current)
        {
            // Different sample layouts do not establish which physical control moved.
            if (baseline.Buttons.Count != current.Buttons.Count || baseline.Axes.Count != current.Axes.Count)
                return default;

            switch (want)
            {
                case WizardControl.Button:
                    return NewButton(baseline, current);
                case WizardControl.Axis:
                case WizardControl.StickUp:
                    return MovedAxis(baseline, current, out _);
                case WizardControl.Trigger:
                    {
                        // An analogue trigger often also raises a button at the end of its travel: the axis wins, so the pressure is kept.
                        DetectedControl axis = MovedAxis(baseline, current, out bool ambiguous);
                        return axis.IsNone && !ambiguous ? NewButton(baseline, current) : axis;
                    }
                case WizardControl.Dpad:
                    {
                        if (current.HatDirection is >= 0 and <= 7 && baseline.HatDirection == -1)
                            return new(DetectedKind.Hat, current.HatDirection, current.HatDirection);
                        DetectedControl axis = MovedAxis(baseline, current, out bool ambiguous);
                        return axis.IsNone && !ambiguous ? NewButton(baseline, current) : axis;
                    }
            }
            return default;
        }

        private static DetectedControl NewButton(RawGamepadState baseline, RawGamepadState current)
        {
            int found = -1;
            for (int i = 0; i < current.Buttons.Count; i++)
            {
                if (!current.Buttons[i] || baseline.Buttons[i]) continue;
                if (found >= 0) return default; // More than one new press cannot identify the intended button.
                found = i;
            }
            return found < 0 ? default : new(DetectedKind.Button, found);
        }

        private static DetectedControl MovedAxis(RawGamepadState baseline, RawGamepadState current, out bool ambiguous)
        {
            ambiguous = false;
            int best = -1;
            double bestDelta = AxisDelta;
            for (int i = 0; i < current.Axes.Count; i++)
            {
                double before = baseline.Axes[i], after = current.Axes[i];
                if (!double.IsFinite(before) || !double.IsFinite(after)) continue;
                double delta = Math.Abs(after - before);
                if (delta < bestDelta) continue;
                if (best >= 0 && delta == bestDelta)
                {
                    ambiguous = true;
                    continue;
                }
                best = i;
                bestDelta = delta;
                ambiguous = false;
            }
            // Equal strongest motion does not distinguish an intended axis;
            // waiting for another sample is safer than binding by raw index.
            if (best < 0 || ambiguous) return default;
            double rest = baseline.Axes[best];
            return new(DetectedKind.Axis, best, current.Axes[best] >= rest ? 1 : -1, rest);
        }

        /// <summary>The stable-reading rule: the same control (kind, index and direction) on consecutive reads.</summary>
        public static bool SameControl(DetectedControl a, DetectedControl b) =>
            a.Kind == b.Kind && a.Index == b.Index && a.Direction == b.Direction;

        /// <summary>Stick Y: pushing the stick UP on a normal HID pad lowers the value, which is what "inverted" means in the mapping.</summary>
        public static bool StickUpNeedsInvert(DetectedControl up) => up.Direction < 0;

        /// <summary>Writes a detected trigger. An axis clears the button alternative and reads its rest value to pick the range
        /// (about -1 = signed, about 0 = unsigned); a button clears the axis.</summary>
        public static void ApplyTrigger(PadMapping mapping, bool left, DetectedControl found)
        {
            if (found.Kind == DetectedKind.Axis)
            {
                bool inverted = found.Direction < 0;
                bool signed = (inverted ? -found.Rest : found.Rest) < -0.5;
                if (left)
                {
                    mapping.LeftTriggerAxis = found.Index;
                    mapping.LeftTriggerButton = null;
                    mapping.LeftTriggerAxisIsSigned = signed;
                    mapping.InvertLeftTriggerAxis = inverted;
                }
                else
                {
                    mapping.RightTriggerAxis = found.Index;
                    mapping.RightTriggerButton = null;
                    mapping.RightTriggerAxisIsSigned = signed;
                    mapping.InvertRightTriggerAxis = inverted;
                }
            }
            else if (found.Kind == DetectedKind.Button)
            {
                if (left)
                {
                    mapping.LeftTriggerButton = found.Index;
                    mapping.LeftTriggerAxis = null;
                    mapping.LeftTriggerAxisIsSigned = null;
                    mapping.InvertLeftTriggerAxis = false;
                }
                else
                {
                    mapping.RightTriggerButton = found.Index;
                    mapping.RightTriggerAxis = null;
                    mapping.RightTriggerAxisIsSigned = null;
                    mapping.InvertRightTriggerAxis = false;
                }
            }
        }

        public static ushort DpadBit(DpadDirection d) => d switch
        {
            DpadDirection.Up => Xbox360Report.DpadUp,
            DpadDirection.Down => Xbox360Report.DpadDown,
            DpadDirection.Left => Xbox360Report.DpadLeft,
            _ => Xbox360Report.DpadRight
        };

        // The mapper does not learn a hat order: it interprets Windows positions canonically.
        // A diagonal has two bits, so it cannot satisfy a one-direction prompt.
        internal static bool IsExactDpadHat(DpadDirection requested, DetectedControl found) =>
            found.Kind == DetectedKind.Hat && found.Index == found.Direction &&
            Enum.IsDefined(requested) && GenericPadMapper.HatToDpad(found.Direction) == DpadBit(requested);

        internal static string DpadGlyph(DpadDirection requested) => requested switch
        {
            DpadDirection.Up => "↑",
            DpadDirection.Down => "↓",
            DpadDirection.Left => "←",
            DpadDirection.Right => "→",
            _ => string.Empty
        };

        /// <summary>Writes one detected D-pad direction. Returns true when the whole D-pad is now known (a hat covers all four
        /// directions at once), so the wizard can skip the remaining directions.</summary>
        public static bool ApplyDpad(PadMapping mapping, DpadDirection direction, DetectedControl found)
        {
            switch (found.Kind)
            {
                case DetectedKind.Hat:
                    if (!IsExactDpadHat(direction, found)) return false;
                    mapping.HatIsDpad = true;
                    mapping.HatTarget = PadHatTarget.Dpad;
                    mapping.DpadXAxis = null;
                    mapping.DpadYAxis = null;
                    RemoveDpadButtons(mapping);
                    return true;
                case DetectedKind.Axis:
                    {
                        mapping.HatIsDpad = false;
                        bool vertical = direction is DpadDirection.Up or DpadDirection.Down;
                        // A digital axis represents both directions on the plane.
                        // Retire old button paths on that plane, not on the other one.
                        RemoveDpadButtons(mapping, DpadPlaneMask(vertical));
                        // Positive means Right / Down by definition, so a positive reading for Up or Left is an inversion.
                        bool positiveIsOpposite = direction is DpadDirection.Up or DpadDirection.Left;
                        bool invert = positiveIsOpposite ? found.Direction > 0 : found.Direction < 0;
                        if (vertical) { mapping.DpadYAxis = found.Index; mapping.InvertDpadY = invert; }
                        else { mapping.DpadXAxis = found.Index; mapping.InvertDpadX = invert; }
                        return false;
                    }
                case DetectedKind.Button:
                    {
                        mapping.HatIsDpad = false;
                        ushort bit = DpadBit(direction);
                        // A relearn replaces this control. Keeping the old key would
                        // also make the editor's first matching key hide the new one.
                        RemoveDpadButtons(mapping, bit);
                        mapping.Buttons[found.Index] = bit;
                        return false;
                    }
            }
            return false;
        }

        private static ushort DpadPlaneMask(bool vertical) => vertical
            ? (ushort)(Xbox360Report.DpadUp | Xbox360Report.DpadDown)
            : (ushort)(Xbox360Report.DpadLeft | Xbox360Report.DpadRight);

        private static void RemoveDpadButtons(PadMapping mapping,
            ushort mask = Xbox360Report.DpadUp | Xbox360Report.DpadDown | Xbox360Report.DpadLeft | Xbox360Report.DpadRight)
        {
            var remove = new List<int>();
            foreach (var (index, bit) in mapping.Buttons)
                if ((bit & mask) != 0) remove.Add(index);
            foreach (int i in remove) mapping.Buttons.Remove(i);
        }

        /// <summary>The starting point for a pad without a preset: the generic HID layout built from the counts the device reports.</summary>
        public static PadMappingPreset? GenericStart(string name, ushort vendorId, ushort productId, int buttons, int axes, int hats)
        {
            if (!GenericRawPadMapping.TryBuild(buttons, axes, hats, out PadMapping? mapping, out string description) || mapping is null)
                return null;
            return new PadMappingPreset("generic", name, vendorId, productId, description, mapping, false)
            {
                Note = "Unverified generic layout - confirm every control in the guided mapping."
            };
        }
    }
}
