namespace PaRuX.Contracts;

/// <summary>Which button of an open dialog a gamepad should land on.</summary>
public enum ConsoleDialogButton { None, Primary, Secondary, Close }

/// <summary>Pure rules for operating dialogs and sliders from a gamepad in Console/TV mode (no WinUI, deterministic tests).</summary>
public static class ConsolePadOverlayPolicy
{
    /// <summary>
    /// Chooses the button to focus when a dialog is open and the pad focus is not inside it. The dialog's own default wins when that
    /// button exists; otherwise the SAFE button is preferred (Close/Cancel, then Primary, then Secondary), so a destructive
    /// confirmation that did not state a default is never one accidental A press away from confirming.
    /// </summary>
    public static ConsoleDialogButton PickDialogButton(ConsoleDialogButton declaredDefault, bool hasPrimary, bool hasSecondary, bool hasClose)
    {
        bool Has(ConsoleDialogButton b) => b switch
        {
            ConsoleDialogButton.Primary => hasPrimary,
            ConsoleDialogButton.Secondary => hasSecondary,
            ConsoleDialogButton.Close => hasClose,
            _ => false
        };
        if (Has(declaredDefault)) return declaredDefault;
        if (hasClose) return ConsoleDialogButton.Close;
        if (hasPrimary) return ConsoleDialogButton.Primary;
        if (hasSecondary) return ConsoleDialogButton.Secondary;
        return ConsoleDialogButton.None;
    }

    /// <summary>Keep a coarse controller step on the native Slider grid while limiting wide ranges to about 100 presses.</summary>
    public static double CoarseSliderStep(double minimum, double maximum, double nativeStep)
    {
        double range = Math.Abs(maximum - minimum);
        if (!double.IsFinite(range) || range == 0) return 0;
        double target = range / 100;
        if (!double.IsFinite(nativeStep) || nativeStep <= 0) return target;
        if (nativeStep >= target) return nativeStep;
        double multiplier = Math.Ceiling(target / nativeStep);
        double coarse = multiplier * nativeStep;
        return double.IsFinite(coarse) && coarse > 0 ? coarse : target;
    }

    /// <summary>
    /// Move to the adjacent step-grid point in the requested direction, treating both endpoints as valid stops
    /// even when the maximum is off-grid. A zero or invalid step uses one hundredth of the range.
    /// </summary>
    public static double NextSliderValue(double value, double minimum, double maximum, double step, int direction)
    {
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum)) return double.IsFinite(value) ? value : 0;
        if (maximum < minimum) (minimum, maximum) = (maximum, minimum);
        double current = double.IsNaN(value) ? minimum : Math.Clamp(value, minimum, maximum);
        double range = maximum - minimum;
        if (direction == 0 || range <= 0 || !double.IsFinite(range)) return current;
        if (!double.IsFinite(step) || step <= 0)
            step = range / 100;
        if (step <= 0 || step >= range) return direction > 0 ? maximum : minimum;

        double index = (current - minimum) / step;
        if (!double.IsFinite(index)) return current;
        double nearest = Math.Round(index);
        // For decimal steps like .1, accept an index a few representable values from an
        // integer as already on-grid. Do not absorb a meaningful fraction of a step.
        double tolerance = Math.Min(1e-6, 4 * (Math.BitIncrement(index) - index));
        if (Math.Abs(nearest - index) <= tolerance) index = nearest;

        double neighbor = direction > 0 ? Math.Floor(index) + 1 : Math.Ceiling(index) - 1;
        double next = Math.Clamp(minimum + neighbor * step, minimum, maximum);
        // Sub-resolution grids can yield an identical double; never move the opposite way.
        return direction > 0 ? Math.Max(next, current) : Math.Min(next, current);
    }
}
