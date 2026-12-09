using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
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
            if (selected != null)
                await PreviewAndOrientGlbAsync(owner, selected.Path);
        }
        catch (Exception ex) when (GlbError(ex)) { ShowGlbError(); }
    }

    private async Task PreviewSavedLocalGlbAsync(ChatAttachment attachment)
    {
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        if (!session.CanEditChatMedia(owner, attachment)) return;
        try
        {
            string path = Path.GetFullPath(attachment.LocalPath);
            string expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.GeneratedModelsDir));
            if (!string.Equals(Path.GetDirectoryName(path), expected, StringComparison.OrdinalIgnoreCase)) return;
            await PreviewAndOrientGlbAsync(owner, path);
        }
        catch (Exception ex) when (GlbError(ex)) { ShowGlbError(); }
    }

    private async Task PreviewAndOrientGlbAsync(Conversation owner, string path)
    {
        ChatSession session = ChatSession.Current;
        bool StillHere() => XamlRoot != null && !GamingManager.Current.IsActive && ReferenceEquals(owner, session.Conversation);
        if (!StillHere()) return;
        (byte[] source, PrintableStlViewport original) = await Task.Run(() =>
        {
            byte[] bytes = ReadLocalGlb(path);
            return (bytes, LocalGlbPreview.Read(bytes));
        });
        if (!StillHere()) return;

        var viewportHolder = new StackPanel();
        var originalPanel = LocalGlbPreviewPanel.Create(original, T, "Chat_GLB_Local");
        viewportHolder.Children.Add(originalPanel);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(viewportHolder);
        bool editAvailable = source.Length <= LocalGlbOrientation.MaximumSourceBytes && session.CanSaveGlbCopy(owner);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Inspect GLB", "Esamina GLB"),
            Content = new ScrollViewer { Content = content, MaxHeight = 520 },
            PrimaryButtonText = editAvailable ? T("Save transformed copy", "Salva copia modificata") : "",
            IsPrimaryButtonEnabled = false, CloseButtonText = T("Done", "Fine"),
            DefaultButton = ContentDialogButton.Close
        };
        byte[]? revised = null;
        using var editLifetime = new System.Threading.CancellationTokenSource();
        var editToken = editLifetime.Token;
        bool closed = false, busy = false;
        if (editAvailable)
        {
            var yaw = new Slider { Header = T("Model yaw (degrees)", "Rotazione modello (gradi)"), Minimum = -180, Maximum = 180, StepFrequency = 5 };
            var pitch = new Slider { Header = T("Model pitch (degrees)", "Inclinazione modello (gradi)"), Minimum = -90, Maximum = 90, StepFrequency = 5 };
            var roll = new Slider { Header = T("Model roll around Z (degrees)", "Rotazione modello attorno a Z (gradi)"), Minimum = -180, Maximum = 180, StepFrequency = 5 };
            var scale = new Slider { Minimum = LocalGlbOrientation.MinimumScalePercent, Maximum = LocalGlbOrientation.MaximumScalePercent,
                Value = 100, StepFrequency = 5, Header = ScaleLabel(100) };
            AutomationProperties.SetAutomationId(scale, "Chat_GLB_ModelScale_Percent");
            var separateAxes = new CheckBox { Content = T("Scale X, Y and Z separately before rotation",
                "Ridimensiona X, Y e Z separatamente prima della rotazione") };
            AutomationProperties.SetAutomationId(separateAxes, "Chat_GLB_IndependentScale");
            var axes = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
            Slider xScale = AxisScale("X"), yScale = AxisScale("Y"), zScale = AxisScale("Z");
            axes.Children.Add(xScale); axes.Children.Add(yScale); axes.Children.Add(zScale);
            bool axesInitialized = false;
            var ground = new CheckBox { Content = T("Center on the ground plane (Y = 0)", "Centra sul piano di appoggio (Y = 0)") };
            AutomationProperties.SetAutomationId(ground, "Chat_GLB_GroundModel");
            var review = new Button { Content = T("Preview model change", "Anteprima modifica modello"), IsEnabled = false };
            AutomationProperties.SetAutomationId(yaw, "Chat_GLB_Orientation_Yaw");
            AutomationProperties.SetAutomationId(pitch, "Chat_GLB_Orientation_Pitch");
            AutomationProperties.SetAutomationId(roll, "Chat_GLB_Orientation_Roll");
            AutomationProperties.SetAutomationId(review, "Chat_GLB_Orientation_Preview");
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = T("View controls do not edit the file. Set the model angles or size below, preview the change, then save a separate copy.",
                "I comandi della vista non modificano il file. Imposta orientamento o dimensione del modello, verifica l’anteprima e salva una copia separata.") };
            content.Children.Add(status); content.Children.Add(yaw); content.Children.Add(pitch);
            content.Children.Add(roll); content.Children.Add(separateAxes);
            content.Children.Add(scale); content.Children.Add(axes);
            content.Children.Add(ground); content.Children.Add(review);
            separateAxes.Checked += (_, _) => ScaleModeChanged();
            separateAxes.Unchecked += (_, _) => ScaleModeChanged();
            foreach ((string axis, Slider slider) in new[] { ("X", xScale), ("Y", yScale), ("Z", zScale) })
            {
                slider.ValueChanged += (_, _) =>
                {
                    slider.Header = axis + ": " + (int)slider.Value + "%";
                    Invalidate();
                };
            }
            yaw.ValueChanged += (_, _) => Invalidate();
            pitch.ValueChanged += (_, _) => Invalidate();
            roll.ValueChanged += (_, _) => Invalidate();
            ground.Checked += (_, _) => Invalidate();
            ground.Unchecked += (_, _) => Invalidate();
            scale.ValueChanged += (_, _) =>
            {
                scale.Header = ScaleLabel((int)scale.Value);
                Invalidate();
            };
            review.Click += async (_, _) =>
            {
                if (closed || busy || !StillHere() || !session.CanSaveGlbCopy(owner)) return;
                int y = (int)yaw.Value, p = (int)pitch.Value, r = (int)roll.Value;
                LocalGlbScalePercent percent = ReadScale();
                bool groundRequested = ground.IsChecked == true;
                if (!HasChanges()) return;
                busy = true;
                review.IsEnabled = false;
                SetEditControlsEnabled(false);
                revised = null;
                dialog.IsPrimaryButtonEnabled = false;
                status.Text = T("Verifying the model change…", "Verifica della modifica del modello…");
                try
                {
                    (byte[] newBytes, PrintableStlViewport scene) = await Task.Run(() =>
                    {
                        byte[] result = LocalGlbOrientation.TransformCopy(source, y, p, percent, r, editToken, groundRequested);
                        editToken.ThrowIfCancellationRequested();
                        return (result, LocalGlbPreview.Read(result));
                    }, editToken);
                    if (closed || !StillHere() || !session.CanSaveGlbCopy(owner)) return;
                    if ((int)yaw.Value != y || (int)pitch.Value != p || (int)roll.Value != r
                        || ReadScale() != percent || (ground.IsChecked == true) != groundRequested)
                    {
                        Invalidate();
                        return;
                    }
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(LocalGlbPreviewPanel.Create(scene, T, "Chat_GLB_Local", comparisonOriginal: original));
                    revised = newBytes;
                    dialog.IsPrimaryButtonEnabled = true;
                    var before = LocalGlbPreview.ModelBoundsMetres(original);
                    var after = LocalGlbPreview.ModelBoundsMetres(scene);
                    string dimensions = $"{before.X:G4} × {before.Y:G4} × {before.Z:G4} → {after.X:G4} × {after.Y:G4} × {after.Z:G4} m";
                    status.Text = T("Verified bounds (X × Y × Z): ", "Ingombro verificato (X × Y × Z): ")
                        + dimensions + "\n" + T("Save a new copy in this chat.", "Salva una nuova copia in questa chat.");
                }
                catch (OperationCanceledException) when (editToken.IsCancellationRequested) { }
                catch (Exception ex) when (GlbError(ex))
                {
                    if (!closed) status.Text = T("This model change cannot be verified. No file was changed.",
                        "Non è stato possibile verificare la modifica. Nessun file è stato modificato.");
                }
                finally
                {
                    busy = false;
                    if (!closed)
                    {
                        SetEditControlsEnabled(true);
                        review.IsEnabled = revised == null && HasChanges();
                    }
                }
            };
            string ScaleLabel(int percent) => T($"Model scale from origin: {percent}%", $"Scala del modello dall’origine: {percent}%");
            Slider AxisScale(string axis)
            {
                var slider = new Slider { Minimum = LocalGlbOrientation.MinimumScalePercent,
                    Maximum = LocalGlbOrientation.MaximumScalePercent, Value = 100, StepFrequency = 5, Header = axis + ": 100%" };
                AutomationProperties.SetAutomationId(slider, "Chat_GLB_ModelScale_" + axis);
                return slider;
            }

            LocalGlbScalePercent ReadScale() => separateAxes.IsChecked == true
                ? new((int)xScale.Value, (int)yScale.Value, (int)zScale.Value)
                : LocalGlbScalePercent.Uniform((int)scale.Value);

            void ScaleModeChanged()
            {
                bool separate = separateAxes.IsChecked == true;
                if (separate && !axesInitialized)
                {
                    axesInitialized = true;
                    xScale.Value = yScale.Value = zScale.Value = scale.Value;
                }
                axes.Visibility = separate ? Visibility.Visible : Visibility.Collapsed;
                scale.Visibility = separate ? Visibility.Collapsed : Visibility.Visible;
                Invalidate();
            }

            void SetEditControlsEnabled(bool enabled) =>
                yaw.IsEnabled = pitch.IsEnabled = roll.IsEnabled = scale.IsEnabled = ground.IsEnabled =
                separateAxes.IsEnabled = xScale.IsEnabled = yScale.IsEnabled = zScale.IsEnabled = enabled;

            bool HasChanges() => (int)yaw.Value != 0 || (int)pitch.Value != 0 || (int)roll.Value != 0
                || !ReadScale().IsIdentity || ground.IsChecked == true;
            void Invalidate()
            {
                if (revised != null)
                {
                    viewportHolder.Children.Clear();
                    viewportHolder.Children.Add(originalPanel);
                }
                revised = null;
                dialog.IsPrimaryButtonEnabled = false;
                review.IsEnabled = !busy && HasChanges();
                status.Text = HasChanges()
                    ? T("Preview the model change before saving.", "Visualizza la modifica del modello prima di salvare.")
                    : T("The original is unchanged.", "L’originale non è stato modificato.");
            }
        }
        ContentDialogResult choice;
        try { choice = await dialog.ShowAsync(); }
        finally
        {
            closed = true;
            editLifetime.Cancel();
        }
        if (choice == ContentDialogResult.Primary && revised != null && StillHere())
            if (!await session.SaveTransformedGlbCopyAsync(owner, revised))
                ShowTransientStatus(T("The copy was not added to this chat.", "La copia non è stata aggiunta a questa chat."));
    }

    private static byte[] ReadLocalGlb(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("A local GLB is required.");
        path = Path.GetFullPath(path);
        if (path.Length < 4 || path[1] != ':' || path.IndexOf(':', 2) >= 0
            || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network
            || !string.Equals(Path.GetExtension(path), ".glb", StringComparison.OrdinalIgnoreCase))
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
        return bytes;
    }

    private void ShowGlbError() => ShowTransientStatus(T("Choose an ordinary local GLB with embedded geometry and supported size.",
        "Scegli un GLB locale con geometria incorporata e dimensioni supportate."));

    private static bool GlbError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or FormatException or OverflowException or JsonException
        or System.Runtime.InteropServices.COMException or NotSupportedException;
}
