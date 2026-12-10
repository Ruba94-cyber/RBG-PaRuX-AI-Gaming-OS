using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowPrintableViewportAsync(ChatMessage message)
    {
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        if (session.IsBusy || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return;
        ChatAttachment[] meshes = message.Attachments.Where(a => a?.MediaType == "model/stl").Take(2).ToArray();
        if (meshes.Length != 1) return;

        string? receipt = message.PrintableStlSha256;
        string? recipe = message.PrintableRecipeJson;
        PrintableStlViewport scene;
        string actualSha;
        try
        {
            (scene, actualSha) = await Task.Run(() => ReadGeneratedViewport(meshes[0].LocalPath));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowTransientStatus(T("This STL cannot be opened in the local preview.", "Impossibile aprire questo STL nell’anteprima locale."));
            return;
        }

        if (!ReferenceEquals(owner, session.Conversation) || XamlRoot == null
            || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return;

        const int width = 420, height = 288;
        var bitmap = new WriteableBitmap(width, height);
        var frame = new byte[width * height * 4];
        var image = new Image { Width = width, Height = height, Source = bitmap, Stretch = Stretch.Fill };
        AutomationProperties.SetAutomationId(image, "Chat_Printable_Viewport");
        AutomationProperties.SetName(image, T("Interactive STL wireframe", "Anteprima STL interattiva a reticolo"));
        var viewport = new Viewbox { MaxWidth = width, MaxHeight = height, Stretch = Stretch.Uniform, Child = image };
        var yaw = SliderFor("Chat_Printable_Yaw", T("Rotation", "Rotazione"), -180, 180, 35, 1);
        var pitch = SliderFor("Chat_Printable_Pitch", T("Tilt", "Inclinazione"), -89, 89, 55, 1);
        var zoom = SliderFor("Chat_Printable_Zoom", T("Zoom", "Zoom"), 0.65, 2.5, 1, 0.05);
        var reset = new Button { Content = T("Reset view", "Reimposta vista") };
        var top = new Button { Content = T("Top view", "Vista dall’alto") };
        AutomationProperties.SetAutomationId(top, "Chat_Printable_TopView");
        var elevations = new Button { Content = T("Sides", "Lati") };
        AutomationProperties.SetAutomationId(elevations, "Chat_Printable_ElevationViews");
        AutomationProperties.SetName(elevations, T("Front and side views", "Viste frontale e laterale"));
        var elevationMenu = new MenuFlyout();
        var front = new MenuFlyoutItem { Text = T("Front view (X–Z)", "Vista frontale (X–Z)") };
        var side = new MenuFlyoutItem { Text = T("Side view (Y–Z)", "Vista laterale (Y–Z)") };
        AutomationProperties.SetAutomationId(front, "Chat_Printable_FrontView");
        AutomationProperties.SetAutomationId(side, "Chat_Printable_SideView");
        elevationMenu.Items.Add(front);
        elevationMenu.Items.Add(side);
        elevations.Flyout = elevationMenu;
        bool canPick = PrintableStlViewport.MatchesReceipt(receipt, actualSha);
        var pick = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Content = T("Pick hole center", "Scegli il centro del foro"),
            IsEnabled = canPick
        };
        AutomationProperties.SetAutomationId(pick, "Chat_Printable_PickHole");
        var move = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = T("Move view", "Sposta vista") };
        AutomationProperties.SetAutomationId(move, "Chat_Printable_MoveView");
        AutomationProperties.SetHelpText(move, T("Turn on, then drag the model or use arrow keys here.",
            "Attiva, poi trascina il modello o usa qui i tasti freccia."));
        var selection = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(reset);
        toolbar.Children.Add(top);
        toolbar.Children.Add(elevations);
        toolbar.Children.Add(move);

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(viewport);
        content.Children.Add(toolbar);
        content.Children.Add(pick);
        content.Children.Add(selection);
        content.Children.Add(yaw);
        content.Children.Add(pitch);
        content.Children.Add(zoom);
        string size = FormattableString.Invariant($"{scene.SizeMm.X:0.#} × {scene.SizeMm.Y:0.#} × {scene.SizeMm.Z:0.#} mm");
        content.Children.Add(new TextBlock
        {
            Text = size + " · " + T("Drag to rotate or turn on Move view to pan. The original stays unchanged.",
                "Trascina per ruotare oppure attiva Sposta vista. L’originale non cambia."),
            TextWrapping = TextWrapping.Wrap
        });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = T("Inspect and edit this STL", "Esamina e modifica questo STL"),
            Content = content,
            PrimaryButtonText = T("Add a hole…", "Aggiungi un foro…"),
            SecondaryButtonText = T("Make taller…", "Aumenta l’altezza…"),
            CloseButtonText = T("Done", "Fine"),
            DefaultButton = ContentDialogButton.Close
        };

        bool pending = false, closed = false;
        uint? pointerId = null;
        Vector2? picked = null;
        PrintableStlViewport.AxisView? axisView = null;
        bool IsTopView() => axisView is null && yaw.Value == 0 && pitch.Value == 0;
        Vector2 pan = default;
        bool movingPointer = false;
        bool changingView = false;
        Windows.Foundation.Point previous = default;
        yaw.ValueChanged += (_, _) => RotationChanged();
        pitch.ValueChanged += (_, _) => RotationChanged();
        zoom.ValueChanged += (_, _) => Invalidate();
        reset.Click += (_, _) => SetView(35, 55);
        top.Click += (_, _) => SetView(0, 0);
        front.Click += (_, _) => SetView(0, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.Front);
        side.Click += (_, _) => SetView(-90, -89, resetFraming: false, axis: PrintableStlViewport.AxisView.Side);
        pick.Checked += (_, _) =>
        {
            move.IsChecked = false;
            SetView(0, 0, resetFraming: false);
            dialog.IsPrimaryButtonEnabled = false;
            selection.Visibility = Visibility.Visible;
            selection.Text = T("Click inside the model in top view.", "Tocca il modello nella vista dall’alto.");
        };
        pick.Unchecked += (_, _) =>
        {
            picked = null;
            dialog.IsPrimaryButtonEnabled = true;
            selection.Visibility = Visibility.Collapsed;
            Invalidate();
        };
        move.Checked += (_, _) =>
        {
            if (pick.IsChecked == true)
                selection.Text = T("Turn off Move view to pick a hole center.", "Disattiva Sposta vista per scegliere il centro del foro.");
        };
        move.Unchecked += (_, _) =>
        {
            if (pick.IsChecked == true)
                selection.Text = picked is { } position
                    ? FormattableString.Invariant($"X={position.X:0.#} · Y={position.Y:0.#} mm")
                    : T("Click inside the model in top view.", "Tocca il modello nella vista dall’alto.");
        };
        move.PreviewKeyDown += (_, e) =>
        {
            if (move.IsChecked != true || !LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;
            MoveView(delta);
            e.Handled = true;
        };
        image.PointerPressed += (_, e) =>
        {
            if (pointerId.HasValue) return;
            if (move.IsChecked != true && pick.IsChecked == true && IsTopView())
            {
                var point = e.GetCurrentPoint(image).Position;
                picked = scene.PickTop(width, height, (float)zoom.Value, point.X, point.Y, pan);
                dialog.IsPrimaryButtonEnabled = picked.HasValue;
                selection.Text = picked is { } position
                    ? FormattableString.Invariant($"X={position.X:0.#} · Y={position.Y:0.#} mm")
                    : T("Pick a position inside the model bounds.", "Scegli un punto dentro i limiti del modello.");
                Invalidate();
                e.Handled = true;
                return;
            }
            if (!image.CapturePointer(e.Pointer)) return;
            movingPointer = move.IsChecked == true;
            pointerId = e.Pointer.PointerId;
            previous = e.GetCurrentPoint(image).Position;
            e.Handled = true;
        };
        image.PointerMoved += (_, e) =>
        {
            if (pointerId != e.Pointer.PointerId) return;
            var point = e.GetCurrentPoint(image).Position;
            if (movingPointer) MoveView(new((float)(point.X - previous.X), (float)(point.Y - previous.Y)));
            else if (point.X != previous.X || point.Y != previous.Y)
            {
                axisView = null;
                yaw.Value = NormalizeYaw(yaw.Value + (point.X - previous.X) * 0.5);
                pitch.Value = Math.Clamp(pitch.Value - (point.Y - previous.Y) * 0.5, pitch.Minimum, pitch.Maximum);
                ApplyOrientation();
            }
            previous = point;
            e.Handled = true;
        };
        image.PointerWheelChanged += (_, e) =>
        {
            var pointer = e.GetCurrentPoint(image);
            int delta = pointer.Properties.MouseWheelDelta;
            if (delta == 0) return;
            double previousZoom = zoom.Value;
            zoom.Value = Math.Clamp(previousZoom * (delta > 0 ? 1.1 : 1 / 1.1), zoom.Minimum, zoom.Maximum);
            pan = PrintableStlViewport.PanForAnchoredZoom(width, height, pan,
                new((float)pointer.Position.X, (float)pointer.Position.Y), (float)previousZoom, (float)zoom.Value);
            e.Handled = true;
        };
        image.PointerReleased += EndDrag;
        image.PointerCanceled += EndDrag;
        image.PointerCaptureLost += EndDrag;

        Draw();
        ContentDialogResult choice;
        try { choice = await dialog.ShowAsync(); }
        catch (InvalidOperationException)
        {
            ShowTransientStatus(T("The preview could not be opened.", "Impossibile aprire l’anteprima."));
            return;
        }
        finally { closed = true; }

        if (!ReferenceEquals(owner, session.Conversation) || session.IsBusy
            || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return;
        if (choice == ContentDialogResult.Primary)
        {
            string? instruction = null;
            if (picked is { } point)
            {
                if (!canPick || !IsTopView() || pick.IsChecked != true || !string.Equals(message.PrintableRecipeJson, recipe, StringComparison.Ordinal)
                    || !PrintableStlViewport.MatchesReceipt(message.PrintableStlSha256, actualSha)) return;
                instruction = T(
                    FormattableString.Invariant($"Add a 5 mm through hole at X={point.X:0.#} Y={point.Y:0.#} mm"),
                    FormattableString.Invariant($"Aggiungi un foro passante da 5 mm a X={point.X:0.#} Y={point.Y:0.#} mm"));
            }
            await ShowPrintableRevisionAsync(message, hole: true, initialInstruction: instruction);
        }
        else if (choice == ContentDialogResult.Secondary) await ShowPrintableRevisionAsync(message, hole: false);

        void Draw()
        {
            if (axisView is { } axis)
                scene.RenderAxisInto(axis, frame, width, height, (float)zoom.Value, pan);
            else
                scene.RenderInto(frame, width, height, (float)yaw.Value, (float)pitch.Value, (float)zoom.Value, pan);
            if (picked is { } position && IsTopView())
            {
                Vector2 pixel = scene.ProjectTop(width, height, (float)zoom.Value, position, pan);
                int x = (int)MathF.Round(pixel.X), y = (int)MathF.Round(pixel.Y);
                for (int d = -6; d <= 6; d++) { Mark(x + d, y); Mark(x, y + d); }
            }
            using Stream pixels = bitmap.PixelBuffer.AsStream();
            pixels.Write(frame, 0, frame.Length);
            bitmap.Invalidate();
        }

        void Mark(int x, int y)
        {
            if ((uint)x >= width || (uint)y >= height) return;
            int i = (y * width + x) * 4;
            frame[i] = 45; frame[i + 1] = 140; frame[i + 2] = 255;
        }

        void RotationChanged()
        {
            if (changingView) return;
            axisView = null;
            ApplyOrientation();
        }

        void ApplyOrientation()
        {
            if (!IsTopView() && pick.IsChecked == true) pick.IsChecked = false;
            Invalidate();
        }

        void Invalidate()
        {
            if (closed || pending) return;
            pending = true;
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                pending = false;
                if (!closed) Draw();
            })) pending = false;
        }

        void MoveView(Vector2 delta)
        {
            pan = PrintableStlViewport.ClampPan(width, height, pan + delta);
            Invalidate();
        }

        void SetView(double horizontal, double vertical, bool resetFraming = true,
            PrintableStlViewport.AxisView? axis = null)
        {
            changingView = true;
            try
            {
                axisView = axis;
                yaw.Value = horizontal;
                pitch.Value = vertical;
                if (resetFraming) { zoom.Value = 1; pan = default; }
            }
            finally { changingView = false; }
            ApplyOrientation();
        }

        void EndDrag(object sender, PointerRoutedEventArgs e)
        {
            if (pointerId != e.Pointer.PointerId) return;
            pointerId = null;
            image.ReleasePointerCapture(e.Pointer);
        }

        static double NormalizeYaw(double value) => ((value + 180) % 360 + 360) % 360 - 180;
        static Slider SliderFor(string id, string name, double minimum, double maximum, double value, double step)
        {
            var slider = new Slider { Header = name, Minimum = minimum, Maximum = maximum, Value = value, StepFrequency = step };
            AutomationProperties.SetAutomationId(slider, id);
            return slider;
        }
    }

    private static (PrintableStlViewport Scene, string Sha256) ReadGeneratedViewport(string localPath)
    {
        byte[] bytes = PrintableStlViewport.ReadGeneratedBytes(AppPaths.GeneratedModelsDir, localPath);
        return (PrintableStlViewport.Read(bytes), Convert.ToHexString(SHA256.HashData(bytes)));
    }
}
