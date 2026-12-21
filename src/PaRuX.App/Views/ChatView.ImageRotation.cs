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
    private sealed record ExactStoryboardTransform(byte[] Png, Func<bool> OwnsReview, CancellationToken Token,
        Func<Task<bool>> CheckpointIsCurrent, Func<byte[], int, int, CancellationToken, Task<bool>> Save);

    private async Task ShowChatImageRotationAsync(Conversation owner, ChatAttachment source,
        ExactStoryboardTransform? storyboard = null)
    {
        ChatSession session = ChatSession.Current;
        string selectedPath = source.LocalPath;
        if (XamlRoot is not { } root || !IsChatCropSource(source) || GamingManager.Current.IsActive
            || !session.CanEditChatMedia(owner, source, selectedPath)) return;

        using var scope = new ImageTransformScope(this, root, session, owner, source, selectedPath);
        using var storyboardRetirement = storyboard?.Token.Register(scope.Cancel);
        using var editLifetime = CancellationTokenSource.CreateLinkedTokenSource(scope.Token, storyboard?.Token ?? default);
        CancellationToken ct = editLifetime.Token;
        bool StillAllowed() => !ct.IsCancellationRequested && scope.IsCurrent()
            && (storyboard?.OwnsReview() ?? true);
        try
        {
            if (!StillAllowed()) return;
            // The storyboard path consumes only the frozen, receipt-verified
            // PNG. The ordinary attachment editor keeps its existing open path.
            using Stream file = storyboard is null ? OpenOrdinaryImage() : new MemoryStream(storyboard.Png, writable: false);
            using var stream = file.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                && (storyboard is not null || decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId))
                throw new InvalidDataException("Image transforms support PNG and JPEG files.");
            if (decoder.OrientedPixelWidth > int.MaxValue || decoder.OrientedPixelHeight > int.MaxValue
                || !ChatImageCropGeometry.IsSupportedSize((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight))
                throw new InvalidDataException("Image dimensions exceed the transform limit.");

            int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
            if (!StillAllowed()) return;
            var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            byte[] original = provider.DetachPixelData();
            if (original.Length != width * height * 4 || !StillAllowed()) return;

            int turns = 0;
            var image = new Image { Stretch = Stretch.Uniform, MaxHeight = 310, MaxWidth = 440 };
            AutomationProperties.SetAutomationId(image, "Chat_ImageRotation_Preview");
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var left = new Button { Content = T("Rotate left", "Ruota a sinistra") };
            var right = new Button { Content = T("Rotate right", "Ruota a destra") };
            AutomationProperties.SetAutomationId(left, "Chat_ImageRotation_Left");
            AutomationProperties.SetAutomationId(right, "Chat_ImageRotation_Right");
            var mirror = new CheckBox { Content = T("Mirror left to right", "Specchia da sinistra a destra") };
            AutomationProperties.SetAutomationId(mirror, "Chat_ImageRotation_MirrorHorizontal");
            var verticalMirror = new CheckBox { Content = T("Mirror top to bottom", "Specchia dall’alto in basso") };
            AutomationProperties.SetAutomationId(verticalMirror, "Chat_ImageRotation_MirrorVertical");
            var grayscale = new CheckBox { Content = T("Convert to grayscale", "Converti in scala di grigi") };
            AutomationProperties.SetAutomationId(grayscale, "Chat_ImageRotation_Grayscale");
            var brightness = new Slider
            {
                Header = T("Brightness", "Luminosità"),
                Minimum = ChatImageQuarterTurn.MinimumBrightness, Maximum = ChatImageQuarterTurn.MaximumBrightness,
                Value = ChatImageQuarterTurn.NeutralBrightness, StepFrequency = 5, SmallChange = 5
            };
            AutomationProperties.SetAutomationId(brightness, "Chat_ImageRotation_Brightness");
            AutomationProperties.SetHelpText(brightness, T("100% is unchanged. Preview only until you save a separate copy.",
                "Il 100% lascia l’immagine invariata. È solo un’anteprima finché non salvi una copia separata."));
            var saturation = new Slider
            {
                Header = T("Color saturation", "Saturazione del colore"), Minimum = 0,
                Maximum = ChatImageQuarterTurn.MaximumSaturation, Value = ChatImageQuarterTurn.NeutralSaturation,
                StepFrequency = 5, SmallChange = 5
            };
            AutomationProperties.SetAutomationId(saturation, "Chat_ImageRotation_Saturation");
            AutomationProperties.SetHelpText(saturation,
                T("100% is unchanged; 0% removes color. The grayscale checkbox overrides this adjustment.",
                    "Il 100% lascia i colori invariati; lo 0% li rimuove. La casella scala di grigi prevale su questa regolazione."));
            var contrast = new Slider
            {
                Header = T("Contrast", "Contrasto"),
                Minimum = ChatImageQuarterTurn.MinimumContrast, Maximum = ChatImageQuarterTurn.MaximumContrast,
                Value = ChatImageQuarterTurn.NeutralContrast, StepFrequency = 5, SmallChange = 5
            };
            AutomationProperties.SetAutomationId(contrast, "Chat_ImageRotation_Contrast");
            AutomationProperties.SetHelpText(contrast, T("100% is unchanged. Lower contrast softens light and dark differences.",
                "Il 100% lascia l’immagine invariata. Un contrasto più basso attenua le differenze tra chiari e scuri."));
            var midtones = new Slider
            {
                Header = T("Midtones", "Mezzitoni"),
                Minimum = ChatImageQuarterTurn.MinimumMidtones, Maximum = ChatImageQuarterTurn.MaximumMidtones,
                Value = ChatImageQuarterTurn.NeutralMidtones, StepFrequency = 5, SmallChange = 5
            };
            AutomationProperties.SetAutomationId(midtones, "Chat_ImageRotation_Midtones");
            AutomationProperties.SetHelpText(midtones,
                T("Above 100% lightens midtones without changing pure black or white at this step.",
                    "Oltre il 100% schiarisce i mezzitoni senza alterare il nero e il bianco puri in questo passaggio."));
            var warmth = new Slider
            {
                Header = T("Color warmth", "Tonalità calda o fredda"),
                Minimum = -ChatImageQuarterTurn.MaximumWarmth, Maximum = ChatImageQuarterTurn.MaximumWarmth,
                Value = 0, StepFrequency = 5, SmallChange = 5
            };
            AutomationProperties.SetAutomationId(warmth, "Chat_ImageRotation_Warmth");
            AutomationProperties.SetHelpText(warmth, T(
                "Negative settings cool the color, positive settings warm it. Grayscale and zero saturation override this adjustment.",
                "I valori negativi raffreddano i colori, quelli positivi li scaldano. Scala di grigi e saturazione zero prevalgono su questa regolazione."));
            var reset = new Button { Content = T("Reset edits", "Azzera modifiche"), IsEnabled = false };
            AutomationProperties.SetAutomationId(reset, "Chat_ImageRotation_Reset");
            AutomationProperties.SetHelpText(reset, T("Restore the original preview without saving.",
                "Ripristina l’anteprima originale senza salvare."));
            var undo = new Button { Content = T("Undo edit", "Annulla modifica"), IsEnabled = false };
            var redo = new Button { Content = T("Redo edit", "Ripeti modifica"), IsEnabled = false };
            AutomationProperties.SetAutomationId(undo, "Chat_ImageRotation_Undo");
            AutomationProperties.SetAutomationId(redo, "Chat_ImageRotation_Redo");
            var showOriginal = new CheckBox { Content = T("Show original", "Mostra originale") };
            AutomationProperties.SetAutomationId(showOriginal, "Chat_ImageRotation_ShowOriginal");
            AutomationProperties.SetHelpText(showOriginal, T("Compare without clearing any edits. Return to the edited preview before saving.",
                "Confronta senza cancellare le modifiche. Torna all’anteprima modificata prima di salvare."));
            var compare = new CheckBox { Content = T("Compare side by side", "Confronta affiancate"), IsEnabled = false };
            AutomationProperties.SetAutomationId(compare, "Chat_ImageRotation_SideBySide");
            AutomationProperties.SetHelpText(compare, T("View the original and the edited preview together. Return to the edited preview before saving.",
                "Mostra insieme l’originale e l’anteprima modificata. Torna all’anteprima modificata prima di salvare."));
            var comparison = new Grid { ColumnSpacing = 10, RowSpacing = 4, Visibility = Visibility.Collapsed };
            comparison.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            comparison.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            comparison.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            comparison.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var originalLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var editedLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var originalThumbnail = new Image { Stretch = Stretch.Uniform, MaxHeight = 210 };
            var editedThumbnail = new Image { Stretch = Stretch.Uniform, MaxHeight = 210 };
            AutomationProperties.SetAutomationId(originalThumbnail, "Chat_ImageRotation_ComparisonOriginal");
            AutomationProperties.SetAutomationId(editedThumbnail, "Chat_ImageRotation_ComparisonEdited");
            Grid.SetColumn(editedLabel, 1);
            Grid.SetColumn(editedThumbnail, 1);
            Grid.SetRow(originalThumbnail, 1);
            Grid.SetRow(editedThumbnail, 1);
            comparison.Children.Add(originalLabel);
            comparison.Children.Add(editedLabel);
            comparison.Children.Add(originalThumbnail);
            comparison.Children.Add(editedThumbnail);
            var originalChoice = new ChatImageQuarterTurn.Choice(0, false, false, false, ChatImageQuarterTurn.NeutralBrightness);
            WriteableBitmap? originalPreview = null;
            (ChatImageQuarterTurn.Choice Choice, WriteableBitmap Bitmap)? editedPreview = null;
            bool IsSideBySide() => storyboard is null && compare.IsChecked == true;
            bool IsComparing() => showOriginal.IsChecked == true || IsSideBySide();
            bool resetting = false;
            var content = new StackPanel { Spacing = 8, MaxWidth = 440 };
            content.Children.Add(image);
            if (storyboard is null) content.Children.Add(comparison);
            content.Children.Add(showOriginal);
            if (storyboard is null) content.Children.Add(compare);
            content.Children.Add(ArrangeImageViewerCommands(2, left, right));
            content.Children.Add(mirror);
            content.Children.Add(verticalMirror);
            content.Children.Add(grayscale);
            content.Children.Add(brightness);
            content.Children.Add(saturation);
            content.Children.Add(contrast);
            content.Children.Add(midtones);
            content.Children.Add(warmth);
            content.Children.Add(ArrangeImageViewerCommands(2, undo, redo));
            content.Children.Add(reset);
            content.Children.Add(details);
            var dialog = new ContentDialog
            {
                Title = T("Edit an image copy", "Modifica una copia dell’immagine"),
                XamlRoot = root,
                Content = new ScrollViewer { Content = content, MaxHeight = 450 },
                PrimaryButtonText = T("Save image copy", "Salva copia dell’immagine"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false
            };
            var review = new ChatImageQuarterTurn.Review();
            var history = new ChatImageQuarterTurn.EditHistory();
            ChatImageQuarterTurn.Choice ReadChoice() => new(turns, mirror.IsChecked == true,
                verticalMirror.IsChecked == true, grayscale.IsChecked == true, (int)Math.Round(brightness.Value),
                (int)Math.Round(saturation.Value), (int)Math.Round(contrast.Value), (int)Math.Round(midtones.Value), (int)Math.Round(warmth.Value));
            bool StillReviewed() => StillAllowed() && !IsComparing() && review.CanSave(ReadChoice());
            AutomationProperties.SetAutomationId(dialog, "Chat_ImageRotation_Dialog");
            left.Click += (_, _) => Step(3);
            right.Click += (_, _) => Step(1);
            mirror.Checked += (_, _) => RefreshFromControl();
            mirror.Unchecked += (_, _) => RefreshFromControl();
            verticalMirror.Checked += (_, _) => RefreshFromControl();
            verticalMirror.Unchecked += (_, _) => RefreshFromControl();
            grayscale.Checked += (_, _) => RefreshFromControl();
            grayscale.Unchecked += (_, _) => RefreshFromControl();
            brightness.ValueChanged += (_, _) => RefreshFromControl();
            saturation.ValueChanged += (_, _) => RefreshFromControl();
            contrast.ValueChanged += (_, _) => RefreshFromControl();
            midtones.ValueChanged += (_, _) => RefreshFromControl();
            warmth.ValueChanged += (_, _) => RefreshFromControl();
            showOriginal.Checked += (_, _) => { if (StillAllowed()) Refresh(); };
            showOriginal.Unchecked += (_, _) => { if (StillAllowed()) Refresh(); };
            compare.Checked += (_, _) => { if (storyboard is null && StillAllowed()) Refresh(); };
            compare.Unchecked += (_, _) => { if (storyboard is null && StillAllowed()) Refresh(); };
            reset.Click += (_, _) => ResetPendingEdits();
            undo.Click += (_, _) => ApplyHistory(moveBack: true);
            redo.Click += (_, _) => ApplyHistory(moveBack: false);
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (resetting || IsComparing() || !StillAllowed() || !review.TryConfirm(ReadChoice())) args.Cancel = true;
            };
            Refresh();
            if (!StillAllowed()) return;
            if (storyboard is not null && (!StillAllowed() || !await storyboard.CheckpointIsCurrent() || !StillAllowed())) return;
            ContentDialogResult choice = await scope.ShowAsync(dialog);
            if (choice != ContentDialogResult.Primary || review.Accepted is not { } accepted || !StillReviewed()) return;

            var result = await Task.Run(() =>
            {
                var transformed = ChatImageQuarterTurn.CopyBgra(original, width, height, accepted, ct);
                ChatImageQuarterTurn.PrepareStraightPngPixels(transformed.Pixels, ct);
                return transformed;
            }, ct);
            if (!StillReviewed()) return;
            using var output = new MemoryStream();
            using (var outputStream = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    (uint)result.Width, (uint)result.Height, 96, 96, result.Pixels);
                await encoder.FlushAsync();
                if (!StillReviewed()) return;
                outputStream.Seek(0);
                BitmapDecoder savedCopy = await BitmapDecoder.CreateAsync(outputStream);
                if (savedCopy.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                    || savedCopy.OrientedPixelWidth != (uint)result.Width || savedCopy.OrientedPixelHeight != (uint)result.Height)
                    throw new InvalidDataException("The generated image copy did not match its reviewed dimensions.");
                if (!StillReviewed()) return;
                var readback = await savedCopy.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                if (!StillReviewed()) return;
                byte[] savedPixels = readback.DetachPixelData();
                if (!await Task.Run(() => ChatImageQuarterTurn.MatchesStraightPngReadback(result.Pixels, savedPixels, ct), ct))
                    throw new InvalidDataException("The generated image copy did not match its reviewed pixels.");
            }
            if (!StillReviewed()) return;
            bool geometryChanged = !accepted.HasIdenticalGeometry;
            bool saved = storyboard is not null
                ? await storyboard.Save(output.ToArray(), result.Width, result.Height, ct)
                : await session.SaveTransformedImageCopyAsync(owner, source, selectedPath, output.ToArray(),
                    result.Width, result.Height, geometryChanged && accepted.Turns != 0,
                    geometryChanged && (accepted.Mirror || accepted.VerticalMirror), accepted.Grayscale, accepted.Brightness,
                    accepted.Saturation, accepted.Contrast, accepted.Midtones, accepted.Warmth, ct);
            if (!saved && StillReviewed())
                ShowTransientStatus(T("The image copy was not added to this chat.", "La copia dell’immagine non è stata aggiunta alla chat."));

            FileStream OpenOrdinaryImage()
            {
                if (!Path.IsPathFullyQualified(selectedPath)) throw new InvalidDataException("A local image path is required.");
                string path = Path.GetFullPath(selectedPath);
                if (path.StartsWith(@"\\", StringComparison.Ordinal)
                    || new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)
                    || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Redirected or network images cannot be edited here.");
                for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory != null; directory = directory.Parent)
                    if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException("The selected image directory is redirected.");

                var local = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    if (local.Length is > 0 and <= 32L * 1024 * 1024) return local;
                    throw new InvalidDataException("Image exceeds the transform limit.");
                }
                catch { local.Dispose(); throw; }
            }

            void Step(int delta)
            {
                if (!StillAllowed() || IsComparing()) return;
                turns = (turns + delta) % 4;
                Refresh();
            }

            void RefreshFromControl()
            {
                if (!resetting && StillAllowed() && !IsComparing()) Refresh();
            }

            void ApplyHistory(bool moveBack)
            {
                if (resetting || !StillAllowed() || IsComparing() || review.Accepted is not null) return;
                if ((moveBack ? history.Undo() : history.Redo()) is not { } settings) return;
                resetting = true;
                try
                {
                    turns = settings.Turns;
                    mirror.IsChecked = settings.Mirror;
                    verticalMirror.IsChecked = settings.VerticalMirror;
                    grayscale.IsChecked = settings.Grayscale;
                    brightness.Value = settings.Brightness;
                    saturation.Value = settings.Saturation;
                    contrast.Value = settings.Contrast;
                    midtones.Value = settings.Midtones;
                    warmth.Value = settings.Warmth;
                }
                finally { resetting = false; }
                if (StillAllowed()) Refresh();
            }

            void ResetPendingEdits()
            {
                if (resetting || !reset.IsEnabled || !StillAllowed() || IsComparing()) return;
                resetting = true;
                try
                {
                    turns = 0;
                    mirror.IsChecked = false;
                    verticalMirror.IsChecked = false;
                    grayscale.IsChecked = false;
                    brightness.Value = ChatImageQuarterTurn.NeutralBrightness;
                    saturation.Value = ChatImageQuarterTurn.NeutralSaturation;
                    contrast.Value = ChatImageQuarterTurn.NeutralContrast;
                    midtones.Value = ChatImageQuarterTurn.NeutralMidtones;
                    warmth.Value = 0;
                }
                finally { resetting = false; }
                if (StillAllowed()) Refresh();
            }

            WriteableBitmap RenderPreview(ChatImageQuarterTurn.Choice displayed)
            {
                var preview = ChatImageQuarterTurn.PreviewBgra(original, width, height, displayed, ct);
                var bitmap = new WriteableBitmap(preview.Width, preview.Height);
                using (Stream pixels = bitmap.PixelBuffer.AsStream())
                    pixels.Write(preview.Pixels, 0, preview.Pixels.Length);
                bitmap.Invalidate();
                return bitmap;
            }

            void Refresh()
            {
                if (!StillAllowed()) return;
                dialog.IsPrimaryButtonEnabled = false;
                undo.IsEnabled = redo.IsEnabled = false;
                if (!review.BeginPreview())
                {
                    editLifetime.Cancel();
                    return;
                }
                var next = ReadChoice();
                if (!next.IsValid) return;
                bool sideBySide = IsSideBySide();
                bool showingOriginal = showOriginal.IsChecked == true;
                bool comparing = sideBySide || showingOriginal;
                var displayed = showingOriginal ? originalChoice : next;
                WriteableBitmap bitmap;
                if (comparing)
                {
                    // Comparing is read-only: both bounded thumbnails already belong
                    // to the current decoded image, and the edited one to this exact draft.
                    if (originalPreview is null || (sideBySide && editedPreview?.Choice != next)) return;
                    bitmap = originalPreview;
                }
                else if (editedPreview is { } cached && cached.Choice == next)
                {
                    bitmap = cached.Bitmap;
                }
                else
                {
                    bitmap = displayed == originalChoice && originalPreview is not null ? originalPreview : RenderPreview(displayed);
                }
                if (!StillAllowed() || ReadChoice() != next || IsSideBySide() != sideBySide
                    || (showOriginal.IsChecked == true) != showingOriginal) return;
                if (!comparing)
                {
                    if (next == originalChoice) originalPreview = bitmap;
                    editedPreview = (next, bitmap);
                }
                int outputWidth = (next.Turns & 1) == 0 ? width : height;
                int outputHeight = (next.Turns & 1) == 0 ? height : width;
                image.Visibility = sideBySide ? Visibility.Collapsed : Visibility.Visible;
                comparison.Visibility = sideBySide ? Visibility.Visible : Visibility.Collapsed;
                if (sideBySide)
                {
                    originalLabel.Text = T($"Original · {width} × {height} px", $"Originale · {width} × {height} px");
                    editedLabel.Text = T($"Edited preview · {outputWidth} × {outputHeight} px",
                        $"Anteprima modificata · {outputWidth} × {outputHeight} px");
                    AutomationProperties.SetName(originalThumbnail, originalLabel.Text);
                    AutomationProperties.SetName(editedThumbnail, editedLabel.Text);
                    originalThumbnail.Source = originalPreview;
                    editedThumbnail.Source = editedPreview?.Bitmap;
                }
                else
                {
                    originalThumbnail.Source = null;
                    editedThumbnail.Source = null;
                    image.Source = bitmap;
                }
                showOriginal.IsEnabled = !sideBySide;
                compare.IsEnabled = storyboard is null && !showingOriginal && (sideBySide || !next.IsIdentity);
                details.Text = T($"{next.Turns * 90}° clockwise · {outputWidth} × {outputHeight} px. The original is unchanged.",
                    $"{next.Turns * 90}° in senso orario · {outputWidth} × {outputHeight} px. L’originale non cambia.");
                left.IsEnabled = right.IsEnabled = mirror.IsEnabled = verticalMirror.IsEnabled = grayscale.IsEnabled =
                    brightness.IsEnabled = contrast.IsEnabled = midtones.IsEnabled = !comparing;
                saturation.IsEnabled = !comparing && !next.Grayscale;
                warmth.IsEnabled = !comparing && !next.Grayscale && next.Saturation != 0;
                if (ChatImageQuarterTurn.UsesColorWarmth(next.Grayscale, next.Saturation, next.Warmth))
                    details.Text += next.Warmth > 0
                        ? T($" Warmer tones: +{next.Warmth}%.", $" Toni più caldi: +{next.Warmth}%.")
                        : T($" Cooler tones: {next.Warmth}%.", $" Toni più freddi: {next.Warmth}%.");
                if (next.Grayscale) details.Text += T(" Grayscale.", " Scala di grigi.");
                else if (next.Saturation != ChatImageQuarterTurn.NeutralSaturation)
                    details.Text += T($" Saturation: {next.Saturation}%.", $" Saturazione: {next.Saturation}%.");
                if (next.Contrast != ChatImageQuarterTurn.NeutralContrast)
                    details.Text += T($" Contrast: {next.Contrast}%.", $" Contrasto: {next.Contrast}%.");
                if (next.Midtones != ChatImageQuarterTurn.NeutralMidtones)
                    details.Text += T($" Midtones: {next.Midtones}%.", $" Mezzitoni: {next.Midtones}%.");
                if (next.Brightness != ChatImageQuarterTurn.NeutralBrightness)
                    details.Text += T($" Brightness: {next.Brightness}%.", $" Luminosità: {next.Brightness}%.");
                if (next.IsIdentity && next.Turns != 0)
                    details.Text = T("These edits cancel each other. No copy is needed.",
                        "Queste modifiche si annullano a vicenda. Non serve salvare una copia.");
                if (sideBySide)
                    details.Text = T("Both previews use this image and your current edits. Turn off Compare side by side before saving.",
                        "Le anteprime usano questa immagine e le modifiche correnti. Disattiva Confronta affiancate prima di salvare.");
                else if (showingOriginal)
                    details.Text = T($"Original preview · {width} × {height} px. Edits are kept. Uncheck Show original to review and save the edited copy.",
                        $"Anteprima originale · {width} × {height} px. Le modifiche restano. Disattiva Mostra originale per rivedere e salvare la copia modificata.");
                if (!StillAllowed() || ReadChoice() != next || IsSideBySide() != sideBySide
                    || (showOriginal.IsChecked == true) != showingOriginal) return;
                if (!comparing)
                {
                    review.MarkRendered(displayed);
                    history.Record(next);
                }
                undo.IsEnabled = !comparing && history.CanUndo;
                redo.IsEnabled = !comparing && history.CanRedo;
                dialog.IsPrimaryButtonEnabled = !comparing && !next.IsIdentity;
                reset.IsEnabled = !comparing && (next.Turns != 0 || next.Mirror || next.VerticalMirror || next.Grayscale
                    || next.Brightness != ChatImageQuarterTurn.NeutralBrightness
                    || next.Saturation != ChatImageQuarterTurn.NeutralSaturation
                    || next.Contrast != ChatImageQuarterTurn.NeutralContrast
                    || next.Midtones != ChatImageQuarterTurn.NeutralMidtones || next.Warmth != 0);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (StillAllowed())
                ShowTransientStatus(T("This image could not be edited locally.", "Non è stato possibile modificare l’immagine in locale."));
        }
    }

    /// <summary>The review and copy share the original view, chat and attachment lifetime.</summary>
    private sealed class ImageTransformScope : IDisposable
    {
        private readonly ChatView _view;
        private readonly XamlRoot _root;
        private readonly ChatSession _session;
        private readonly Conversation _owner;
        private readonly ChatAttachment _source;
        private readonly string _selectedPath;
        private readonly GamingManager _gaming;
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly long _visibilityCallback;
        private ContentDialog? _showing;

        internal CancellationToken Token { get; }

        internal ImageTransformScope(ChatView view, XamlRoot root, ChatSession session, Conversation owner,
            ChatAttachment source, string selectedPath)
        {
            _view = view;
            _root = root;
            _session = session;
            _owner = owner;
            _source = source;
            _selectedPath = selectedPath;
            _gaming = GamingManager.Current;
            _dispatcher = view.DispatcherQueue;
            Token = _lifetime.Token;

            // Register before decoding or showing the dialog. Reloading the same
            // XamlRoot or coming back to this chat does not renew the review.
            session.ConversationChanged += Revoke;
            view.Unloaded += OnUnloaded;
            _visibilityCallback = view.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                // A cached Chat can be hidden without being unloaded.
                if (view.Visibility != Visibility.Visible) Revoke();
            });
            _gaming.StateChanged += OnGamingChanged;
        }

        internal bool IsCurrent()
        {
            if (Token.IsCancellationRequested) return false;
            if (!_gaming.IsActive && _view.IsLoaded && _view.Visibility == Visibility.Visible
                && ReferenceEquals(_view.XamlRoot, _root)
                && _session.CanEditChatMedia(_owner, _source, _selectedPath)) return true;
            Revoke();
            return false;
        }

        internal async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
        {
            if (!IsCurrent()) return ContentDialogResult.None;
            dialog.PrimaryButtonClick += (_, args) => { if (!IsCurrent()) args.Cancel = true; };
            _showing = dialog;
            try { return await dialog.ShowAsync(); }
            finally { _showing = null; }
        }

        internal void Cancel() => Revoke();

        private void Revoke()
        {
            try { _lifetime.Cancel(); }
            catch (ObjectDisposedException) { return; }
            _dispatcher.TryEnqueue(() =>
            {
                try { _showing?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }

        private void OnUnloaded(object sender, RoutedEventArgs args) => Revoke();
        private void OnGamingChanged(object? sender, EventArgs args) { if (_gaming.IsActive) Revoke(); }

        public void Dispose()
        {
            _showing = null;
            _session.ConversationChanged -= Revoke;
            _view.Unloaded -= OnUnloaded;
            _view.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallback);
            _gaming.StateChanged -= OnGamingChanged;
            _lifetime.Dispose();
        }
    }
}
