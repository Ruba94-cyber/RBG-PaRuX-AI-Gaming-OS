using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Graphics.Imaging;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowChatImageDownsizeAsync(Conversation owner, ChatAttachment source)
    {
        ChatSession session = ChatSession.Current;
        string selectedPath = source.LocalPath;
        if (XamlRoot is not { } root || !IsChatCropSource(source) || GamingManager.Current.IsActive
            || !session.CanEditChatMedia(owner, source, selectedPath)) return;

        using var scope = new ImageTransformScope(this, root, session, owner, source, selectedPath);
        CancellationToken ct = scope.Token;
        try
        {
            if (!scope.IsCurrent() || !Path.IsPathFullyQualified(selectedPath)) return;
            string path = Path.GetFullPath(selectedPath);
            if (path.StartsWith(@"\\", StringComparison.Ordinal)
                || new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                throw new InvalidDataException("A local image on an ordinary drive is required.");
            for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory != null; directory = directory.Parent)
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("The selected directory is redirected.");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("The selected image is redirected.");

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > 32L * 1024 * 1024) throw new InvalidDataException("The image is outside the local decode bound.");
            using var stream = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (!scope.IsCurrent()) return;
            if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                && decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId)
                throw new InvalidDataException("Resize supports PNG and JPEG.");
            int width = checked((int)decoder.OrientedPixelWidth), height = checked((int)decoder.OrientedPixelHeight);
            if (!ChatImageCanvasFit.SupportsSize(width, height))
                throw new InvalidDataException("The image exceeds the resize pixel bound.");
            var input = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            if (!scope.IsCurrent()) return;
            byte[] sourcePixels = input.DetachPixelData();
            if (sourcePixels.Length != width * height * 4) throw new InvalidDataException("The decoded image size changed.");

            int longest = Math.Max(width, height);
            var axis = new ComboBox { Header = T("Size by", "Ridimensiona per") };
            axis.Items.Add(T("Longest edge", "Lato più lungo"));
            axis.Items.Add(T("Exact width", "Larghezza esatta"));
            axis.Items.Add(T("Exact height", "Altezza esatta"));
            axis.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(axis, "Chat_ImageDownsize_TargetAxis");
            AutomationProperties.SetHelpText(axis,
                T("Enter a smaller value for this side. The other side follows the original proportions.",
                    "Inserisci una misura più piccola per questo lato. L’altro mantiene le proporzioni originali."));
            var goal = new TextBox
            {
                Header = T("Longest edge (pixels)", "Lato più lungo (pixel)"),
                MaxLength = 5,
                Text = longest > 1 ? Math.Min(1024, longest - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty
            };
            var check = new Button { Content = T("Preview resize", "Anteprima ridimensionamento") };
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var preview = new Image { Stretch = Stretch.Uniform, MaxWidth = 440, MaxHeight = 310 };
            AutomationProperties.SetAutomationId(goal, "Chat_ImageDownsize_LongEdge");
            AutomationProperties.SetAutomationId(check, "Chat_ImageDownsize_Review");
            AutomationProperties.SetAutomationId(preview, "Chat_ImageDownsize_Preview");
            var body = new StackPanel { Spacing = 8, MaxWidth = 440 };
            body.Children.Add(axis);
            body.Children.Add(goal);
            body.Children.Add(check);
            body.Children.Add(details);
            body.Children.Add(preview);
            var dialog = new ContentDialog
            {
                Title = T("Resize an image copy", "Ridimensiona una copia dell’immagine"),
                XamlRoot = root,
                Content = new ScrollViewer { Content = body, MaxHeight = 450 },
                PrimaryButtonText = T("Save separate PNG", "Salva PNG separato"),
                IsPrimaryButtonEnabled = false,
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };

            ((ChatImageDownsize.Layout Size, ChatImageDownsize.TargetAxis Axis) Choice, byte[] Pixels)? reviewed = null;
            (ChatImageDownsize.Layout Size, ChatImageDownsize.TargetAxis Axis)? ReadChoice()
            {
                ChatImageDownsize.TargetAxis? selected = axis.SelectedIndex switch
                {
                    0 => ChatImageDownsize.TargetAxis.Longest, 1 => ChatImageDownsize.TargetAxis.Width,
                    2 => ChatImageDownsize.TargetAxis.Height, _ => null
                };
                return selected is { } target && ChatImageDownsize.Plan(width, height, goal.Text, target) is { } plan
                    ? (plan, target) : null;
            }
            long inputRevision = 0;
            bool working = false, closed = false;
            CancellationTokenSource? pendingPreview = null;
            void Invalidate()
            {
                if (closed) return;
                inputRevision++;
                reviewed = null;
                preview.Source = null;
                dialog.IsPrimaryButtonEnabled = false;
                check.IsEnabled = !working && scope.IsCurrent() && ReadChoice() is not null;
                details.Text = T($"Original: {width} × {height} px. Enter a smaller value for the selected side and preview the PNG copy.",
                    $"Originale: {width} × {height} px. Riduci la misura del lato scelto e controlla l’anteprima della copia PNG.");
            }
            goal.TextChanged += (_, _) => { pendingPreview?.Cancel(); Invalidate(); };
            axis.SelectionChanged += (_, _) =>
            {
                if (closed) return;
                pendingPreview?.Cancel();
                goal.Header = axis.SelectedIndex switch
                {
                    1 => T("Width (pixels)", "Larghezza (pixel)"),
                    2 => T("Height (pixels)", "Altezza (pixel)"),
                    _ => T("Longest edge (pixels)", "Lato più lungo (pixel)")
                };
                Invalidate();
            };
            check.Click += async (_, _) =>
            {
                if (closed || working || !scope.IsCurrent() || ReadChoice() is not { } choice) return;
                var (size, targetAxis) = choice;
                working = true;
                Invalidate();
                long revision = inputRevision;
                using var render = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pendingPreview = render;
                try
                {
                    var result = await Task.Run(() =>
                    {
                        byte[] pixels = ChatImageDownsize.CopyBgra(sourcePixels, width, height, size, render.Token, targetAxis);
                        var sample = ChatImageDownsize.Preview(pixels, size, render.Token);
                        return (pixels, sample);
                    }, render.Token);
                    if (closed || !scope.IsCurrent() || revision != inputRevision || ReadChoice() != choice) return;
                    var bitmap = new WriteableBitmap(result.sample.Width, result.sample.Height);
                    using (Stream pixels = bitmap.PixelBuffer.AsStream()) pixels.Write(result.sample.Pixels);
                    bitmap.Invalidate();
                    if (closed || !scope.IsCurrent() || revision != inputRevision || ReadChoice() != choice) return;
                    preview.Source = bitmap;
                    details.Text = T($"Reviewed copy: {size.Width} × {size.Height} px. No cropping or margins.",
                        $"Copia verificata: {size.Width} × {size.Height} px. Nessun ritaglio o margine.");
                    reviewed = (choice, result.pixels);
                    dialog.IsPrimaryButtonEnabled = true;
                }
                catch (OperationCanceledException) when (render.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    if (!closed && scope.IsCurrent() && revision == inputRevision)
                        details.Text = T("Resize preview is unavailable.", "Anteprima del ridimensionamento non disponibile.");
                }
                finally
                {
                    pendingPreview = null;
                    working = false;
                    if (!closed)
                        check.IsEnabled = scope.IsCurrent() && ReadChoice() is not null;
                }
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (closed || working || !scope.IsCurrent() || reviewed is not { } ready || ReadChoice() != ready.Choice)
                    args.Cancel = true;
            };
            Invalidate();
            ContentDialogResult decision;
            try { decision = await scope.ShowAsync(dialog); }
            finally
            {
                closed = true;
                pendingPreview?.Cancel();
            }
            if (decision != ContentDialogResult.Primary || reviewed is not { } chosen
                || !scope.IsCurrent() || ReadChoice() != chosen.Choice)
                return;

            using var output = new MemoryStream();
            using (var target = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    (uint)chosen.Choice.Size.Width, (uint)chosen.Choice.Size.Height, 96, 96, chosen.Pixels);
                await encoder.FlushAsync();
                if (!scope.IsCurrent()) return;
                target.Seek(0);
                var saved = await BitmapDecoder.CreateAsync(target);
                if (saved.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                    || saved.PixelWidth != (uint)chosen.Choice.Size.Width || saved.PixelHeight != (uint)chosen.Choice.Size.Height)
                    throw new InvalidDataException("The saved resize dimensions did not match the review.");
                var readback = await saved.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                if (!scope.IsCurrent()) return;
                byte[] savedPixels = readback.DetachPixelData();
                if (!await Task.Run(() => savedPixels.AsSpan().SequenceEqual(chosen.Pixels), ct))
                    throw new InvalidDataException("The saved pixels did not match the reviewed resize.");
            }
            if (scope.IsCurrent() && !await session.SaveResizedImageCopyAsync(owner, source, selectedPath,
                output.ToArray(), chosen.Choice.Size.Width, chosen.Choice.Size.Height, ct) && scope.IsCurrent())
                ShowTransientStatus(T("The resized copy was not added to this chat.", "La copia ridimensionata non è stata aggiunta alla chat."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("This image could not be resized.", "Impossibile ridimensionare questa immagine."));
        }
    }
}
