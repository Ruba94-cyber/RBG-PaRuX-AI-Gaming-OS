using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Path = System.IO.Path;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private static bool IsChatCropSource(ChatAttachment source) =>
        source.MediaType is "image/png" or "image/jpeg";

    private async Task ShowChatImageCropAsync(Conversation owner, ChatAttachment source, bool opaqueCover = false)
    {
        ChatSession session = ChatSession.Current;
        if (session.IsBusy || !session.CanEditChatMedia(owner, source) || !IsChatCropSource(source) || XamlRoot is not { } root) return;
        string selectedPath = source.LocalPath;
        // Manual and preset crops are the same review. Returning to the original chat
        // or leaving Gaming Mode cannot revive work from an interrupted dialog or save.
        using var scope = new ImageTransformScope(this, root, session, owner, source, selectedPath);
        CancellationToken ct = scope.Token;
        bool reviewingRectangleGrayscale = false;
        try
        {
            if (!scope.IsCurrent()) return;
            if (!Path.IsPathFullyQualified(selectedPath)) throw new InvalidDataException("A local image path is required.");
            string path = Path.GetFullPath(selectedPath);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Redirected or network images are not edited here.");
            if (opaqueCover && new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                throw new InvalidDataException("Opaque cover requires an ordinary local image volume.");
            for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory != null; directory = directory.Parent)
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("The selected source directory is redirected.");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > 32L * 1024 * 1024) throw new InvalidDataException("Image file exceeds the crop limit.");
            using var stream = file.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                && decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId)
                throw new InvalidDataException("This crop workflow supports PNG and JPEG files.");
            // The preview, typed bounds, region mask and saved copy must all
            // use the same displayed orientation, including camera JPEGs.
            if (decoder.OrientedPixelWidth > int.MaxValue || decoder.OrientedPixelHeight > int.MaxValue
                || !ChatImageCropGeometry.IsSupportedSize((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight))
                throw new InvalidDataException("Image dimensions exceed the crop limit.");
            int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
            if (opaqueCover && !ChatImageOpaqueCover.SupportsSize(width, height))
            {
                if (scope.IsCurrent())
                    ShowTransientStatus(T("Opaque cover supports images up to 8.5 million pixels.",
                        "L’oscuramento supporta immagini fino a 8,5 milioni di pixel."));
                return;
            }
            var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            byte[] original = provider.DetachPixelData();
            if (original.Length != width * height * 4 || !CanEditSelection())
                return;

            ChatImageCropBounds? trimArea = null;
            if (!opaqueCover && source.MediaType == "image/png" && decoder.DecoderInformation.CodecId == BitmapDecoder.PngDecoderId)
            {
                trimArea = await Task.Run(() => ChatImageCropGeometry.TrimTransparentMargins(original, width, height, ct), ct);
                if (!CanEditSelection()) return;
            }

            double factor = Math.Min(1, Math.Min(
                (double)ChatImageCropGeometry.MaximumPreviewWidth / width,
                (double)ChatImageCropGeometry.MaximumPreviewHeight / height));
            int previewWidth = Math.Max(1, (int)Math.Round(width * factor));
            int previewHeight = Math.Max(1, (int)Math.Round(height * factor));
            var bitmap = new WriteableBitmap(previewWidth, previewHeight);
            using (Stream previewPixels = bitmap.PixelBuffer.AsStream())
                ChatImageCropGeometry.WritePreviewBgra(previewPixels, original, width, height, previewWidth, previewHeight);
            bitmap.Invalidate();
            var canvas = new Canvas { Width = previewWidth, Height = previewHeight };
            canvas.Children.Add(new Image { Width = previewWidth, Height = previewHeight, Source = bitmap, Stretch = Stretch.Fill });
            AutomationProperties.SetAutomationId(canvas, "Chat_ImageCrop_Surface");
            AutomationProperties.SetName(canvas, T("Drag to select part of the image", "Trascina per selezionare una parte dell’immagine"));
            var border = new Rectangle
            {
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.Orange), StrokeThickness = 2,
                Fill = opaqueCover ? new SolidColorBrush(Microsoft.UI.Colors.Black) : null,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            var ovalBorder = new Ellipse
            {
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.Orange), StrokeThickness = 2,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            var lassoBorder = new Polygon
            {
                Points = new PointCollection(), Stretch = Stretch.None, FillRule = FillRule.EvenOdd,
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.Orange), StrokeThickness = 2,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            canvas.Children.Add(border);
            canvas.Children.Add(ovalBorder);
            canvas.Children.Add(lassoBorder);
            var lassoFill = new SolidColorBrush(Microsoft.UI.Colors.Orange) { Opacity = 0.18 };
            var oval = new CheckBox { Content = T("Oval selection (AI edit only)", "Selezione ovale (solo modifica IA)") };
            AutomationProperties.SetAutomationId(oval, "Chat_ImageCrop_Oval");
            var lasso = new CheckBox { Content = T("Freehand lasso (AI edit only)", "Lazo a mano libera (solo modifica IA)") };
            AutomationProperties.SetAutomationId(lasso, "Chat_ImageCrop_Lasso");
            var moveSelection = new CheckBox { Content = T("Move the selected area", "Sposta l’area selezionata"), IsEnabled = false };
            AutomationProperties.SetAutomationId(moveSelection, "Chat_ImageCrop_MoveSelection");
            AutomationProperties.SetHelpText(moveSelection,
                T("Outside Gaming Mode, check this to drag the crop without resizing it, or use the arrow keys to move it by one source pixel. Hold Shift to move by ten.",
                    "Fuori dalla modalità Gaming, attiva questa opzione per trascinare il ritaglio senza ridimensionarlo, oppure usa le frecce per spostarlo di un pixel originale. Tieni premuto Maiusc per spostarlo di dieci."));
            var info = new TextBlock
            {
                Text = opaqueCover
                    ? T("Drag a rectangle or enter exact pixels. The selected pixels become solid black in a separate PNG, not a removable overlay. The original is untouched.",
                        "Trascina un rettangolo o inserisci i pixel esatti. I pixel selezionati diventano neri in un PNG separato, non in una sovrapposizione rimovibile. L’originale non cambia.")
                    : T("Drag to choose a region. A new copy stays in this chat; the original is untouched.",
                        "Trascina per selezionare un’area. La copia resta in questa chat; l’originale non cambia."),
                TextWrapping = TextWrapping.Wrap
            };
            var fields = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var leftInput = AddField(T("Left (px)", "Sinistra (px)"), "Chat_ImageCrop_PixelLeft", 0, 0);
            var topInput = AddField(T("Top (px)", "Alto (px)"), "Chat_ImageCrop_PixelTop", 0, 1);
            var widthInput = AddField(T("Width (px)", "Larghezza (px)"), "Chat_ImageCrop_PixelWidth", 1, 0);
            var heightInput = AddField(T("Height (px)", "Altezza (px)"), "Chat_ImageCrop_PixelHeight", 1, 1);
            var exact = new Expander { Header = T("Exact pixel selection", "Selezione esatta in pixel"), Content = fields,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new Viewbox { MaxWidth = previewWidth, MaxHeight = previewHeight, Child = canvas });
            content.Children.Add(info);
            var selectionStatus = new TextBlock
            {
                Text = T("No area selected.", "Nessuna area selezionata."),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(selectionStatus, "Chat_ImageCrop_SelectionStatus");
            AutomationProperties.SetLiveSetting(selectionStatus, AutomationLiveSetting.Polite);
            content.Children.Add(selectionStatus);
            if (opaqueCover)
                content.Children.Add(new TextBlock
                {
                    Text = T("Only the black rectangle is covered. Review the rest of the copy before sharing.",
                        "Viene oscurato solo il rettangolo nero. Controlla il resto della copia prima di condividerla."),
                    TextWrapping = TextWrapping.Wrap
                });
            var presetHeading = new TextBlock { Text = T("Centered crop presets", "Ritagli centrati"), TextWrapping = TextWrapping.Wrap };
            var presets = new[] {
                (Button: Preset("1:1", "Square", "Quadrato"), Area: ChatImageCropGeometry.CenteredAspect(width, height, 1, 1)),
                (Button: Preset("16:9", "Landscape", "Orizzontale"), Area: ChatImageCropGeometry.CenteredAspect(width, height, 16, 9)),
                (Button: Preset("9:16", "Portrait", "Verticale"), Area: ChatImageCropGeometry.CenteredAspect(width, height, 9, 16))
            };
            if (!opaqueCover)
            {
                content.Children.Add(presetHeading);
                content.Children.Add(ArrangeImageViewerCommands(3, presets[0].Button, presets[1].Button, presets[2].Button));
            }
            Button? trimMargins = null;
            if (trimArea.HasValue)
            {
                trimMargins = new Button
                {
                    Content = T("Select nontransparent area", "Seleziona area non trasparente")
                };
                AutomationProperties.SetAutomationId(trimMargins, "Chat_ImageCrop_TrimTransparentMargins");
                AutomationProperties.SetHelpText(trimMargins,
                    T("Select the smallest rectangle that keeps all pixels with nonzero opacity. Nothing is saved yet.",
                        "Seleziona il rettangolo più piccolo che comprende tutti i pixel con opacità non nulla. Non viene ancora salvato nulla."));
                content.Children.Add(trimMargins);
            }
            var customAspect = new TextBox
            {
                Header = T("Custom aspect ratio", "Proporzioni personalizzate"),
                PlaceholderText = "3:2"
            };
            AutomationProperties.SetAutomationId(customAspect, "Chat_ImageCrop_CustomAspect");
            AutomationProperties.SetHelpText(customAspect,
                T("Enter two whole numbers separated by a colon, then center the largest exact crop that fits.",
                    "Inserisci due numeri interi separati da due punti, poi centra il ritaglio esatto più grande possibile."));
            var applyAspect = new Button
            {
                Content = T("Center custom crop", "Centra ritaglio personalizzato"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(applyAspect, "Chat_ImageCrop_ApplyAspect");
            if (!opaqueCover)
            {
                content.Children.Add(customAspect);
                content.Children.Add(applyAspect);
            }
            if (!opaqueCover && ChatImageRegionPixels.Supports(width, height, new ChatImageCropBounds(0, 0, 1, 1)))
            {
                content.Children.Add(oval);
                content.Children.Add(lasso);
            }
            content.Children.Add(moveSelection);
            var centerSelection = new Button
            {
                Content = T("Center selected rectangle", "Centra il rettangolo selezionato"), IsEnabled = false
            };
            AutomationProperties.SetAutomationId(centerSelection, "Chat_ImageCrop_CenterSelection");
            AutomationProperties.SetHelpText(centerSelection,
                T("Moves the current rectangle to the image center without resizing or saving it.",
                    "Sposta il rettangolo corrente al centro dell’immagine senza ridimensionarlo né salvarlo."));
            if (!opaqueCover) content.Children.Add(centerSelection);
            var swapSelectionDimensions = new Button
            {
                Content = T("Swap rectangle width and height", "Scambia larghezza e altezza del rettangolo"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(swapSelectionDimensions, "Chat_ImageCrop_SwapSelectionDimensions");
            AutomationProperties.SetHelpText(swapSelectionDimensions,
                T("Keeps the selection near its center and shifts it inward if needed. No pixels rotate and nothing is saved.",
                    "Mantiene la selezione vicino al suo centro e la sposta verso l’interno se serve. Non ruota i pixel e non salva nulla."));
            if (!opaqueCover) content.Children.Add(swapSelectionDimensions);
            content.Children.Add(exact);
            var grayscaleRectangle = new Button
            {
                Content = T("Preview grayscale in rectangle", "Anteprima in scala di grigi nel rettangolo"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(grayscaleRectangle, "Chat_ImageCrop_GrayscaleRectangle");
            AutomationProperties.SetHelpText(grayscaleRectangle, T(
                "Preview a local color effect without cropping. Only rectangular selections are supported.",
                "Visualizza un effetto colore locale senza ritagliare. Sono supportate solo selezioni rettangolari."));
            if (!opaqueCover && ChatImageRegionPixels.SupportsGrayscaleRectangle(width, height, new ChatImageCropBounds(0, 0, 1, 1)))
                content.Children.Add(grayscaleRectangle);

            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = opaqueCover ? T("Cover part of an image copy", "Oscura una parte della copia")
                    : T("Select image area", "Seleziona un’area dell’immagine"),
                Content = new ScrollViewer { Content = content, MaxHeight = 490 },
                PrimaryButtonText = opaqueCover ? T("Save covered copy", "Salva copia oscurata")
                    : T("Save cropped copy", "Salva copia ritagliata"),
                SecondaryButtonText = opaqueCover ? string.Empty : T("Local AI edit", "Modifica con IA locale"),
                IsSecondaryButtonEnabled = false,
                CloseButtonText = T("Cancel", "Annulla"), IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Close
            };
            uint? pointerId = null;
            Point origin = default;
            ChatImageCropBounds? selected = null, rectangleAtPress = null, previousShape = null;
            bool updatingFields = false, lassoAtPress = false, ovalAtPress = false, overflow = false;
            var trace = new List<ChatImageLassoPoint>();
            ChatImageLassoPoint[]? reviewedLasso = null, lassoBeforePress = null;
            ChatImageCropBounds? grayscaleRequested = null;
            grayscaleRectangle.Click += (_, _) =>
            {
                if (opaqueCover || grayscaleRequested.HasValue || pointerId.HasValue || oval.IsChecked == true
                    || lasso.IsChecked == true || !CanEditSelection() || ReadFields() is not { } reviewedArea
                    || reviewedArea != selected || !ChatImageRegionPixels.SupportsGrayscaleRectangle(width, height, reviewedArea)) return;
                grayscaleRequested = reviewedArea;
                dialog.Hide();
            };

            foreach (var (button, presetArea) in presets)
            {
                button.IsEnabled = presetArea.HasValue;
                button.Click += (_, _) =>
                {
                    if (presetArea is null || pointerId.HasValue || !CanMoveSelection()) return;
                    SetFields(presetArea);
                    Select(ReadFields());
                };
            }
            if (trimMargins is not null && trimArea is { } contentArea)
                trimMargins.Click += (_, _) =>
                {
                    if (pointerId.HasValue || !CanMoveSelection()) return;
                    SetFields(contentArea);
                    Select(ReadFields());
                };
            customAspect.TextChanged += (_, _) => RefreshCustomAspect();
            applyAspect.Click += (_, _) =>
            {
                if (pointerId.HasValue || !CanMoveSelection()
                    || ChatImageCropGeometry.CenteredCustomAspect(width, height, customAspect.Text) is not { } area)
                    return;
                SetFields(area);
                Select(ReadFields());
            };
            swapSelectionDimensions.Click += (_, _) =>
            {
                if (opaqueCover || pointerId.HasValue || !CanMoveSelection()
                    || ReadFields() is not { } current || current != selected
                    || ChatImageCropGeometry.SwapSelectionDimensions(width, height, current) is not { } swapped
                    || swapped == current) return;
                SetFields(swapped);
                Select(ReadFields());
            };
            centerSelection.Click += (_, _) =>
            {
                if (opaqueCover || pointerId.HasValue || !CanMoveSelection()
                    || ReadFields() is not { } current || current != selected
                    || ChatImageCropGeometry.CenterSelection(width, height, current) is not { } centered
                    || centered == current) return;
                SetFields(centered);
                Select(ReadFields());
            };
            foreach (var field in new[] { leftInput, topInput, widthInput, heightInput })
                field.TextChanged += (_, _) =>
                {
                    if (!updatingFields && !pointerId.HasValue && lasso.IsChecked != true) Select(ReadFields());
                };
            moveSelection.Checked += (_, _) => Select(selected);
            moveSelection.Unchecked += (_, _) => Select(selected);
            moveSelection.PreviewKeyDown += (_, e) =>
            {
                if (e.Handled || moveSelection.IsChecked != true || pointerId.HasValue || selected is not { } current
                    || !CanMoveSelection()) return;
                if (!moveSelection.IsLoaded || !moveSelection.IsEnabled
                    || !ReferenceEquals(moveSelection.XamlRoot, root)
                    || !ReferenceEquals(FocusManager.GetFocusedElement(root), moveSelection)) return;
                (int dx, int dy) = e.Key switch
                {
                    Windows.System.VirtualKey.Left => (-1, 0), Windows.System.VirtualKey.Right => (1, 0),
                    Windows.System.VirtualKey.Up => (0, -1), Windows.System.VirtualKey.Down => (0, 1),
                    _ => (0, 0)
                };
                if (dx == 0 && dy == 0) return;
                static bool Down(Windows.System.VirtualKey key) =>
                    (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                        & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
                if (Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Menu)
                    || Down(Windows.System.VirtualKey.LeftWindows) || Down(Windows.System.VirtualKey.RightWindows)) return;
                bool coarse = Down(Windows.System.VirtualKey.Shift);
                SetFields(ChatImageCropGeometry.NudgePixels(width, height, current, dx, dy, coarse));
                Select(ReadFields());
                e.Handled = true;
            };
            oval.Checked += (_, _) => SwitchOval(true);
            oval.Unchecked += (_, _) => SwitchOval(false);
            lasso.Checked += (_, _) => SwitchLasso(true);
            lasso.Unchecked += (_, _) => SwitchLasso(false);
            canvas.PointerPressed += (_, e) =>
            {
                if (pointerId.HasValue || !CanEditSelection() || !canvas.CapturePointer(e.Pointer)) return;
                pointerId = e.Pointer.PointerId;
                origin = Clamp(e.GetCurrentPoint(canvas).Position);
                lassoAtPress = lasso.IsChecked == true;
                ovalAtPress = oval.IsChecked == true;
                previousShape = !lassoAtPress ? selected : null;
                rectangleAtPress = StillMoving() ? selected : null;
                lassoBeforePress = lassoAtPress ? reviewedLasso : null;
                if (lassoAtPress)
                {
                    ClearLasso();
                    Select(null);
                    TraceLasso(origin);
                }
                else Update(origin);
                e.Handled = true;
            };
            canvas.PointerMoved += (_, e) =>
            {
                if (pointerId != e.Pointer.PointerId) return;
                if (!ObservesOriginalSelection() || lassoAtPress != (lasso.IsChecked == true)
                    || (rectangleAtPress.HasValue && !StillMoving()))
                {
                    pointerId = null;
                    canvas.ReleasePointerCapture(e.Pointer);
                    RestoreUncommittedSelection();
                    return;
                }
                Point end = Clamp(e.GetCurrentPoint(canvas).Position);
                if (lassoAtPress) TraceLasso(end);
                else Update(end);
            };
            canvas.PointerReleased += (_, e) =>
            {
                if (pointerId != e.Pointer.PointerId) return;
                Point end = Clamp(e.GetCurrentPoint(canvas).Position);
                bool sameMode = CanEditSelection() && lassoAtPress == (lasso.IsChecked == true)
                    && (!rectangleAtPress.HasValue || StillMoving());
                if (sameMode && lassoAtPress) TraceLasso(end);
                else if (sameMode) Update(end);
                pointerId = null;
                canvas.ReleasePointerCapture(e.Pointer);
                if (!sameMode)
                {
                    RestoreUncommittedSelection();
                    return;
                }
                rectangleAtPress = previousShape = null;
                lassoBeforePress = null;
                if (lassoAtPress)
                {
                    if (!overflow && ChatImageRegionPixels.LassoBounds(width, height, trace) is { } bounds)
                    {
                        reviewedLasso = trace.ToArray();
                        Select(bounds);
                    }
                    else
                    {
                        bool outlineTooComplex = overflow;
                        ClearLasso();
                        Select(null, outlineTooComplex);
                    }
                }
                else
                {
                    SetFields(selected);
                    Select(ReadFields());
                }
            };
            canvas.PointerCanceled += (_, e) =>
            {
                if (pointerId != e.Pointer.PointerId) return;
                pointerId = null;
                canvas.ReleasePointerCapture(e.Pointer);
                RestoreUncommittedSelection();
            };
            canvas.PointerCaptureLost += (_, e) =>
            {
                if (pointerId != e.Pointer.PointerId) return;
                pointerId = null;
                RestoreUncommittedSelection();
            };

            ContentDialogResult choice = await scope.ShowAsync(dialog);
            ChatImageCropBounds? reviewed = lasso.IsChecked == true && reviewedLasso is not null
                ? ChatImageRegionPixels.LassoBounds(width, height, reviewedLasso) : ReadFields();
            if (pointerId.HasValue || reviewed is not { } area
                || (lasso.IsChecked == true && reviewedLasso is null) || !CanEditSelection()) return;
            if (opaqueCover)
            {
                if (choice == ContentDialogResult.Primary && scope.IsCurrent())
                    await SaveCoveredCopyAsync(scope, session, owner, source, selectedPath, original, width, height, area);
                return;
            }
            if (grayscaleRequested is { } requestedArea)
            {
                if (choice == ContentDialogResult.None && area == requestedArea && oval.IsChecked != true && lasso.IsChecked != true)
                {
                    reviewingRectangleGrayscale = true;
                    await ReviewGrayscaleRectangleAsync(scope, session, owner, source, selectedPath, original, width, height, requestedArea);
                }
                return;
            }
            if (choice == ContentDialogResult.Secondary)
            {
                await EditChatImageRegionAsync(scope, owner, source, selectedPath, original, width, height, area, oval.IsChecked == true, reviewedLasso);
                return;
            }
            if (choice != ContentDialogResult.Primary || oval.IsChecked == true || lasso.IsChecked == true) return;
            byte[] crop = await Task.Run(() => ChatImageCropGeometry.CopyBgra(original, width, height, area, ct), ct);
            if (!CanEditSelection()) return;
            byte[] png = await EncodeVerifiedPremultipliedPngCopyAsync(crop, area.Width, area.Height, scope.IsCurrent, ct);
            if (!scope.IsCurrent()) return;
            if (!await session.SaveImageCropAsync(owner, source, selectedPath, png, area,
                requireGamingIdle: true, ct: ct) && scope.IsCurrent())
                ShowTransientStatus(T("The crop was not added to this chat.", "Il ritaglio non è stato aggiunto alla chat."));

            Point Clamp(Point point) => new(Math.Clamp(point.X, 0, previewWidth), Math.Clamp(point.Y, 0, previewHeight));
            // Pointer moves use observations only; chat attachment membership is
            // checked at gesture admission/commit and again before explicit save.
            bool ObservesOriginalSelection() => ReferenceEquals(ChatSession.Current, session)
                && ReferenceEquals(session.Conversation, owner) && ReferenceEquals(XamlRoot, root)
                && string.Equals(source.LocalPath, selectedPath, StringComparison.Ordinal);

            bool CanEditSelection() => ObservesOriginalSelection() && scope.IsCurrent();

            bool CanMoveSelection() => oval.IsChecked != true && lasso.IsChecked != true
                && !GamingManager.Current.IsActive && CanEditSelection();

            bool StillMoving() => moveSelection.IsChecked == true && oval.IsChecked != true && lasso.IsChecked != true
                && !GamingManager.Current.IsActive;

            void RestoreUncommittedSelection()
            {
                // A cancelled replacement does not erase the previous crop or reviewed outline.
                // Restore only the same shape mode in the original active review.
                ChatImageCropBounds? originalRectangle = rectangleAtPress;
                if (originalRectangle is null && !lassoAtPress && lasso.IsChecked != true
                    && ovalAtPress == (oval.IsChecked == true) && CanEditSelection())
                    originalRectangle = previousShape;
                rectangleAtPress = previousShape = null;
                ChatImageLassoPoint[]? priorLasso = lassoBeforePress;
                lassoBeforePress = null;
                ClearLasso();
                if (lassoAtPress && lasso.IsChecked == true && CanEditSelection()
                    && priorLasso is not null && ChatImageRegionPixels.LassoBounds(width, height, priorLasso) is { } bounds)
                {
                    reviewedLasso = priorLasso;
                    foreach (ChatImageLassoPoint point in priorLasso) AppendLassoPreviewPoint(point);
                    Select(bounds);
                    return;
                }
                SetFields(originalRectangle);
                Select(originalRectangle);
            }

            void Update(Point end) => Select(rectangleAtPress is { } area
                ? ChatImageCropGeometry.MoveFromPreview(width, height, previewWidth, previewHeight, area,
                    origin.X, origin.Y, end.X, end.Y)
                : ChatImageCropGeometry.Map(width, height, previewWidth, previewHeight, origin.X, origin.Y, end.X, end.Y));

            void ClearLasso()
            {
                reviewedLasso = null;
                trace.Clear();
                lassoBorder.Points.Clear();
                lassoBorder.Fill = null;
                lassoBorder.Visibility = Visibility.Collapsed;
                overflow = false;
            }

            bool RetireGestureForModeChange()
            {
                if (!pointerId.HasValue) return false;
                // Retire before releasing capture; a queued release or synchronous
                // capture-lost callback must not commit or restore this gesture.
                pointerId = null;
                rectangleAtPress = previousShape = null;
                lassoBeforePress = null;
                canvas.ReleasePointerCaptures();
                return true;
            }

            void SwitchOval(bool next)
            {
                bool hadGesture = RetireGestureForModeChange();
                previousShape = null;
                if (next) moveSelection.IsChecked = false;
                Select(hadGesture ? ReadFields() : selected);
            }

            void SwitchLasso(bool next)
            {
                RetireGestureForModeChange();
                previousShape = null;
                lassoBeforePress = null;
                if (next)
                {
                    moveSelection.IsChecked = false;
                    oval.IsChecked = false;
                }
                oval.IsEnabled = !next;
                exact.Visibility = next ? Visibility.Collapsed : Visibility.Visible;
                ClearLasso();
                SetFields(null);
                Select(null);
            }

            void TraceLasso(Point pointer)
            {
                if (overflow) return;
                var point = new ChatImageLassoPoint((int)Math.Round(pointer.X * width / previewWidth),
                    (int)Math.Round(pointer.Y * height / previewHeight));
                if (trace.Count > 0)
                {
                    ChatImageLassoPoint last = trace[^1];
                    double dx = (point.X - last.X) * (double)previewWidth / width;
                    double dy = (point.Y - last.Y) * (double)previewHeight / height;
                    if (dx * dx + dy * dy < 4) return;
                }
                if (trace.Count == ChatImageRegionPixels.MaximumLassoPoints)
                {
                    overflow = true;
                    lassoBorder.Visibility = Visibility.Collapsed;
                    RefreshSelectionStatus(null, useLasso: true, useOval: false, outlineTooComplex: true);
                    return;
                }
                trace.Add(point);
                AppendLassoPreviewPoint(point);
                lassoBorder.Visibility = Visibility.Visible;
            }

            void AppendLassoPreviewPoint(ChatImageLassoPoint point) =>
                lassoBorder.Points.Add(new Point(point.X * (double)previewWidth / width, point.Y * (double)previewHeight / height));

            Button Preset(string ratio, string english, string italian)
            {
                var button = new Button { Content = ratio };
                AutomationProperties.SetAutomationId(button, "Chat_ImageCrop_Preset_" + ratio.Replace(':', '_'));
                AutomationProperties.SetName(button, T($"{english} crop {ratio}", $"Ritaglio {italian.ToLowerInvariant()} {ratio}"));
                return button;
            }

            TextBox AddField(string label, string automationId, int row, int column)
            {
                var field = new TextBox { Header = label };
                AutomationProperties.SetAutomationId(field, automationId);
                Grid.SetRow(field, row);
                Grid.SetColumn(field, column);
                fields.Children.Add(field);
                return field;
            }

            ChatImageCropBounds? ReadFields() =>
                ChatImageCropGeometry.ResolveExact(width, height, leftInput.Text, topInput.Text, widthInput.Text, heightInput.Text);

            void SetFields(ChatImageCropBounds? area)
            {
                updatingFields = true;
                leftInput.Text = AsInput(area?.X);
                topInput.Text = AsInput(area?.Y);
                widthInput.Text = AsInput(area?.Width);
                heightInput.Text = AsInput(area?.Height);
                updatingFields = false;
                static string AsInput(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
            }

            void RefreshCustomAspect()
            {
                bool enabled = !pointerId.HasValue && CanMoveSelection();
                customAspect.IsEnabled = enabled;
                applyAspect.IsEnabled = enabled
                    && ChatImageCropGeometry.CenteredCustomAspect(width, height, customAspect.Text).HasValue;
            }

            void Select(ChatImageCropBounds? area, bool outlineTooComplex = false)
            {
                selected = area;
                bool useLasso = lasso.IsChecked == true;
                bool useOval = !useLasso && oval.IsChecked == true;
                foreach (var (button, presetArea) in presets)
                    button.IsEnabled = presetArea.HasValue && !pointerId.HasValue && !useOval && !useLasso;
                RefreshCustomAspect();
                if (trimMargins is not null)
                    trimMargins.IsEnabled = !pointerId.HasValue && customAspect.IsEnabled && scope.IsCurrent();
                centerSelection.IsEnabled = !opaqueCover && !pointerId.HasValue && customAspect.IsEnabled
                    && area is { } current && ChatImageCropGeometry.CenterSelection(width, height, current) is { } centered
                    && centered != current;
                swapSelectionDimensions.IsEnabled = !opaqueCover && !pointerId.HasValue && customAspect.IsEnabled
                    && area is { } swappable
                    && ChatImageCropGeometry.SwapSelectionDimensions(width, height, swappable) is { } swapped
                    && swapped != swappable;
                // Keep the checked state while its own pointer move is active.
                moveSelection.IsEnabled = area.HasValue && !useOval && !useLasso
                    && !pointerId.HasValue && !GamingManager.Current.IsActive;
                border.Visibility = area.HasValue && !useOval && !useLasso ? Visibility.Visible : Visibility.Collapsed;
                ovalBorder.Visibility = area.HasValue && useOval ? Visibility.Visible : Visibility.Collapsed;
                lassoBorder.Visibility = area.HasValue && useLasso ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = area.HasValue && !pointerId.HasValue && !useOval && !useLasso;
                grayscaleRectangle.IsEnabled = !opaqueCover && !pointerId.HasValue && !useOval && !useLasso
                    && area is { } grayscaleArea && ChatImageRegionPixels.SupportsGrayscaleRectangle(width, height, grayscaleArea)
                    && !GamingManager.Current.IsActive;

                dialog.IsSecondaryButtonEnabled = !opaqueCover && area is { } region && !pointerId.HasValue
                    && ChatImageRegionPixels.Supports(width, height, region) && !GamingManager.Current.IsActive;
                if (area is { } rectangle)
                {
                    if (useLasso)
                        lassoBorder.Fill = lassoFill;
                    else
                    {
                        Shape outline = useOval ? ovalBorder : border;
                        Canvas.SetLeft(outline, rectangle.X * (double)previewWidth / width);
                        Canvas.SetTop(outline, rectangle.Y * (double)previewHeight / height);
                        outline.Width = rectangle.Width * (double)previewWidth / width;
                        outline.Height = rectangle.Height * (double)previewHeight / height;
                    }
                }
                RefreshSelectionStatus(area, useLasso, useOval, outlineTooComplex);
            }

            void RefreshSelectionStatus(ChatImageCropBounds? area, bool useLasso, bool useOval, bool outlineTooComplex)
            {
                // Describe settled selections, not every pointer sample. Report the lasso limit once.
                bool OwnsStatus() => (!pointerId.HasValue || outlineTooComplex) && CanEditSelection();
                if (!OwnsStatus()) return;
                string message = area is not { } bounds
                    ? useLasso && outlineTooComplex
                        ? T("Outline too complex. Draw a shorter outline.", "Contorno troppo complesso. Disegna un contorno più breve.")
                        : useLasso
                            ? T("Draw an outline and release to close it.", "Disegna un contorno e rilascia per chiuderlo.")
                            : T("No area selected.", "Nessuna area selezionata.")
                    : useLasso
                        ? T("Outline selected. Only the outlined area will be edited.",
                            "Contorno selezionato. Verrà modificata solo l’area delimitata.")
                        : useOval
                            ? T($"Oval bounds: left {bounds.X}, top {bounds.Y}, width {bounds.Width}, height {bounds.Height} pixels.",
                                $"Ingombro ovale: sinistra {bounds.X}, alto {bounds.Y}, larghezza {bounds.Width}, altezza {bounds.Height} pixel.")
                            : T($"Rectangle: left {bounds.X}, top {bounds.Y}, width {bounds.Width}, height {bounds.Height} pixels.",
                                $"Rettangolo: sinistra {bounds.X}, alto {bounds.Y}, larghezza {bounds.Width}, altezza {bounds.Height} pixel.");
                if (selectionStatus.Text == message) return;
                selectionStatus.Text = message;
                if (!selectionStatus.IsLoaded || !OwnsStatus()
                    || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
                var peer = FrameworkElementAutomationPeer.FromElement(selectionStatus)
                    ?? FrameworkElementAutomationPeer.CreatePeerForElement(selectionStatus);
                if (OwnsStatus() && selectionStatus.Text == message)
                    peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (!scope.IsCurrent()) return;
            if (reviewingRectangleGrayscale)
            {
                Log.Write("Local grayscale rectangle failed: " + ex.GetType().Name);
                ShowTransientStatus(T("The grayscale copy could not be verified or saved. The original is unchanged.",
                    "Non è stato possibile verificare o salvare la copia in scala di grigi. L’originale è invariato."));
                return;
            }
            Log.Write((opaqueCover ? "Local image cover failed: " : "Local image crop failed: ") + ex.GetType().Name);
            ShowTransientStatus(opaqueCover
                ? T("The covered copy could not be verified or saved.", "Non è stato possibile verificare o salvare la copia oscurata.")
                : T("This image could not be cropped locally.", "Non è stato possibile ritagliare questa immagine in locale."));
        }
    }

    // The caller supplies owned crop/composite pixels, never the source buffer.
    // Review and intake must see only a PNG whose decoded BGRA matches that copy.
    private static async Task<byte[]> EncodeVerifiedPremultipliedPngCopyAsync(byte[] pixels, int width, int height,
        Func<bool> isCurrent, CancellationToken ct)
    {
        void RequireCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!isCurrent()) throw new OperationCanceledException(ct);
        }

        RequireCurrent();
        if (!ChatImageCropGeometry.IsSupportedSize(width, height) || pixels.Length != width * height * 4)
            throw new InvalidDataException("The selected copy has incomplete pixels.");
        await Task.Run(() => ChatImageQuarterTurn.PrepareStraightPngPixels(pixels, ct), ct);
        RequireCurrent();
        using var output = new MemoryStream();
        using (var stream = output.AsRandomAccessStream())
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            RequireCurrent();
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                (uint)width, (uint)height, 96, 96, pixels);
            await encoder.FlushAsync();
            RequireCurrent();
            stream.Seek(0);
            BitmapDecoder check = await BitmapDecoder.CreateAsync(stream);
            if (check.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                || check.PixelWidth != (uint)width || check.PixelHeight != (uint)height)
                throw new InvalidDataException("The output image did not match the reviewed copy dimensions.");
            RequireCurrent();
            var decoded = await check.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            RequireCurrent();
            byte[] readback = decoded.DetachPixelData();
            if (!await Task.Run(() => ChatImageQuarterTurn.MatchesStraightPngReadback(pixels, readback, ct), ct))
                throw new InvalidDataException("The output image did not match the reviewed copy pixels.");
        }
        RequireCurrent();
        return output.ToArray();
    }

    private async Task SaveCoveredCopyAsync(ImageTransformScope scope, ChatSession session, Conversation owner, ChatAttachment source,
        string selectedPath, byte[] original, int width, int height, ChatImageCropBounds area)
    {
        CancellationToken ct = scope.Token;
        if (!scope.IsCurrent()) return;
        byte[] covered = await Task.Run(() => ChatImageOpaqueCover.CopyCoveredBgra(original, width, height, area, ct), ct);
        if (!scope.IsCurrent()) return;
        using var output = new MemoryStream();
        using (var outputStream = output.AsRandomAccessStream())
        {
            // Encode just the reconstructed pixels; do not copy source metadata or layers.
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)width, (uint)height, 96, 96, covered);
            await encoder.FlushAsync();
            if (!scope.IsCurrent()) return;
            outputStream.Seek(0);
            BitmapDecoder check = await BitmapDecoder.CreateAsync(outputStream);
            if (check.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                || check.PixelWidth != (uint)width || check.PixelHeight != (uint)height)
                throw new InvalidDataException("The covered copy did not match the selected image.");
            var pixels = await check.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            if (!scope.IsCurrent()) return;
            byte[] decoded = pixels.DetachPixelData();
            if (!await Task.Run(() => ChatImageOpaqueCover.HasExactOpaqueCover(decoded, width, height, area, ct), ct))
                throw new InvalidDataException("The covered area is not opaque black in the saved pixels.");
        }
        if (!scope.IsCurrent()) return;
        if (!await session.SaveOpaqueCoveredImageCopyAsync(owner, source, selectedPath, output.ToArray(), ct)
            && scope.IsCurrent())
            ShowTransientStatus(T("The covered copy was not added to this chat.", "La copia oscurata non è stata aggiunta alla chat."));
    }
}
