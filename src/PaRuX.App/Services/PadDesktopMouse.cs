using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services
{
    /// <summary>
    /// Desktop-mode mouse settings for a controller. Left stick moves the cursor, right stick scrolls.
    /// Button fields are Xbox360Report bit masks; 0 leaves that click unbound.
    /// </summary>
    public sealed record PadDesktopMouseSettings(
        bool Enabled = false,
        double Deadzone = 0.18,
        double MaxSpeedPxPerSec = 1400,
        double Exponent = 2.0,
        double ScrollLinesPerSec = 12,
        ushort LeftClickButton = Xbox360Report.A,
        ushort RightClickButton = Xbox360Report.B,
        ushort MiddleClickButton = 0)
    {
        /// <summary>Clamps every numeric value to its safe range. NaN falls back to the default.</summary>
        public PadDesktopMouseSettings Normalized() => this with
        {
            Deadzone = Bound(Deadzone, 0.05, 0.6, 0.18),
            MaxSpeedPxPerSec = Bound(MaxSpeedPxPerSec, 100, 5000, 1400),
            Exponent = Bound(Exponent, 1.0, 3.5, 2.0),
            ScrollLinesPerSec = Bound(ScrollLinesPerSec, 1, 60, 12),
        };

        private static double Bound(double value, double min, double max, double fallback) =>
            double.IsNaN(value) ? fallback : Math.Clamp(value, min, max);
    }

    public enum PadMouseButton { Left = 0, Right = 1, Middle = 2 }

    /// <summary>One pointer action produced by a step. The closed set is the nested records below.</summary>
    public abstract record PadMouseOutput
    {
        private PadMouseOutput() { }

        /// <summary>Relative cursor movement in pixels.</summary>
        public sealed record Move(int Dx, int Dy) : PadMouseOutput;

        /// <summary>Button edge. Down=true on press, false on release.</summary>
        public sealed record Button(PadMouseButton Which, bool Down) : PadMouseOutput;

        /// <summary>Wheel movement in WHEEL_DELTA (120) units. Positive is up or right.</summary>
        public sealed record Wheel(int Delta, bool Horizontal) : PadMouseOutput;
    }

    /// <summary>
    /// Pure controller-to-mouse translation. No Win32 calls, so it is unit-testable.
    /// Stick up is cursor up and stick up is scroll up. Fractional pixels and lines carry between steps.
    /// </summary>
    public sealed class PadDesktopMouseEngine
    {
        private const double MaxElapsedMs = 100;
        private const int WheelDelta = 120;
        private const double FullAxis = 32767.0;

        private readonly PadDesktopMouseSettings _settings;
        private readonly ushort[] _masks;      // indexed by PadMouseButton
        private readonly bool[] _down = new bool[3];
        private readonly bool[] _ignored = new bool[3];
        private bool _armPending = true;
        private double _moveX, _moveY, _scrollV, _scrollH;

        public PadDesktopMouseEngine(PadDesktopMouseSettings? settings = null)
        {
            _settings = (settings ?? new PadDesktopMouseSettings()).Normalized();
            _masks = new[] { _settings.LeftClickButton, _settings.RightClickButton, _settings.MiddleClickButton };
        }

        /// <summary>
        /// Advances one frame. elapsedMs is clamped to 0..100 so a stalled frame cannot jump the cursor.
        /// While disabled, any held button is released and the engine re-arms.
        /// </summary>
        public IReadOnlyList<PadMouseOutput> Step(Xbox360Report report, double elapsedMs)
        {
            if (!_settings.Enabled)
            {
                var releases = ReleaseHeld();
                ClearMotion();
                _armPending = true;
                return releases;
            }

            double dt = double.IsFinite(elapsedMs) ? Math.Clamp(elapsedMs, 0, MaxElapsedMs) : 0;
            double seconds = dt / 1000.0;
            var outputs = new List<PadMouseOutput>(4);
            ushort buttons = report.Buttons;

            // Buttons already held when the engine armed are ignored until released.
            if (_armPending)
            {
                for (int i = 0; i < 3; i++) _ignored[i] = IsPressed(buttons, _masks[i]);
                _armPending = false;
            }

            // Cursor: left stick, Y inverted because XInput up is positive and screen up is negative.
            var (lx, ly, lc) = Shape(report.LeftX, report.LeftY);
            if (lc > 0)
            {
                _moveX += lx * lc * _settings.MaxSpeedPxPerSec * seconds;
                _moveY += -ly * lc * _settings.MaxSpeedPxPerSec * seconds;
            }
            else
            {
                _moveX = 0;
                _moveY = 0;
            }

            int dx = (int)Math.Truncate(_moveX);
            int dy = (int)Math.Truncate(_moveY);
            _moveX -= dx;
            _moveY -= dy;
            if (dx != 0 || dy != 0) outputs.Add(new PadMouseOutput.Move(dx, dy));

            // Buttons: edge-triggered, emitted after the move in the same step.
            for (int i = 0; i < 3; i++)
            {
                bool pressed = IsPressed(buttons, _masks[i]);
                if (_ignored[i])
                {
                    if (!pressed) _ignored[i] = false;
                    continue;
                }
                if (pressed == _down[i]) continue;
                _down[i] = pressed;
                outputs.Add(new PadMouseOutput.Button((PadMouseButton)i, pressed));
            }

            // Scroll: right stick, accumulated in lines, emitted as whole WHEEL_DELTA multiples.
            var (rx, ry, rc) = Shape(report.RightX, report.RightY);
            if (rc > 0)
            {
                _scrollV += ry * rc * _settings.ScrollLinesPerSec * seconds;
                _scrollH += rx * rc * _settings.ScrollLinesPerSec * seconds;
            }
            else
            {
                _scrollV = 0;
                _scrollH = 0;
            }

            int lines = (int)Math.Truncate(_scrollV);
            _scrollV -= lines;
            if (lines != 0) outputs.Add(new PadMouseOutput.Wheel(lines * WheelDelta, false));

            int hLines = (int)Math.Truncate(_scrollH);
            _scrollH -= hLines;
            if (hLines != 0) outputs.Add(new PadMouseOutput.Wheel(hLines * WheelDelta, true));

            return outputs;
        }

        /// <summary>Releases every held button and clears accumulators. The next Step re-arms the held-at-arm guard.</summary>
        public IReadOnlyList<PadMouseOutput> Reset()
        {
            var releases = ReleaseHeld();
            ClearMotion();
            _armPending = true;
            return releases;
        }

        /// <summary>Same as Reset. Call it on a mode switch, so buttons held across the switch cannot click.</summary>
        public IReadOnlyList<PadMouseOutput> Rearm() => Reset();

        private static bool IsPressed(ushort buttons, ushort mask) => mask != 0 && (buttons & mask) == mask;

        // Returns a unit direction (X, Y; Y up is positive) and a response-curve magnitude in 0..1.
        // Zero inside the radial deadzone.
        private (double X, double Y, double Curve) Shape(short rawX, short rawY)
        {
            double x = Math.Clamp(rawX / FullAxis, -1, 1);
            double y = Math.Clamp(rawY / FullAxis, -1, 1);
            double magnitude = Math.Sqrt(x * x + y * y);
            double deadzone = _settings.Deadzone;
            if (magnitude <= deadzone) return (0, 0, 0);
            double scaled = Math.Min(1.0, (magnitude - deadzone) / (1.0 - deadzone));
            double curve = Math.Pow(scaled, _settings.Exponent);
            return (x / magnitude, y / magnitude, curve);
        }

        private List<PadMouseOutput> ReleaseHeld()
        {
            var releases = new List<PadMouseOutput>(3);
            for (int i = 0; i < 3; i++)
            {
                if (!_down[i]) continue;
                _down[i] = false;
                releases.Add(new PadMouseOutput.Button((PadMouseButton)i, false));
            }
            return releases;
        }

        private void ClearMotion()
        {
            _moveX = _moveY = _scrollV = _scrollH = 0;
        }
    }

    /// <summary>Applies one step's outputs to the pointer. The seam keeps Win32 out of the engine.</summary>
    public interface IPadMouseInjector
    {
        void Apply(IReadOnlyList<PadMouseOutput> outputs);
    }

    /// <summary>
    /// Real injector: one SendInput call per step. Lets the coordinator see how many events Windows accepted.
    /// Windows can block input, for example into a higher-integrity window.
    /// </summary>
    public sealed class SendInputPadMouseInjector : IPadMouseInjector
    {
        private const uint InputMouse = 0;
        private const uint MouseEventfMove = 0x0001;
        private const uint MouseEventfLeftDown = 0x0002;
        private const uint MouseEventfLeftUp = 0x0004;
        private const uint MouseEventfRightDown = 0x0008;
        private const uint MouseEventfRightUp = 0x0010;
        private const uint MouseEventfMiddleDown = 0x0020;
        private const uint MouseEventfMiddleUp = 0x0040;
        private const uint MouseEventfWheel = 0x0800;
        private const uint MouseEventfHWheel = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        /// <summary>Events Windows inserted in the last Apply. Zero with outputs present means the input was blocked.</summary>
        public uint LastInserted { get; private set; }

        public void Apply(IReadOnlyList<PadMouseOutput> outputs)
        {
            ArgumentNullException.ThrowIfNull(outputs);
            if (outputs.Count == 0)
            {
                LastInserted = 0;
                return;
            }

            var inputs = new List<INPUT>(outputs.Count);
            foreach (PadMouseOutput output in outputs)
            {
                switch (output)
                {
                    case PadMouseOutput.Move m:
                        inputs.Add(Mouse(m.Dx, m.Dy, 0, MouseEventfMove));
                        break;
                    case PadMouseOutput.Button b:
                        inputs.Add(Mouse(0, 0, 0, ButtonFlags(b.Which, b.Down)));
                        break;
                    case PadMouseOutput.Wheel w:
                        inputs.Add(Mouse(0, 0, unchecked((uint)w.Delta), w.Horizontal ? MouseEventfHWheel : MouseEventfWheel));
                        break;
                }
            }

            INPUT[] array = inputs.ToArray();
            LastInserted = SendInput((uint)array.Length, array, Marshal.SizeOf<INPUT>());
        }

        private static INPUT Mouse(int dx, int dy, uint mouseData, uint flags) => new INPUT
        {
            type = InputMouse,
            u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = mouseData, dwFlags = flags } },
        };

        private static uint ButtonFlags(PadMouseButton which, bool down) => which switch
        {
            PadMouseButton.Left => down ? MouseEventfLeftDown : MouseEventfLeftUp,
            PadMouseButton.Right => down ? MouseEventfRightDown : MouseEventfRightUp,
            _ => down ? MouseEventfMiddleDown : MouseEventfMiddleUp,
        };
    }
}
