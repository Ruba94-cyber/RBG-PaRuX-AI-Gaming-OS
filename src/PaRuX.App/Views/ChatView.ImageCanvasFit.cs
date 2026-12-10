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
    private async Task ShowChatImageCanvasFitAsync(Conversation owner, ChatAttachment source)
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
                throw new InvalidDataException("Transparent canvas supports PNG and JPEG.");
            int width = checked((int)decoder.OrientedPixelWidth), height = checked((int)decoder.OrientedPixelHeight);
            if (!ChatImageCanvasFit.SupportsSize(width, height))
                throw new InvalidDataException("The image exceeds the canvas pixel bound.");
            var input = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            if (!scope.IsCurrent()) return;
            byte[] sourcePixels = input.DetachPixelData();
            if (sourcePixels.Length != width * height * 4) throw new InvalidDataException("The decoded image size changed.");

            var ratio = new ComboBox { Header = T("Canvas proportions", "Proporzioni della tela") };
            foreach (string label in new[] { "1:1", "16:9", "9:16" }) ratio.Items.Add(label);
            var preview = new Image { Stretch = Stretch.Uniform, MaxWidth = 440, MaxHeight = 310 };
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var canvasPreview = new Border
            {
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 117, 121, 125)),
                BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center, Child = preview
            };
            AutomationProperties.SetAutomationId(ratio, "Chat_ImageFitCanvas_Ratio");
            AutomationProperties.SetAutomationId(preview, "Chat_ImageFitCanvas_Preview");
            var body = new StackPanel { Spacing = 8, MaxWidth = 440 };
            body.Children.Add(ratio);
            body.Children.Add(canvasPreview);
            body.Children.Add(details);
            var dialog = new ContentDialog
            {
                Title = T("Fit image on a transparent canvas", "Adatta l’immagine a una tela trasparente"),
                XamlRoot = root,
                Content = new ScrollViewer { Content = body, MaxHeight = 450 },
                PrimaryButtonText = T("Save separate PNG", "Salva PNG separato"),
                IsPrimaryButtonEnabled = false,
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            ChatImageCanvasFit.Layout? reviewed = null;
            ratio.SelectionChanged += (_, _) =>
            {
                reviewed = null;
                preview.Source = null;
                dialog.IsPrimaryButtonEnabled = false;
                if (!scope.IsCurrent()) return;
                var pair = ratio.SelectedIndex switch { 0 => (1, 1), 1 => (16, 9), 2 => (9, 16), _ => (0, 0) };
                if (ChatImageCanvasFit.Plan(width, height, pair.Item1, pair.Item2) is not { } plan)
                {
                    details.Text = T("No padding is needed at this ratio, or the canvas exceeds the local size limit.",
                        "Per queste proporzioni non servono margini, oppure la tela supera il limite consentito.");
                    return;
                }

                var sample = ChatImageCanvasFit.Preview(sourcePixels, width, height, plan, CancellationToken.None);
                if (!scope.IsCurrent()) return;
                var bitmap = new WriteableBitmap(sample.Width, sample.Height);
                using (Stream pixels = bitmap.PixelBuffer.AsStream()) pixels.Write(sample.Pixels);
                bitmap.Invalidate();
                preview.Source = bitmap;
                details.Text = T($"{plan.Width} × {plan.Height} px. Adds transparent margins only. The image is not cropped or resized.",
                    $"{plan.Width} × {plan.Height} px. Aggiunge solo margini trasparenti, senza ritagliare o ridimensionare l’immagine.");
                reviewed = plan;
                dialog.IsPrimaryButtonEnabled = true;
            };
            ratio.SelectedIndex = width >= height ? 2 : 1;
            if (await scope.ShowAsync(dialog) != ContentDialogResult.Primary || reviewed is not { } chosen || !scope.IsCurrent()) return;

            byte[] outputPixels = await Task.Run(() => ChatImageCanvasFit.CopyBgra(sourcePixels, width, height, chosen, ct), ct);
            if (!scope.IsCurrent()) return;
            using var output = new MemoryStream();
            using (var target = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    (uint)chosen.Width, (uint)chosen.Height, 96, 96, outputPixels);
                await encoder.FlushAsync();
                if (!scope.IsCurrent()) return;
                target.Seek(0);
                var saved = await BitmapDecoder.CreateAsync(target);
                if (saved.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                    || saved.PixelWidth != (uint)chosen.Width || saved.PixelHeight != (uint)chosen.Height)
                    throw new InvalidDataException("The saved canvas dimensions did not match the review.");
                var readback = await saved.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                if (!scope.IsCurrent()) return;
                byte[] savedPixels = readback.DetachPixelData();
                if (!await Task.Run(() => savedPixels.AsSpan().SequenceEqual(outputPixels), ct))
                    throw new InvalidDataException("The saved pixels did not match the reviewed canvas.");
            }
            if (scope.IsCurrent() && !await session.SavePaddedImageCopyAsync(owner, source, selectedPath,
                output.ToArray(), chosen.Width, chosen.Height, ct) && scope.IsCurrent())
                ShowTransientStatus(T("The canvas copy was not added to this chat.", "La copia con margini non è stata aggiunta alla chat."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("This image could not be fitted to a transparent canvas.", "Impossibile adattare questa immagine a una tela trasparente."));
        }
    }
}
