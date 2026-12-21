using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Graphics.Imaging;

namespace PaRuX.Views;

public sealed partial class CreateWorkspaceView
{
    private CreateVideoCanvasFit.Prepared? _preparedVideoCanvas;
    private bool _reviewingVideoCanvas;
    private CreateMediaModelRefresh.Batch? _preparedVideoCanvasInventory;
    private long _videoCanvasRevision;

    private UIElement BuildPickedVideoCanvasActions()
    {
        var row = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
        var fit = VideoStartImageAction(T("Preview PNG margins…", "Anteprima margini PNG…"));
        var original = VideoStartImageAction(T("Keep original PNG", "Mantieni il PNG originale"));
        row.Children.Add(fit);
        row.Children.Add(original);
        fit.Click += async (_, _) => await PreviewPickedVideoCanvasAsync();
        original.Click += (_, _) =>
        {
            if (_preparedVideoCanvas is null || _operations.IsBusy || _reviewingVideoCanvas
                || !IsCurrentPickedVideoInput(_videoInputVisit, _videoStartImageRevision, _videoTemplateRequiresStartImage)) return;
            _preparedVideoCanvas = null;
            _preparedVideoCanvasInventory = null;
            ++_videoDraftRevision;
            RenderVideoStartImageAspect();
        };
        bool VisiblyPickedPng() => _stagedGalleryVideoStart is null && _stagedChatVideoStart is null
            && _reviewedPickedVideoStart is not null && _videoStartImagePath is not null && _pickedVideoSourceIsPng;
        void Observe()
        {
            fit.Visibility = VisiblyPickedPng() && ObservedStandardVideoCanvasInventory() is not null ? Visibility.Visible : Visibility.Collapsed;
            original.Visibility = _preparedVideoCanvas is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        // The aspect/status block is already the common render point for selection and dimension edits.
        _updatePickedVideoCanvasActions = Observe;
        Observe();
        return row;
    }

    private Action? _updatePickedVideoCanvasActions;
    private bool _pickedVideoSourceIsPng;
    // This identifies exactly the current Create inventory, not the next Core job/model.
    private CreateMediaModelRefresh.Batch? ObservedStandardVideoCanvasInventory() =>
        _modelRefresh.Current is { Lane.Value.Lane: "Standard", Checkpoints.Value: { } models } result
        && models.Where(model => model?.Type == "video").Take(2).ToArray()
            is [{ RoutingRefusalCode: null, CurrentFile.Length: > 0, Template.Length: > 0 }]
        ? result : null;

    private bool OwnsPreparedVideoCanvas(CreateVideoCanvasFit.Prepared fit) =>
        ReferenceEquals(_preparedVideoCanvas, fit)
        && _preparedVideoCanvasInventory is { } reviewed && ReferenceEquals(reviewed, ObservedStandardVideoCanvasInventory())
        && fit.Owns(_videoInputVisit, _videoStartImageRevision, _modelRefresh.ReadVideoPreferenceRevision(),
            _videoCanvasRevision, _reviewedPickedVideoStart, _videoWidth.Value, _videoHeight.Value);

    private static string VideoCanvasReviewAgain() => T(
        "The temporary PNG margins are no longer verified. Preview them again or explicitly keep the original PNG.",
        "I margini temporanei del PNG non sono più verificati. Rivedi l’anteprima oppure mantieni esplicitamente il PNG originale.");

    private async Task PreviewPickedVideoCanvasAsync()
    {
        if (_operations.IsBusy || _reviewingVideoCanvas || XamlRoot is not { } root
            || _videoStartImagePath is not { } path || _reviewedPickedVideoStart is not { } original
            || !_pickedVideoSourceIsPng || _stagedGalleryVideoStart is not null || _stagedChatVideoStart is not null
            || _modelRefresh.ReadVideoPreferenceRevision() is not long model
            || ObservedStandardVideoCanvasInventory() is not { } inventory) return;
        long visit = _videoInputVisit, selection = _videoStartImageRevision;
        long draft = _videoDraftRevision, picker = _videoStartPickerRequest, canvasRevision = _videoCanvasRevision;
        bool requires = _videoTemplateRequiresStartImage;
        double width = _videoWidth.Value, height = _videoHeight.Value;
        bool Current() => IsCurrentPickedVideoInput(visit, selection, requires)
            && !_operations.IsBusy && ReferenceEquals(XamlRoot, root) && _videoDraftRevision == draft
            && picker == _videoStartPickerRequest && canvasRevision == _videoCanvasRevision && ReferenceEquals(_reviewedPickedVideoStart, original)
            && _stagedChatVideoStart is null && _stagedGalleryVideoStart is null && _videoStartImagePath == path
            && _modelRefresh.ReadVideoPreferenceRevision() == model && ReferenceEquals(inventory, ObservedStandardVideoCanvasInventory())
            && _videoWidth.Value == width && _videoHeight.Value == height;
        if (!Current()) return;

        _reviewingVideoCanvas = true;
        try
        {
            byte[] source = await VideoStartImageUpload.ReadPickedFileAsync(path, CancellationToken.None);
            if (!Current()) return;
            if (!original.Matches(source)) throw new InvalidDataException("The original PNG changed.");
            var header = VideoStartImageHeader.Inspect(source);
            if (CreateVideoCanvasFit.Plan(header, width, height) is not { } layout)
            {
                _videoStartCheck.Text = T(
                    "Use different whole-number video dimensions that contain the entire PNG. Margins do not crop or resize the original.",
                    "Scegli dimensioni video intere e con proporzioni diverse, che contengano tutto il PNG. I margini non ritagliano né ridimensionano l’originale.");
                return;
            }

            byte[] pixels = await DecodePickedVideoPngAsync(source, header.Width, header.Height);
            if (!Current()) return;
            byte[] padded = await Task.Run(() => ChatImageCanvasFit.CopyBgra(pixels, header.Width, header.Height,
                layout, CancellationToken.None));
            if (!Current()) return;
            byte[] png = await EncodePickedVideoPngAsync(padded, layout.Width, layout.Height);
            if (!Current()) return;
            byte[] decoded = await DecodePickedVideoPngAsync(png, layout.Width, layout.Height);
            if (!Current()) return;
            if (!await Task.Run(() => decoded.AsSpan().SequenceEqual(padded)))
                throw new InvalidDataException("The encoded margins changed the reviewed pixels.");
            if (!Current()) return;

            var bitmap = new WriteableBitmap(layout.Width, layout.Height);
            using (var stream = bitmap.PixelBuffer.AsStream())
            {
                // A WriteableBitmap consumes premultiplied BGRA, not the straight-alpha PNG.
                byte[] sample = decoded;
                for (int i = 0; i < sample.Length; i += 4)
                {
                    int alpha = sample[i + 3];
                    sample[i] = (byte)((sample[i] * alpha + 127) / 255);
                    sample[i + 1] = (byte)((sample[i + 1] * alpha + 127) / 255);
                    sample[i + 2] = (byte)((sample[i + 2] * alpha + 127) / 255);
                }
                stream.Write(sample, 0, sample.Length);
            }
            bitmap.Invalidate();
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = T($"Requested canvas: {layout.Width}×{layout.Height}. Transparent margins only. The video workflow still checks its actual output size. Nothing will be saved or generated.",
                    $"Tela richiesta: {layout.Width}×{layout.Height}. Solo margini trasparenti. Il flusso video controllerà comunque le dimensioni effettive. Non verrà salvato né generato nulla."),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxWidth = 480, MaxHeight = 260 });
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Preview video start PNG", "Anteprima PNG di inizio video"),
                Content = content, PrimaryButtonText = T("Use temporary PNG", "Usa il PNG temporaneo"),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            dialog.PrimaryButtonClick += (_, args) => args.Cancel = !Current();
            if (!Current() || await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            byte[] currentSource = await VideoStartImageUpload.ReadPickedFileAsync(path, CancellationToken.None);
            if (!Current()) return;
            if (!original.Matches(currentSource)) throw new InvalidDataException("The original PNG changed.");
            _preparedVideoCanvas = new(visit, selection, model, canvasRevision, original, layout, png);
            _preparedVideoCanvasInventory = inventory;
            ++_videoDraftRevision;
            RenderVideoStartImageAspect();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            if (Current())
                _videoStartCheck.Text = T("The temporary PNG was not changed. Review the current original PNG and video dimensions.",
                    "Il PNG temporaneo non è stato modificato. Controlla il PNG originale e le dimensioni video correnti.");
        }
        finally { _reviewingVideoCanvas = false; }
    }

    private static async Task<byte[]> DecodePickedVideoPngAsync(byte[] png, int width, int height)
    {
        var header = VideoStartImageHeader.Inspect(png);
        if (header.Format != "png" || header.Width != width || header.Height != height
            || !ChatImageCanvasFit.SupportsSize(width, height))
            throw new InvalidDataException("The PNG cannot fit the bounded canvas preview.");
        using var buffer = new MemoryStream(png, writable: false);
        using var stream = buffer.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId || decoder.FrameCount != 1
            || decoder.PixelWidth != (uint)width || decoder.PixelHeight != (uint)height)
            throw new InvalidDataException("The PNG does not match the reviewed canvas.");
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return pixels.DetachPixelData();
    }

    private static async Task<byte[]> EncodePickedVideoPngAsync(byte[] pixels, int width, int height)
    {
        using var buffer = new MemoryStream();
        using var stream = buffer.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        if (!VideoStartImageUpload.IsAllowedSize(buffer.Length))
            throw new InvalidDataException("The padded PNG exceeds the video upload limit.");
        return buffer.ToArray();
    }
}
