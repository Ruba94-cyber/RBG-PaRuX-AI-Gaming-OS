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
    private async void PreviewLocalGlb_Click(object sender, RoutedEventArgs args)
    {
        if (XamlRoot == null || GamingManager.Current.IsActive || App.MainWin == null) return;
        Conversation owner = ChatSession.Current.Conversation;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".glb");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            Windows.Storage.StorageFile? selected = await picker.PickSingleFileAsync();
            if (selected == null || !ReferenceEquals(owner, ChatSession.Current.Conversation) || GamingManager.Current.IsActive) return;
            PrintableStlViewport scene = await Task.Run(() =>
            {
                string path = selected.Path;
                if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("A local GLB is required.");
                path = Path.GetFullPath(path);
                if (path.Length < 4 || path[1] != ':' || path.IndexOf(':', 2) >= 0
                    || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
                    throw new InvalidDataException("Use an ordinary local GLB path.");
                for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory != null; directory = directory.Parent)
                    if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException("The selected directory is redirected.");
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("The selected file is redirected.");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 32 or > LocalGlbPreview.MaximumBytes)
                    throw new InvalidDataException("The selected file is outside the preview size limit.");
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                return LocalGlbPreview.Read(bytes);
            });
            if (XamlRoot != null && !GamingManager.Current.IsActive && ReferenceEquals(owner, ChatSession.Current.Conversation))
                await ShowPrintableViewportAsync(null, scene);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or FormatException or OverflowException or System.Text.Json.JsonException
            or System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            ShowTransientStatus(T("Choose an ordinary local GLB with embedded geometry and supported size.",
                "Scegli un GLB locale con geometria incorporata e dimensioni supportate."));
        }
    }

    private async Task ShowPrintableViewportAsync(ChatMessage? message, PrintableStlViewport? openedGlb = null)
    {
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        bool editable = openedGlb == null;
        string? receipt = message?.PrintableStlSha256, recipe = message?.PrintableRecipeJson;
        string actualSha = "";
        PrintableStlViewport scene;
        if (openedGlb != null) scene = openedGlb;
        else
        {
            if (session.IsBusy || message == null || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return;
            ChatAttachment[] meshes = message.Attachments.Where(a => a.MediaType == "model/stl").Take(2).ToArray();
            if (meshes.Length != 1) return;
            try
            {
                (scene, actualSha) = await Task.Run(() => ReadGeneratedViewport(meshes[0].LocalPath));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                ShowTransientStatus(T("This STL cannot be opened in the local preview.", "Impossibile aprire questo STL nell’anteprima locale."));
                return;
            }
        }

        if (!ReferenceEquals(owner, session.Conversation) || XamlRoot == null
            || (editable && (message == null || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)))) return;

        const int width = 420, height = 288;
        var bitmap = new WriteableBitmap(width, height);
        var frame = new byte[width * height * 4];
        var image = new Image { Width = width, Height = height, Source = bitmap, Stretch = Stretch.Fill };
        AutomationProperties.SetAutomationId(image, "Chat_Printable_Viewport");
        AutomationProperties.SetName(image, editable ? T("Interactive STL wireframe", "Anteprima STL interattiva a reticolo")
            : T("Interactive GLB wireframe", "Anteprima GLB interattiva a reticolo"));
        var viewport = new Viewbox { MaxWidth = width, MaxHeight = height, Stretch = Stretch.Uniform, Child = image };
        var yaw = SliderFor("Chat_Printable_Yaw", T("Rotation", "Rotazione"), -180, 180, 35, 1);
        var pitch = SliderFor("Chat_Printable_Pitch", T("Tilt", "Inclinazione"), -89, 89, 55, 1);
        var zoom = SliderFor("Chat_Printable_Zoom", T("Zoom", "Zoom"), 0.65, 2.5, 1, 0.05);
        var reset = new Button { Content = T("Reset view", "Reimposta vista") };
        var top = new Button { Content = T("Top view", "Vista dall’alto") };
        AutomationProperties.SetAutomationId(top, "Chat_Printable_TopView");
        bool canPick = PrintableStlViewport.MatchesReceipt(receipt, actualSha);
        var pick = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Content = T("Pick hole center", "Scegli il centro del foro"),
            IsEnabled = canPick
        };
        AutomationProperties.SetAutomationId(pick, "Chat_Printable_PickHole");
        var selection = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(reset);
        toolbar.Children.Add(top);
        if (editable) toolbar.Children.Add(pick);

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(viewport);
        content.Children.Add(toolbar);
        content.Children.Add(selection);
        content.Children.Add(yaw);
        content.Children.Add(pitch);
        content.Children.Add(zoom);
        string size = editable ? FormattableString.Invariant($"{scene.SizeMm.X:0.#} × {scene.SizeMm.Y:0.#} × {scene.SizeMm.Z:0.#} mm")
            : T("GLB geometry only", "Solo geometria GLB");
        content.Children.Add(new TextBlock
        {
            Text = size + " · " + T("Drag to rotate. The local wireframe is for inspection; the original stays unchanged.",
                "Trascina per ruotare. Il reticolo locale serve per l’anteprima; l’originale non cambia."),
            TextWrapping = TextWrapping.Wrap
        });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = editable ? T("Inspect and edit this STL", "Esamina e modifica questo STL") : T("Inspect GLB", "Esamina GLB"),
            Content = content,
            PrimaryButtonText = editable ? T("Add a hole…", "Aggiungi un foro…") : "",
            SecondaryButtonText = editable ? T("Make taller…", "Aumenta l’altezza…") : "",
            CloseButtonText = T("Done", "Fine"),
            DefaultButton = ContentDialogButton.Close
        };

        bool pending = false, closed = false;
        uint? pointerId = null;
        Vector2? picked = null;
        bool changingView = false;
        Windows.Foundation.Point previous = default;
        yaw.ValueChanged += (_, _) => RotationChanged();
        pitch.ValueChanged += (_, _) => RotationChanged();
        zoom.ValueChanged += (_, _) => Invalidate();
        reset.Click += (_, _) => SetView(35, 55);
        top.Click += (_, _) => SetView(0, 0);
        pick.Checked += (_, _) =>
        {
            SetView(0, 0);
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
        image.PointerPressed += (_, e) =>
        {
            if (pick.IsChecked == true && yaw.Value == 0 && pitch.Value == 0)
            {
                var point = e.GetCurrentPoint(image).Position;
                picked = scene.PickTop(width, height, (float)zoom.Value, point.X, point.Y);
                dialog.IsPrimaryButtonEnabled = picked.HasValue;
                selection.Text = picked is { } position
                    ? FormattableString.Invariant($"X={position.X:0.#} · Y={position.Y:0.#} mm")
                    : T("Pick a position inside the model bounds.", "Scegli un punto dentro i limiti del modello.");
                Invalidate();
                e.Handled = true;
                return;
            }
            if (pointerId.HasValue || !image.CapturePointer(e.Pointer)) return;
            pointerId = e.Pointer.PointerId;
            previous = e.GetCurrentPoint(image).Position;
            e.Handled = true;
        };
        image.PointerMoved += (_, e) =>
        {
            if (pointerId != e.Pointer.PointerId) return;
            var point = e.GetCurrentPoint(image).Position;
            yaw.Value = NormalizeYaw(yaw.Value + (point.X - previous.X) * 0.5);
            pitch.Value = Math.Clamp(pitch.Value - (point.Y - previous.Y) * 0.5, pitch.Minimum, pitch.Maximum);
            previous = point;
            e.Handled = true;
        };
        image.PointerWheelChanged += (_, e) =>
        {
            int delta = e.GetCurrentPoint(image).Properties.MouseWheelDelta;
            if (delta == 0) return;
            zoom.Value = Math.Clamp(zoom.Value * (delta > 0 ? 1.1 : 1 / 1.1), zoom.Minimum, zoom.Maximum);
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

        if (!editable || message == null || !ReferenceEquals(owner, session.Conversation) || session.IsBusy
            || !ChatPrintableRevisionPolicy.IsSelectable(owner, message)) return;
        if (choice == ContentDialogResult.Primary)
        {
            string? instruction = null;
            if (picked is { } point)
            {
                if (!canPick || !string.Equals(message.PrintableRecipeJson, recipe, StringComparison.Ordinal)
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
            scene.RenderInto(frame, width, height, (float)yaw.Value, (float)pitch.Value, (float)zoom.Value);
            if (picked is { } position && yaw.Value == 0 && pitch.Value == 0)
            {
                Vector2 pixel = scene.ProjectTop(width, height, (float)zoom.Value, position);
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
            if (!changingView && pick.IsChecked == true && (yaw.Value != 0 || pitch.Value != 0)) pick.IsChecked = false;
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

        void SetView(double horizontal, double vertical)
        {
            changingView = true;
            try
            {
                yaw.Value = horizontal;
                pitch.Value = vertical;
                zoom.Value = 1;
            }
            finally { changingView = false; }
            RotationChanged();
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
        string generated = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.GeneratedModelsDir));
        string path = Path.GetFullPath(localPath);
        if (!string.Equals(Path.GetDirectoryName(path), generated, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(path), ".stl", StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("This is not an ordinary local generated STL.");
        for (DirectoryInfo? directory = new(generated); directory != null; directory = directory.Parent)
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("The STL directory redirects outside the local preview.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 84 or > PrintableStlViewport.MaximumBytes)
            throw new InvalidDataException("The STL is outside the preview size limit.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return (PrintableStlViewport.Read(bytes), Convert.ToHexString(SHA256.HashData(bytes)));
    }
}
