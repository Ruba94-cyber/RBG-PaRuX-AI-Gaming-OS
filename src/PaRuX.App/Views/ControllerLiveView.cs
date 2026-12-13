using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Read-only live picture of one physical controller: raw axis-pair circles, every button as a chip with a readable pressed state, the
    /// axes as bars, the first raw switch, and a caption naming the control that just moved (so its index can be typed into the mapping boxes).
    /// It only reads the device; nothing is sent to games and no virtual pad is created. Reading stops when <see cref="Stop"/> is
    /// called or the view leaves the visual tree.
    /// </summary>
    internal sealed class ControllerLiveView : StackPanel
    {
        private const double StickSize = 96;
        private static readonly Windows.UI.Color Idle = Windows.UI.Color.FromArgb(0x33, 0x80, 0x80, 0x80);
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
        private readonly Ellipse _firstAxesDot = Dot(), _secondAxesDot = Dot();
        private readonly TextBlock _firstAxesCaption = AxisCaption(), _secondAxesCaption = AxisCaption();
        private readonly StackPanel _firstAxesPanel, _secondAxesPanel;
        private readonly WrapRowPanel _buttonsPanel = new();
        private readonly List<ButtonChip> _chips = new();
        private sealed class ButtonChip(Border border, TextBlock caption)
        {
            internal Border Border { get; } = border;
            internal TextBlock Caption { get; } = caption;
            internal bool? Pressed { get; set; }
        }
        private readonly StackPanel _axisBars = new() { Spacing = 2 };
        private readonly List<ProgressBar> _bars = new();
        private readonly TextBlock _changed = new() { Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _rawSwitch = new() { Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        private WindowsRawGamepadSource? _source;
        private IReadOnlyList<string?>? _buttonLabels;
        private bool[]? _previousButtons;
        private double[]? _previousAxes;
        private int? _previousSwitchPosition;

        public ControllerLiveView()
        {
            Spacing = 8;
            AutomationProperties.SetAutomationId(this, "GameDevices_RawLive_View");
            var pairs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            _firstAxesPanel = AxisPairPlot(_firstAxesDot, _firstAxesCaption, "GameDevices_RawLive_Axes01_Text");
            _secondAxesPanel = AxisPairPlot(_secondAxesDot, _secondAxesCaption, "GameDevices_RawLive_Axes23_Text");
            pairs.Children.Add(_firstAxesPanel);
            pairs.Children.Add(_secondAxesPanel);
            Children.Add(pairs);
            Children.Add(_buttonsPanel);
            Children.Add(_axisBars);
            AutomationProperties.SetAutomationId(_rawSwitch, "GameDevices_RawLive_Switch_Text");
            Children.Add(_rawSwitch);
            AutomationProperties.SetAutomationId(_changed, "GameDevices_RawLive_Changed_Text");
            Children.Add(_changed);
            _timer.Tick += (_, _) => Poll();
            Unloaded += (_, _) => Stop();
        }

        private static bool IsItalian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";

        private static string T(string en, string it) => IsItalian ? it : en;

        private static Ellipse Dot() => new() { Width = 14, Height = 14, Fill = new SolidColorBrush(Colors.OrangeRed) };

        private static TextBlock AxisCaption() => new()
        {
            FontSize = 12, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center
        };

        private static StackPanel AxisPairPlot(Ellipse dot, TextBlock caption, string automationId)
        {
            var canvas = new Canvas { Width = StickSize, Height = StickSize };
            canvas.Children.Add(new Ellipse { Width = StickSize, Height = StickSize, Stroke = new SolidColorBrush(Colors.Gray), StrokeThickness = 1.5 });
            canvas.Children.Add(dot);
            Canvas.SetLeft(dot, (StickSize - 14) / 2);
            Canvas.SetTop(dot, (StickSize - 14) / 2);
            var panel = new StackPanel { Spacing = 2, Visibility = Visibility.Collapsed };
            panel.Children.Add(canvas);
            AutomationProperties.SetAutomationId(caption, automationId);
            panel.Children.Add(caption);
            return panel;
        }

        public bool Start(string? deviceId)
        {
            Stop();
            _source = string.IsNullOrWhiteSpace(deviceId) ? null : WindowsRawGamepadSource.TryOpen(deviceId);
            if (_source is null)
            {
                _changed.Text = T("The controller is not available.", "Il controller non è disponibile.");
                return false;
            }
            _buttonLabels = _source.ReadButtonLabels(IsItalian);
            ShowAxisPair(_firstAxesPanel, _firstAxesCaption, 0, _source.AxisCount);
            ShowAxisPair(_secondAxesPanel, _secondAxesCaption, 2, _source.AxisCount);
            _previousButtons = null;
            _previousAxes = null;
            _changed.Text = T("Press a button or move an analog control to see its raw index. A name appears only when known.",
                              "Premi un pulsante o muovi un controllo analogico per vedere il suo indice grezzo. Il nome appare solo se noto.");
            _timer.Start();
            return true;
        }

        public void Stop()
        {
            _timer.Stop();
            _source = null;
            _buttonLabels = null;
            _chips.Clear();
            _buttonsPanel.Children.Clear();
            _bars.Clear();
            _axisBars.Children.Clear();
            _rawSwitch.Text = string.Empty;
            AutomationProperties.SetName(_rawSwitch, string.Empty);
            _previousSwitchPosition = null;
            _firstAxesPanel.Visibility = Visibility.Collapsed;
            _secondAxesPanel.Visibility = Visibility.Collapsed;
            Move(_firstAxesDot, (0, 0));
            Move(_secondAxesDot, (0, 0));
        }

        private void Poll()
        {
            if (_source is not { } source || !source.TryRead(out var state) || state is null)
            {
                Stop();
                _changed.Text = T("The controller was disconnected.", "Il controller è stato scollegato.");
                return;
            }
            bool[] buttons = state.Buttons.ToArray();
            double[] axes = state.Axes.ToArray();
            EnsureControls(buttons.Length, axes.Length);
            UpdateButtonStates(buttons);
            if (_firstAxesPanel.Visibility == Visibility.Visible)
                Move(_firstAxesDot, ControllerLiveModel.StickPoint(axes, 0));
            if (_secondAxesPanel.Visibility == Visibility.Visible)
                Move(_secondAxesDot, ControllerLiveModel.StickPoint(axes, 2));
            for (int i = 0; i < axes.Length && i < _bars.Count; i++) _bars[i].Value = (axes[i] + 1) * 50;
            bool hasSwitch = source.HasRawSwitch;
            int? switchPosition = hasSwitch ? source.FirstRawSwitchPosition : null;
            // Do not repeatedly announce the same position while polling.
            if (switchPosition != _previousSwitchPosition || _rawSwitch.Text.Length == 0)
            {
                _rawSwitch.Text = ControllerLiveModel.RawSwitchCaption(hasSwitch, switchPosition, IsItalian, visual: true);
                AutomationProperties.SetName(_rawSwitch, ControllerLiveModel.RawSwitchCaption(hasSwitch, switchPosition, IsItalian));
            }
            string? changed = ControllerLiveModel.DescribeChange(_previousButtons, _previousAxes, buttons, axes,
                buttonLabels: _buttonLabels, italian: IsItalian,
                previousSwitchPosition: _previousSwitchPosition, switchPosition: switchPosition);
            if (changed is not null) _changed.Text = T("Last control touched: ", "Ultimo controllo toccato: ") + changed;
            _previousButtons = buttons;
            _previousAxes = axes;
            _previousSwitchPosition = switchPosition;
        }

        private static void ShowAxisPair(StackPanel panel, TextBlock caption, int firstAxis, int axisCount)
        {
            string? label = ControllerLiveModel.RawAxisPairCaption(firstAxis, axisCount, IsItalian);
            caption.Text = label ?? string.Empty;
            panel.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private static void Move(Ellipse dot, (double X, double Y) p)
        {
            double travel = (StickSize - 14) / 2;
            Canvas.SetLeft(dot, travel + p.X * travel);
            Canvas.SetTop(dot, travel + p.Y * travel);
        }

        private void UpdateButtonStates(bool[] buttons)
        {
            for (int i = 0; i < buttons.Length && i < _chips.Count; i++)
            {
                ButtonChip chip = _chips[i];
                bool pressed = buttons[i];
                if (chip.Pressed == pressed) continue;
                chip.Pressed = pressed;
                var caption = ControllerLiveModel.ButtonStateCaption(i, _buttonLabels, pressed, IsItalian);
                chip.Caption.Text = caption.Visual;
                // Put the name and ID on the actual TextBlock automation peer,
                // not its decorative border. Do not make 32 live regions.
                AutomationProperties.SetName(chip.Caption, caption.Automation);
                chip.Border.Background = new SolidColorBrush(pressed ? Colors.OrangeRed : Idle);
            }
        }

        private void EnsureControls(int buttonCount, int axisCount)
        {
            int shownButtons = Math.Min(buttonCount, ControllerLiveModel.VisibleButtonCount);
            while (_chips.Count > shownButtons)
            {
                _chips.RemoveAt(_chips.Count - 1);
                _buttonsPanel.Children.RemoveAt(_buttonsPanel.Children.Count - 1);
            }
            while (_chips.Count < shownButtons)
            {
                var caption = new TextBlock
                {
                    FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetAutomationId(caption,
                    "GameDevices_RawLive_Button_" + _chips.Count.ToString(CultureInfo.InvariantCulture) + "_Text");
                var chip = new Border
                {
                    MinWidth = 30, Height = 24, Padding = new Thickness(4, 0, 4, 0), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 4, 4),
                    Background = new SolidColorBrush(Idle),
                    Child = caption,
                };
                _chips.Add(new ButtonChip(chip, caption));
                _buttonsPanel.Children.Add(chip);
            }
            while (_bars.Count < Math.Min(axisCount, 12))
            {
                var bar = new ProgressBar { Minimum = 0, Maximum = 100, Width = 220, Height = 6 };
                int index = _bars.Count;
                AutomationProperties.SetName(bar, T("Axis ", "Asse ") + index);
                _bars.Add(bar);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new TextBlock { Text = T("Axis ", "Asse ") + index, FontSize = 11, Width = 52, Opacity = 0.7 });
                row.Children.Add(bar);
                _axisBars.Children.Add(row);
            }
        }
    }
}
