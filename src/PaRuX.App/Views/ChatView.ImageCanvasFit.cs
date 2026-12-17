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
        using var reviewCancellation = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
        CancellationToken ct = reviewCancellation.Token;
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
                throw new InvalidDataException("Canvas editing supports PNG and JPEG.");
            int width = checked((int)decoder.OrientedPixelWidth), height = checked((int)decoder.OrientedPixelHeight);
            if (!ChatImageCanvasFit.SupportsSize(width, height))
                throw new InvalidDataException("The image exceeds the canvas pixel bound.");
            var input = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            if (!scope.IsCurrent()) return;
            byte[] sourcePixels = input.DetachPixelData();
            if (sourcePixels.Length != width * height * 4) throw new InvalidDataException("The decoded image size changed.");
            bool hasTransparency = await Task.Run(() => ChatImageCanvasFit.HasTransparency(sourcePixels, width, height, ct), ct);
            if (!scope.IsCurrent()) return;

            var ratio = new ComboBox { Header = T("Canvas size", "Dimensioni della tela") };
            foreach (string label in new[] { "1:1", "16:9", "9:16", T("Original image dimensions", "Dimensioni originali"),
                T("Custom pixel dimensions", "Dimensioni personalizzate in pixel") })
                ratio.Items.Add(label);
            var customWidth = new TextBox
            {
                Header = T("Canvas width (px)", "Larghezza tela (px)"), MaxLength = 12,
                Text = width.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            var customHeight = new TextBox
            {
                Header = T("Canvas height (px)", "Altezza tela (px)"), MaxLength = 12,
                Text = height.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            AutomationProperties.SetAutomationId(customWidth, "Chat_ImageFitCanvas_ExactWidth");
            AutomationProperties.SetAutomationId(customHeight, "Chat_ImageFitCanvas_ExactHeight");
            var exactSize = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            exactSize.Children.Add(customWidth);
            exactSize.Children.Add(customHeight);
            var placement = new ComboBox { Header = T("Image placement", "Posizione dell’immagine") };
            foreach (string label in new[] { T("Center", "Centro"), T("Top", "In alto"), T("Bottom", "In basso"),
                T("Left", "A sinistra"), T("Right", "A destra") })
                placement.Items.Add(label);
            placement.SelectedIndex = 0;
            var background = new ComboBox { Header = T("Canvas background", "Sfondo della tela") };
            background.Items.Add(T("Transparent", "Trasparente"));
            background.Items.Add(T("Solid white", "Bianco coprente"));
            background.Items.Add(T("Solid black", "Nero coprente"));
            background.Items.Add(T("Custom solid color", "Colore coprente personalizzato"));
            background.SelectedIndex = 0;
            var customColor = new TextBox
            {
                Header = T("Opaque color (#RRGGBB)", "Colore coprente (#RRGGBB)"),
                PlaceholderText = "#3C5269", MaxLength = 32, Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(customColor, "Chat_ImageFitCanvas_CustomColor");
            var showOriginal = new CheckBox { Content = T("Show original", "Mostra originale") };
            AutomationProperties.SetAutomationId(showOriginal, "Chat_ImageFitCanvas_ShowOriginal");
            AutomationProperties.SetHelpText(showOriginal,
                T("Compare with the original without clearing your canvas settings. Return to the canvas preview before saving.",
                    "Confronta l’originale senza cancellare le impostazioni della tela. Prima di salvare, torna all’anteprima della tela."));
            var preview = new Image { Stretch = Stretch.Uniform, MaxWidth = 440, MaxHeight = 310 };
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var canvasPreview = new Border
            {
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 117, 121, 125)),
                BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center, Child = preview
            };
            AutomationProperties.SetAutomationId(ratio, "Chat_ImageFitCanvas_Ratio");
            AutomationProperties.SetAutomationId(placement, "Chat_ImageFitCanvas_Placement");
            AutomationProperties.SetAutomationId(preview, "Chat_ImageFitCanvas_Preview");
            AutomationProperties.SetAutomationId(background, "Chat_ImageFitCanvas_Background");
            var body = new StackPanel { Spacing = 8, MaxWidth = 440 };
            body.Children.Add(ratio);
            body.Children.Add(exactSize);
            body.Children.Add(placement);
            body.Children.Add(background);
            body.Children.Add(customColor);
            body.Children.Add(showOriginal);
            body.Children.Add(canvasPreview);
            body.Children.Add(details);
            var dialog = new ContentDialog
            {
                Title = T("Fit image on a canvas", "Adatta l’immagine a una tela"),
                XamlRoot = root,
                Content = new ScrollViewer { Content = body, MaxHeight = 450 },
                PrimaryButtonText = T("Save separate PNG", "Salva PNG separato"),
                IsPrimaryButtonEnabled = false,
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
            var review = new ChatImageCanvasFit.Review();
            ChatImageCanvasFit.Choice? CurrentChoice()
            {
                ChatImageCanvasFit.Background? chosenBackground = background.SelectedIndex switch
                {
                    0 => ChatImageCanvasFit.Background.Transparent,
                    1 => ChatImageCanvasFit.Background.White,
                    2 => ChatImageCanvasFit.Background.Black,
                    3 => ChatImageCanvasFit.Background.Custom,
                    _ => null
                };
                ChatImageCanvasFit.Placement? chosenPlacement = placement.SelectedIndex switch
                {
                    0 => ChatImageCanvasFit.Placement.Center,
                    1 => ChatImageCanvasFit.Placement.Top,
                    2 => ChatImageCanvasFit.Placement.Bottom,
                    3 => ChatImageCanvasFit.Placement.Left,
                    4 => ChatImageCanvasFit.Placement.Right,
                    _ => null
                };
                if (chosenBackground is not { } paint || chosenPlacement is not { } align) return null;
                var color = paint == ChatImageCanvasFit.Background.Custom
                    ? ChatImageCanvasFit.ParseCustomColor(customColor.Text) : null;
                if (!ChatImageCanvasFit.IsValidBackground(paint, color)) return null;
                var layout = ratio.SelectedIndex switch
                {
                    0 => ChatImageCanvasFit.Plan(width, height, 1, 1, paint, align),
                    1 => ChatImageCanvasFit.Plan(width, height, 16, 9, paint, align),
                    2 => ChatImageCanvasFit.Plan(width, height, 9, 16, paint, align),
                    3 => ChatImageCanvasFit.PlanAtOriginalSize(width, height, paint),
                    4 => ChatImageCanvasFit.PlanExact(width, height, customWidth.Text, customHeight.Text, paint, align),
                    _ => null
                };
                return layout is { } plan && ((plan.Width, plan.Height) != (width, height) || hasTransparency)
                    ? new(plan, paint, color) : null;
            }

            void RefreshPreview()
            {
                bool retired = review.RetirePreview();
                preview.Source = null;
                dialog.IsPrimaryButtonEnabled = false;
                if (retired)
                {
                    reviewCancellation.Cancel();
                    return;
                }
                if (!scope.IsCurrent()) return;
                if (showOriginal.IsChecked == true)
                {
                    (byte[] Pixels, int Width, int Height) original;
                    try { original = ChatImageCanvasFit.PreviewOriginal(sourcePixels, width, height, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    if (!SetPreviewBitmap(original, () => scope.IsCurrent() && showOriginal.IsChecked == true)) return;
                    details.Text = T($"Original preview · {width} × {height} px. Canvas settings are kept.",
                        $"Anteprima originale · {width} × {height} px. Le impostazioni della tela restano.");
                    return;
                }
                if (CurrentChoice() is not { } choice)
                {
                    details.Text = background.SelectedIndex == 3 && ChatImageCanvasFit.ParseCustomColor(customColor.Text) is null
                        ? T("Enter one opaque color as #RRGGBB, for example #3C5269.",
                            "Inserisci un colore coprente nel formato #RRGGBB, per esempio #3C5269.")
                        : ratio.SelectedIndex == 4
                        ? T("Enter whole pixel dimensions that contain the image and fit the local size limit. An unchanged transparent canvas cannot be saved.",
                            "Inserisci dimensioni intere in pixel che contengano l’immagine e rispettino il limite locale. Una tela trasparente invariata non può essere salvata.")
                        : T("This selection would not change the image, or the canvas exceeds the local size limit.",
                            "Questa scelta non modifica l’immagine, oppure la tela supera il limite consentito.");
                    return;
                }

                var (plan, paint, color) = choice;
                (byte[] Pixels, int Width, int Height) sample;
                try { sample = ChatImageCanvasFit.Preview(sourcePixels, width, height, plan, ct, paint, color); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                bool Current() => scope.IsCurrent() && showOriginal.IsChecked != true && CurrentChoice() == choice;
                if (!SetPreviewBitmap(sample, Current) || !Current()) return;
                details.Text = paint switch
                {
                    ChatImageCanvasFit.Background.White => T($"{plan.Width} × {plan.Height} px. White fills the canvas and any transparency. No crop or resize.",
                        $"{plan.Width} × {plan.Height} px. Il bianco riempie la tela e le zone trasparenti. Nessun ritaglio o ridimensionamento."),
                    ChatImageCanvasFit.Background.Black => T($"{plan.Width} × {plan.Height} px. Black fills the canvas and any transparency. No crop or resize.",
                        $"{plan.Width} × {plan.Height} px. Il nero riempie la tela e le zone trasparenti. Nessun ritaglio o ridimensionamento."),
                    ChatImageCanvasFit.Background.Custom => T(
                        $"{plan.Width} × {plan.Height} px. {color!.Value.Hex} fills the canvas and any transparency. No crop or resize.",
                        $"{plan.Width} × {plan.Height} px. Il colore {color!.Value.Hex} riempie la tela e le zone trasparenti. Nessun ritaglio o ridimensionamento."),
                    _ => T($"{plan.Width} × {plan.Height} px. Adds transparent margins only. The image is not cropped or resized.",
                        $"{plan.Width} × {plan.Height} px. Aggiunge solo margini trasparenti, senza ritagliare o ridimensionare l’immagine.")
                };
                if (!Current()) return;
                review.MarkPreviewed(choice);
                dialog.IsPrimaryButtonEnabled = true;
            }

            bool SetPreviewBitmap((byte[] Pixels, int Width, int Height) sample, Func<bool> current)
            {
                if (!current()) return false;
                var bitmap = new WriteableBitmap(sample.Width, sample.Height);
                using (Stream pixels = bitmap.PixelBuffer.AsStream()) pixels.Write(sample.Pixels);
                bitmap.Invalidate();
                if (!current()) return false;
                preview.Source = bitmap;
                return true;
            }

            bool StillReviewed() => !ct.IsCancellationRequested && scope.IsCurrent()
                && showOriginal.IsChecked != true && review.CanUse(CurrentChoice());
            showOriginal.Checked += (_, _) => RefreshPreview();
            showOriginal.Unchecked += (_, _) => RefreshPreview();
            ratio.SelectionChanged += (_, _) =>
            {
                exactSize.Visibility = ratio.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
                RefreshPreview();
            };
            customWidth.TextChanged += (_, _) => { if (ratio.SelectedIndex == 4) RefreshPreview(); };
            customHeight.TextChanged += (_, _) => { if (ratio.SelectedIndex == 4) RefreshPreview(); };
            background.SelectionChanged += (_, _) =>
            {
                customColor.Visibility = background.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
                RefreshPreview();
            };
            customColor.TextChanged += (_, _) => { if (background.SelectedIndex == 3) RefreshPreview(); };
            placement.SelectionChanged += (_, _) => RefreshPreview();
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!scope.IsCurrent() || showOriginal.IsChecked == true || !review.TryConfirm(CurrentChoice())) args.Cancel = true;
            };
            ratio.SelectedIndex = width >= height ? 2 : 1;
            if (await scope.ShowAsync(dialog) != ContentDialogResult.Primary || review.Accepted is not { } chosen
                || !StillReviewed()) return;

            var (chosenLayout, chosenBackground, chosenColor) = chosen;
            byte[] outputPixels = await Task.Run(() => ChatImageCanvasFit.CopyBgra(sourcePixels, width, height,
                chosenLayout, ct, chosenBackground, chosenColor), ct);
            if (!StillReviewed()) return;
            using var output = new MemoryStream();
            using (var target = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    (uint)chosenLayout.Width, (uint)chosenLayout.Height, 96, 96, outputPixels);
                await encoder.FlushAsync();
                if (!StillReviewed()) return;
                target.Seek(0);
                var saved = await BitmapDecoder.CreateAsync(target);
                if (saved.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                    || saved.PixelWidth != (uint)chosenLayout.Width || saved.PixelHeight != (uint)chosenLayout.Height)
                    throw new InvalidDataException("The saved canvas dimensions did not match the review.");
                var readback = await saved.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                if (!StillReviewed()) return;
                byte[] savedPixels = readback.DetachPixelData();
                if (!await Task.Run(() => savedPixels.AsSpan().SequenceEqual(outputPixels), ct))
                    throw new InvalidDataException("The saved pixels did not match the reviewed canvas.");
            }
            if (StillReviewed() && !await session.SavePaddedImageCopyAsync(owner, source, selectedPath,
                output.ToArray(), chosenLayout.Width, chosenLayout.Height, ct, chosenBackground, chosenColor) && StillReviewed())
                ShowTransientStatus(T("The canvas copy was not added to this chat.", "La copia con margini non è stata aggiunta alla chat."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("This image could not be fitted to the selected canvas.", "Impossibile adattare questa immagine alla tela selezionata."));
        }
    }
}
