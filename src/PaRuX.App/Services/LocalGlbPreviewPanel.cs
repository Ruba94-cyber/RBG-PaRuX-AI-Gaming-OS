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
using Camera = PaRuX.Services.LocalGlbPreviewCamera;

namespace PaRuX.Services;

/// <summary>One native geometry-only control for local GLB inspection in Chat and Settings.</summary>
internal static class LocalGlbPreviewPanel
{
    internal sealed record PreviewControl(StackPanel Panel, Func<Camera> ReadCamera, Action<Camera> ApplyCamera);

    internal static StackPanel Create(PrintableStlViewport scene, Func<string, string, string> translate,
        string automationPrefix) => CreateInteractive(scene, translate, automationPrefix).Panel;

    internal static PreviewControl CreateInteractive(PrintableStlViewport scene, Func<string, string, string> translate,
        string automationPrefix, PrintableStlViewport? comparisonOriginal = null, Camera? initialCamera = null,
        Func<bool>? ownsPreview = null)
    {
        const int width = 420, height = 288;
        Camera start = initialCamera ?? Camera.Default;
        var bitmap = new WriteableBitmap(width, height);
        var frame = new byte[width * height * 4];
        var image = new Image { Width = width, Height = height, Source = bitmap, Stretch = Stretch.Fill };
        AutomationProperties.SetAutomationId(image, automationPrefix + "_Viewport");
        AutomationProperties.SetName(image, translate("Interactive GLB wireframe", "Anteprima GLB interattiva a reticolo"));
        var viewport = new Viewbox { MaxWidth = width, MaxHeight = height, Stretch = Stretch.Uniform, Child = image };
        var yaw = Control("_Rotation", "Rotation", "Rotazione", -180, 180, start.Yaw, 1);
        var pitch = Control("_Tilt", "Tilt", "Inclinazione", -89, 89, start.Pitch, 1);
        var zoom = Control("_Zoom", "Zoom", "Zoom", 0.65, 2.5, start.Zoom, 0.05);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var view = new ComboBox { Header = translate("View direction", "Direzione di vista") };
        foreach (string label in new[] { translate("Free orbit", "Orbita libera"), translate("Top view", "Vista dall’alto"),
            translate("Front view", "Vista frontale"), translate("Side view", "Vista laterale"),
            translate("Bottom view", "Vista dal basso"), translate("Rear view", "Vista posteriore"),
            translate("Opposite side view", "Vista laterale opposta") })
            view.Items.Add(label);
        view.SelectedIndex = start.Direction;
        yaw.IsEnabled = pitch.IsEnabled = start.Direction == 0;
        AutomationProperties.SetAutomationId(view, automationPrefix + "_ViewDirection");
        AutomationProperties.SetHelpText(view, translate(
            "Inspect each axis from either side. Top and bottom look along GLB Y, front and rear show X/Y, and the side views show Z/Y. Free orbit lets you rotate by dragging.",
            "Ispeziona ogni asse da entrambi i lati. Alto e basso guardano lungo Y del GLB, fronte e retro mostrano X/Y e le viste laterali mostrano Z/Y. Con Orbita libera puoi ruotare trascinando."));
        var reset = new Button { Content = translate("Reset view", "Reimposta vista") };
        var move = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = translate("Move view", "Sposta vista") };
        AutomationProperties.SetAutomationId(move, automationPrefix + "_MoveView");
        AutomationProperties.SetHelpText(move, translate("Turn on, then drag the model or use arrow keys here.",
            "Attiva, poi trascina il modello o usa qui i tasti freccia."));
        buttons.Children.Add(reset); buttons.Children.Add(move);
        var result = new StackPanel { Spacing = 8, MaxWidth = width };
        result.Children.Add(viewport);
        result.Children.Add(buttons);
        var center = new Button
        {
            Content = new TextBlock { Text = translate("Center view", "Centra vista"), TextWrapping = TextWrapping.Wrap }
        };
        AutomationProperties.SetAutomationId(center, automationPrefix + "_CenterView");
        AutomationProperties.SetName(center, translate("Center view", "Centra vista"));
        AutomationProperties.SetHelpText(center, translate(
            "Reset only the camera’s pan. Keep the zoom, angle, and model unchanged.",
            "Azzera solo lo spostamento della vista. Mantieni zoom, angolo e modello invariati."));
        var fit = new Button
        {
            Content = new TextBlock { Text = translate("Fit view", "Adatta vista"), TextWrapping = TextWrapping.Wrap }
        };
        AutomationProperties.SetAutomationId(fit, automationPrefix + "_FitView");
        AutomationProperties.SetName(fit, translate("Fit view", "Adatta vista"));
        AutomationProperties.SetHelpText(fit, translate(
            "Fit and center the model without changing the viewing direction or the version shown.",
            "Adatta e centra il modello senza cambiare la direzione di vista o la versione mostrata."));
        result.Children.Add(center);
        result.Children.Add(fit);
        result.Children.Add(view);
        bool pending = false, applyingCamera = false;
        uint? pointer = null;
        Point previous = default;
        Vector2 pan = start.Pan;
        bool movingPointer = false;
        bool showOriginal = false;
        bool keepModelPositions = start.KeepModelPositions;
        Microsoft.UI.Xaml.Controls.Primitives.ToggleButton? keepPositions = null;
        if (comparisonOriginal != null)
        {
            var compare = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
            {
                Content = translate("Show original", "Mostra originale")
            };
            AutomationProperties.SetAutomationId(compare, automationPrefix + "_ShowOriginal");
            AutomationProperties.SetHelpText(compare, translate("Compare the original and the proposed model at the same scale.",
                "Confronta l’originale e la modifica alla stessa scala."));
            compare.Checked += (_, _) => { showOriginal = true; Invalidate(); };
            compare.Unchecked += (_, _) => { showOriginal = false; Invalidate(); };
            result.Children.Add(compare);

            keepPositions = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
            {
                IsChecked = keepModelPositions,
                Content = translate("Keep model positions", "Mantieni le posizioni dei modelli")
            };
            AutomationProperties.SetAutomationId(keepPositions, automationPrefix + "_KeepModelPositions");
            AutomationProperties.SetHelpText(keepPositions,
                translate("Use a shared frame to see where the copy moved. Turn off to center each version separately.",
                    "Usa un’inquadratura comune per vedere lo spostamento della copia. Disattiva per centrare ogni versione separatamente."));
            keepPositions.Checked += (_, _) => { keepModelPositions = true; Invalidate(); };
            keepPositions.Unchecked += (_, _) => { keepModelPositions = false; Invalidate(); };
            result.Children.Add(keepPositions);
        }
        result.Children.Add(yaw); result.Children.Add(pitch); result.Children.Add(zoom);
        result.Children.Add(new TextBlock
        {
            Text = translate("Drag in Free orbit to rotate, or turn on Move view to pan any view. Wireframe only; no textures.",
                "Trascina in Orbita libera per ruotare oppure attiva Sposta vista in qualunque vista. Solo reticolo, senza texture.")
                + (scene.HasPreviewColors || comparisonOriginal?.HasPreviewColors == true
                    ? translate(" Opaque materials can tint the edges.", " I materiali opachi possono colorare i bordi.")
                    : string.Empty),
            TextWrapping = TextWrapping.Wrap
        });
        yaw.ValueChanged += (_, _) => Invalidate();
        pitch.ValueChanged += (_, _) => Invalidate();
        zoom.ValueChanged += (_, _) => Invalidate();
        view.SelectionChanged += (_, _) =>
        {
            uint? oldPointer = pointer;
            pointer = null;
            if (oldPointer.HasValue) image.ReleasePointerCaptures();
            yaw.IsEnabled = pitch.IsEnabled = view.SelectedIndex == 0;
            Invalidate();
        };
        reset.Click += (_, _) => ApplyCamera(Camera.Default with { KeepModelPositions = keepModelPositions });
        fit.Click += (_, _) =>
        {
            var current = new Camera(yaw.Value, pitch.Value, zoom.Value, view.SelectedIndex, pan)
                { KeepModelPositions = keepModelPositions };
            if (current.FitFrame(result.IsLoaded && result.Parent != null, pointer.HasValue, ownsPreview) is { } fitted
                && current != fitted)
                ApplyCamera(fitted);
        };
        center.Click += (_, _) =>
        {
            if (!result.IsLoaded || result.Parent == null || ownsPreview?.Invoke() == false
                || pointer.HasValue || pan == Vector2.Zero) return;
            pan = Vector2.Zero;
            Invalidate();
        };
        move.PreviewKeyDown += (_, e) =>
        {
            if (move.IsChecked != true || !LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;
            MoveView(delta);
            e.Handled = true;
        };
        image.PointerPressed += (_, e) =>
        {
            if (pointer.HasValue || (view.SelectedIndex != 0 && move.IsChecked != true)
                || !image.CapturePointer(e.Pointer)) return;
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
            // A retired preview or an in-progress drag must leave scrolling to its owner.
            if (e.Handled || !result.IsLoaded || result.Parent == null || pointer.HasValue
                || !LocalGlbPreviewDirection.IsCurrent(ownsPreview)) return;
            var wheelPoint = e.GetCurrentPoint(image);
            int delta = wheelPoint.Properties.MouseWheelDelta;
            if (wheelPoint.Properties.IsHorizontalMouseWheel || delta == 0) return;
            double priorZoom = zoom.Value;
            zoom.Value = PrintableStlViewport.ZoomForVerticalWheel(priorZoom, zoom.Minimum, zoom.Maximum, delta);
            // Let the surrounding view scroll when the viewport did not zoom.
            if (zoom.Value == priorZoom) return;
            // Use the effective slider value, including any coercion, for the shared comparison camera.
            pan = PrintableStlViewport.PanForAnchoredZoom(width, height, pan,
                new((float)wheelPoint.Position.X, (float)wheelPoint.Position.Y), (float)priorZoom, (float)zoom.Value);
            e.Handled = true;
        };
        Draw();
        return new(result, () => new(yaw.Value, pitch.Value, zoom.Value, view.SelectedIndex, pan)
            { KeepModelPositions = keepModelPositions }, ApplyCamera);

        void ApplyCamera(Camera camera)
        {
            if (!LocalGlbPreviewDirection.TryRead(camera.Direction, ownsPreview, out _)) return;
            uint? oldPointer = pointer;
            pointer = null;
            if (oldPointer.HasValue) image.ReleasePointerCaptures();
            applyingCamera = true;
            try
            {
                view.SelectedIndex = camera.Direction;
                yaw.Value = camera.Yaw;
                pitch.Value = camera.Pitch;
                zoom.Value = camera.Zoom;
                pan = camera.Pan;
                keepModelPositions = camera.KeepModelPositions;
                if (keepPositions != null) keepPositions.IsChecked = keepModelPositions;
            }
            finally { applyingCamera = false; }
            // The original panel may still be detached while its camera is
            // restored. Render immediately instead of dropping that draw.
            Draw();
        }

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
            if (pending || applyingCamera) return;
            pending = result.DispatcherQueue.TryEnqueue(() =>
            {
                pending = false;
                if (result.IsLoaded && result.Parent != null) Draw();
            });
        }

        void MoveView(Vector2 delta)
        {
            pan = PrintableStlViewport.ClampPan(width, height, pan + delta);
            Invalidate();
        }

        void Draw()
        {
            if (!LocalGlbPreviewDirection.TryRead(view.SelectedIndex, ownsPreview, out var axis)) return;
            float cameraYaw = (float)yaw.Value, cameraPitch = (float)pitch.Value, cameraZoom = (float)zoom.Value;
            if (comparisonOriginal == null)
            {
                if (axis is { } direction) scene.RenderAxisInto(direction, frame, width, height, cameraZoom, pan);
                else scene.RenderInto(frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan);
            }
            else if (showOriginal)
                comparisonOriginal.RenderComparisonInto(scene, frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan, keepModelPositions, axis);
            else
                scene.RenderComparisonInto(comparisonOriginal, frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan, keepModelPositions, axis);
            if (!LocalGlbPreviewDirection.IsCurrent(ownsPreview)) return;
            using Stream pixels = bitmap.PixelBuffer.AsStream();
            pixels.Write(frame, 0, frame.Length);
            bitmap.Invalidate();
        }
    }
}
