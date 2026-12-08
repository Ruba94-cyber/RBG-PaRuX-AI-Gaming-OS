using System;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private static bool IsChatCropSource(ChatAttachment source) =>
        source.MediaType is "image/png" or "image/jpeg";

    private async Task ShowChatImageCropAsync(Conversation owner, ChatAttachment source)
    {
        ChatSession session = ChatSession.Current;
        if (session.IsBusy || !session.CanEditChatMedia(owner, source) || !IsChatCropSource(source) || XamlRoot == null) return;
        string selectedPath = source.LocalPath;
        try
        {
            if (!Path.IsPathFullyQualified(selectedPath)) throw new InvalidDataException("A local image path is required.");
            string path = Path.GetFullPath(selectedPath);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Redirected or network images are not cropped here.");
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
            if (decoder.PixelWidth > int.MaxValue || decoder.PixelHeight > int.MaxValue
                || !ChatImageCropGeometry.IsSupportedSize((int)decoder.PixelWidth, (int)decoder.PixelHeight))
                throw new InvalidDataException("Image dimensions exceed the crop limit.");
            int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
            var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            byte[] original = provider.DetachPixelData();
            if (original.Length != width * height * 4 || !session.CanEditChatMedia(owner, source) || XamlRoot == null)
                return;

            double factor = Math.Min(1, Math.Min(440.0 / width, 310.0 / height));
            int previewWidth = Math.Max(1, (int)Math.Round(width * factor));
            int previewHeight = Math.Max(1, (int)Math.Round(height * factor));
            var bitmap = new WriteableBitmap(previewWidth, previewHeight);
            using (Stream previewPixels = bitmap.PixelBuffer.AsStream())
            {
                var row = new byte[previewWidth * 4];
                for (int y = 0; y < previewHeight; y++)
                {
                    for (int x = 0; x < previewWidth; x++)
                    {
                        int offset = (y * height / previewHeight * width + x * width / previewWidth) * 4;
                        Buffer.BlockCopy(original, offset, row, x * 4, 4);
                    }
                    previewPixels.Write(row, 0, row.Length);
                }
            }
            bitmap.Invalidate();
            var canvas = new Canvas { Width = previewWidth, Height = previewHeight };
            canvas.Children.Add(new Image { Width = previewWidth, Height = previewHeight, Source = bitmap, Stretch = Stretch.Fill });
            AutomationProperties.SetAutomationId(canvas, "Chat_ImageCrop_Surface");
            AutomationProperties.SetName(canvas, T("Drag a crop rectangle", "Traccia un rettangolo di ritaglio"));
            var border = new Rectangle
            {
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.Orange), StrokeThickness = 2,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            var ovalBorder = new Ellipse
            {
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.Orange), StrokeThickness = 2,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            canvas.Children.Add(border);
            canvas.Children.Add(ovalBorder);
            var oval = new CheckBox { Content = T("Oval selection (AI edit only)", "Selezione ovale (solo modifica IA)") };
            AutomationProperties.SetAutomationId(oval, "Chat_ImageCrop_Oval");
            var info = new TextBlock
            {
                Text = T("Drag to choose a region. A new copy stays in this chat; the original is untouched.",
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
            if (ChatImageRegionPixels.Supports(width, height, new ChatImageCropBounds(0, 0, 1, 1)))
                content.Children.Add(oval);
            content.Children.Add(exact);
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = T("Select image area", "Seleziona un’area dell’immagine"),
                Content = new ScrollViewer { Content = content, MaxHeight = 490 },
                PrimaryButtonText = T("Save cropped copy", "Salva copia ritagliata"),
                SecondaryButtonText = T("Local AI edit", "Modifica con IA locale"), IsSecondaryButtonEnabled = false,
                CloseButtonText = T("Cancel", "Annulla"), IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Close
            };
            uint? pointerId = null;
            Point origin = default;
            ChatImageCropBounds? selected = null;
            bool updatingFields = false;
            foreach (var field in new[] { leftInput, topInput, widthInput, heightInput })
                field.TextChanged += (_, _) =>
                {
                    if (!updatingFields && !pointerId.HasValue) Select(ReadFields());
                };
            oval.Checked += (_, _) => Select(selected);
            oval.Unchecked += (_, _) => Select(selected);
            canvas.PointerPressed += (_, e) =>
            {
                if (pointerId.HasValue || !canvas.CapturePointer(e.Pointer)) return;
                pointerId = e.Pointer.PointerId;
                origin = Clamp(e.GetCurrentPoint(canvas).Position);
                Update(origin);
                e.Handled = true;
            };
            canvas.PointerMoved += (_, e) =>
            {
                if (pointerId == e.Pointer.PointerId) Update(Clamp(e.GetCurrentPoint(canvas).Position));
            };
            canvas.PointerReleased += (_, e) =>
            {
                if (pointerId != e.Pointer.PointerId) return;
                Update(Clamp(e.GetCurrentPoint(canvas).Position));
                pointerId = null;
                canvas.ReleasePointerCapture(e.Pointer);
                SetFields(selected);
                Select(ReadFields());
            };
            canvas.PointerCaptureLost += (_, e) =>
            {
                if (pointerId != e.Pointer.PointerId) return;
                pointerId = null;
                SetFields(null);
                Select(null);
            };

            ContentDialogResult choice = await dialog.ShowAsync();
            if (pointerId.HasValue || ReadFields() is not { } area || !session.CanEditChatMedia(owner, source, selectedPath)) return;
            if (choice == ContentDialogResult.Secondary)
            {
                await EditChatImageRegionAsync(owner, source, selectedPath, original, width, height, area, oval.IsChecked == true);
                return;
            }
            if (choice != ContentDialogResult.Primary || oval.IsChecked == true) return;
            byte[] crop = ChatImageCropGeometry.CopyBgra(original, width, height, area);
            using var output = new MemoryStream();
            using (var outputStream = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)area.Width, (uint)area.Height, 96, 96, crop);
                await encoder.FlushAsync();
            }
            if (!await session.SaveImageCropAsync(owner, source, selectedPath, output.ToArray(), area))
                ShowTransientStatus(T("The crop was not added to this chat.", "Il ritaglio non è stato aggiunto alla chat."));

            Point Clamp(Point point) => new(Math.Clamp(point.X, 0, previewWidth), Math.Clamp(point.Y, 0, previewHeight));
            void Update(Point end) =>
                Select(ChatImageCropGeometry.Map(width, height, previewWidth, previewHeight, origin.X, origin.Y, end.X, end.Y));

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

            void Select(ChatImageCropBounds? area)
            {
                selected = area;
                bool useOval = oval.IsChecked == true;
                border.Visibility = area.HasValue && !useOval ? Visibility.Visible : Visibility.Collapsed;
                ovalBorder.Visibility = area.HasValue && useOval ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = area.HasValue && !pointerId.HasValue && !useOval;
                dialog.IsSecondaryButtonEnabled = area is { } region && !pointerId.HasValue
                    && ChatImageRegionPixels.Supports(width, height, region) && !GamingManager.Current.IsActive;
                if (area is not { } rectangle)
                {
                    info.Text = T("Choose an area inside the image.", "Seleziona un’area all’interno dell’immagine.");
                    return;
                }
                Shape outline = useOval ? ovalBorder : border;
                Canvas.SetLeft(outline, rectangle.X * (double)previewWidth / width);
                Canvas.SetTop(outline, rectangle.Y * (double)previewHeight / height);
                outline.Width = rectangle.Width * (double)previewWidth / width;
                outline.Height = rectangle.Height * (double)previewHeight / height;
                info.Text = FormattableString.Invariant($"{rectangle.Width} × {rectangle.Height} px");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local image crop failed: " + ex.GetType().Name);
            ShowTransientStatus(T("This image could not be cropped locally.", "Non è stato possibile ritagliare questa immagine in locale."));
        }
    }
}
