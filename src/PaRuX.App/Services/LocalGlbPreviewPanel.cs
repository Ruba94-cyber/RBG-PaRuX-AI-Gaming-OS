using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace PaRuX.Services;

/// <summary>One native geometry-only control for local GLB inspection in Chat and Settings.</summary>
internal static class LocalGlbPreviewPanel
{
    internal static StackPanel Create(PrintableStlViewport scene, Func<string, string, string> translate,
        string automationPrefix)
    {
        const int width = 420, height = 288;
        var bitmap = new WriteableBitmap(width, height);
        var frame = new byte[width * height * 4];
        var image = new Image { Width = width, Height = height, Source = bitmap, Stretch = Stretch.Fill };
        AutomationProperties.SetAutomationId(image, automationPrefix + "_Viewport");
        AutomationProperties.SetName(image, translate("Interactive GLB wireframe", "Anteprima GLB interattiva a reticolo"));
        var viewport = new Viewbox { MaxWidth = width, MaxHeight = height, Stretch = Stretch.Uniform, Child = image };
        var yaw = Control("_Rotation", "Rotation", "Rotazione", -180, 180, 35, 1);
        var pitch = Control("_Tilt", "Tilt", "Inclinazione", -89, 89, 55, 1);
        var zoom = Control("_Zoom", "Zoom", "Zoom", 0.65, 2.5, 1, 0.05);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var top = new Button { Content = translate("Top view", "Vista dall’alto") };
        var reset = new Button { Content = translate("Reset view", "Reimposta vista") };
        var move = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = translate("Move view", "Sposta vista") };
        AutomationProperties.SetAutomationId(move, automationPrefix + "_MoveView");
        AutomationProperties.SetHelpText(move, translate("Turn on, then drag the model or use arrow keys here.",
            "Attiva, poi trascina il modello o usa qui i tasti freccia."));
        buttons.Children.Add(reset); buttons.Children.Add(top); buttons.Children.Add(move);
        var result = new StackPanel { Spacing = 8, MaxWidth = width };
        result.Children.Add(viewport);
        result.Children.Add(buttons);
        result.Children.Add(yaw); result.Children.Add(pitch); result.Children.Add(zoom);
        result.Children.Add(new TextBlock
        {
            Text = translate("Drag to rotate or turn on Move view to pan. Geometry only.",
                "Trascina per ruotare oppure attiva Sposta vista. Solo geometria."),
            TextWrapping = TextWrapping.Wrap
        });
        bool pending = false;
        uint? pointer = null;
        Point previous = default;
        Vector2 pan = default;
        bool movingPointer = false;
        yaw.ValueChanged += (_, _) => Invalidate();
        pitch.ValueChanged += (_, _) => Invalidate();
        zoom.ValueChanged += (_, _) => Invalidate();
        top.Click += (_, _) => { yaw.Value = 0; pitch.Value = 0; };
        reset.Click += (_, _) => { yaw.Value = 35; pitch.Value = 55; zoom.Value = 1; pan = default; Invalidate(); };
        move.PreviewKeyDown += (_, e) =>
        {
            if (move.IsChecked != true || !LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;
            MoveView(delta);
            e.Handled = true;
        };
        image.PointerPressed += (_, e) =>
        {
            if (pointer.HasValue || !image.CapturePointer(e.Pointer)) return;
            pointer = e.Pointer.PointerId;
            movingPointer = move.IsChecked == true;
            previous = e.GetCurrentPoint(image).Position;
            e.Handled = true;
        };
        image.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            var at = e.GetCurrentPoint(image).Position;
            if (movingPointer) MoveView(new((float)(at.X - previous.X), (float)(at.Y - previous.Y)));
            else
            {
                yaw.Value = (((yaw.Value + (at.X - previous.X) * 0.5 + 180) % 360 + 360) % 360) - 180;
                pitch.Value = Math.Clamp(pitch.Value - (at.Y - previous.Y) * 0.5, pitch.Minimum, pitch.Maximum);
            }
            previous = at;
            e.Handled = true;
        };
        image.PointerReleased += EndDrag;
        image.PointerCanceled += EndDrag;
        image.PointerCaptureLost += EndDrag;
        image.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(image).Properties.MouseWheelDelta;
            if (delta == 0) return;
            zoom.Value = Math.Clamp(zoom.Value * (delta > 0 ? 1.1 : 1 / 1.1), zoom.Minimum, zoom.Maximum);
            e.Handled = true;
        };
        Draw();
        return result;

        Slider Control(string id, string en, string it, double min, double max, double value, double step)
        {
            var control = new Slider { Header = translate(en, it), Minimum = min, Maximum = max, Value = value, StepFrequency = step };
            AutomationProperties.SetAutomationId(control, automationPrefix + id);
            return control;
        }

        void EndDrag(object sender, PointerRoutedEventArgs e)
        {
            if (pointer != e.Pointer.PointerId) return;
            pointer = null;
            image.ReleasePointerCapture(e.Pointer);
        }

        void Invalidate()
        {
            if (pending) return;
            pending = result.DispatcherQueue.TryEnqueue(() => { pending = false; if (result.IsLoaded) Draw(); });
        }

        void MoveView(Vector2 delta)
        {
            pan = PrintableStlViewport.ClampPan(width, height, pan + delta);
            Invalidate();
        }

        void Draw()
        {
            scene.RenderInto(frame, width, height, (float)yaw.Value, (float)pitch.Value, (float)zoom.Value, pan);
            using Stream pixels = bitmap.PixelBuffer.AsStream();
            pixels.Write(frame, 0, frame.Length);
            bitmap.Invalidate();
        }
    }
}
