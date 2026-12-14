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
    private async Task ShowChatImageRotationAsync(Conversation owner, ChatAttachment source)
    {
        ChatSession session = ChatSession.Current;
        string selectedPath = source.LocalPath;
        if (XamlRoot is not { } root || !IsChatCropSource(source) || GamingManager.Current.IsActive
            || !session.CanEditChatMedia(owner, source, selectedPath)) return;

        using var scope = new ImageTransformScope(this, root, session, owner, source, selectedPath);
        CancellationToken ct = scope.Token;
        bool StillAllowed() => scope.IsCurrent();
        try
        {
            if (!StillAllowed()) return;
            if (!Path.IsPathFullyQualified(selectedPath)) throw new InvalidDataException("A local image path is required.");
            string path = Path.GetFullPath(selectedPath);
            if (path.StartsWith(@"\\", StringComparison.Ordinal)
                || new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)
                || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Redirected or network images cannot be edited here.");
            for (DirectoryInfo? directory = new(Path.GetDirectoryName(path)!); directory != null; directory = directory.Parent)
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("The selected image directory is redirected.");

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > 32L * 1024 * 1024) throw new InvalidDataException("Image exceeds the transform limit.");
            using var stream = file.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                && decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId)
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

            double scale = Math.Min(1, 310.0 / Math.Max(width, height));
            int previewWidth = Math.Max(1, (int)Math.Round(width * scale));
            int previewHeight = Math.Max(1, (int)Math.Round(height * scale));
            byte[] thumbnail = new byte[previewWidth * previewHeight * 4];
            for (int y = 0; y < previewHeight; y++)
            {
                ct.ThrowIfCancellationRequested();
                for (int x = 0; x < previewWidth; x++)
                {
                    int from = ((y * height / previewHeight) * width + x * width / previewWidth) * 4;
                    Buffer.BlockCopy(original, from, thumbnail, (y * previewWidth + x) * 4, 4);
                }
            }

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
            var reset = new Button { Content = T("Reset edits", "Azzera modifiche"), IsEnabled = false };
            AutomationProperties.SetAutomationId(reset, "Chat_ImageRotation_Reset");
            AutomationProperties.SetHelpText(reset, T("Restore the original preview without saving.",
                "Ripristina l’anteprima originale senza salvare."));
            bool resetting = false;
            var content = new StackPanel { Spacing = 8, MaxWidth = 440 };
            content.Children.Add(image);
            content.Children.Add(ArrangeImageViewerCommands(2, left, right));
            content.Children.Add(mirror);
            content.Children.Add(verticalMirror);
            content.Children.Add(grayscale);
            content.Children.Add(brightness);
            content.Children.Add(reset);
            content.Children.Add(details);
            var dialog = new ContentDialog
            {
                Title = T("Edit an image copy", "Modifica una copia dell’immagine"),
                XamlRoot = root,
                Content = new ScrollViewer { Content = content, MaxHeight = 450 },
                PrimaryButtonText = T("Save image copy", "Salva copia dell’immagine"),
                CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close
            };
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
            reset.Click += (_, _) => ResetPendingEdits();
            Refresh();
            if (!StillAllowed()) return;
            ContentDialogResult choice = await scope.ShowAsync(dialog);
            int acceptedTurns = turns;
            bool acceptedMirror = mirror.IsChecked == true, acceptedVerticalMirror = verticalMirror.IsChecked == true;
            bool acceptedGrayscale = grayscale.IsChecked == true;
            int acceptedBrightness = BrightnessPercent();
            bool acceptedGeometry = !ChatImageQuarterTurn.IsIdentity(acceptedTurns, acceptedMirror, acceptedVerticalMirror);
            if (choice != ContentDialogResult.Primary
                || (!acceptedGeometry && !acceptedGrayscale && acceptedBrightness == ChatImageQuarterTurn.NeutralBrightness)
                || !StillAllowed()) return;

            var result = await Task.Run(() => ChatImageQuarterTurn.CopyBgra(original, width, height,
                acceptedTurns, ct, acceptedMirror, acceptedVerticalMirror, acceptedGrayscale, acceptedBrightness), ct);
            if (!StillAllowed()) return;
            using var output = new MemoryStream();
            using (var outputStream = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)result.Width, (uint)result.Height, 96, 96, result.Pixels);
                await encoder.FlushAsync();
                if (!StillAllowed()) return;
                outputStream.Seek(0);
                BitmapDecoder savedCopy = await BitmapDecoder.CreateAsync(outputStream);
                if (savedCopy.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                    || savedCopy.OrientedPixelWidth != (uint)result.Width || savedCopy.OrientedPixelHeight != (uint)result.Height)
                    throw new InvalidDataException("The generated image copy did not match its reviewed dimensions.");
            }
            if (!StillAllowed()) return;
            if (!await session.SaveTransformedImageCopyAsync(owner, source, selectedPath, output.ToArray(),
                result.Width, result.Height, acceptedGeometry && acceptedTurns != 0,
                acceptedGeometry && (acceptedMirror || acceptedVerticalMirror), acceptedGrayscale, acceptedBrightness, ct) && StillAllowed())
                ShowTransientStatus(T("The image copy was not added to this chat.", "La copia dell’immagine non è stata aggiunta alla chat."));

            void Step(int delta)
            {
                if (!StillAllowed()) return;
                turns = (turns + delta) % 4;
                Refresh();
            }

            int BrightnessPercent() => (int)Math.Round(brightness.Value);

            void RefreshFromControl()
            {
                if (!resetting && StillAllowed()) Refresh();
            }

            void ResetPendingEdits()
            {
                if (resetting || !reset.IsEnabled || !StillAllowed()) return;
                resetting = true;
                try
                {
                    turns = 0;
                    mirror.IsChecked = false;
                    verticalMirror.IsChecked = false;
                    grayscale.IsChecked = false;
                    brightness.Value = ChatImageQuarterTurn.NeutralBrightness;
                }
                finally { resetting = false; }
                if (StillAllowed()) Refresh();
            }

            void Refresh()
            {
                bool mirrored = mirror.IsChecked == true, mirroredVertically = verticalMirror.IsChecked == true;
                bool gray = grayscale.IsChecked == true;
                int brightnessPercent = BrightnessPercent();
                bool identity = !gray && brightnessPercent == ChatImageQuarterTurn.NeutralBrightness
                    && ChatImageQuarterTurn.IsIdentity(turns, mirrored, mirroredVertically);
                var preview = identity
                    ? (Pixels: thumbnail, Width: previewWidth, Height: previewHeight)
                    : ChatImageQuarterTurn.CopyBgra(thumbnail, previewWidth, previewHeight, turns,
                        mirrorHorizontally: mirrored, mirrorVertically: mirroredVertically, grayscale: gray,
                        brightnessPercent: brightnessPercent);
                var bitmap = new WriteableBitmap(preview.Width, preview.Height);
                using (Stream pixels = bitmap.PixelBuffer.AsStream())
                    pixels.Write(preview.Pixels, 0, preview.Pixels.Length);
                bitmap.Invalidate();
                image.Source = bitmap;
                int outputWidth = (turns & 1) == 0 ? width : height;
                int outputHeight = (turns & 1) == 0 ? height : width;
                details.Text = T($"{turns * 90}° clockwise · {outputWidth} × {outputHeight} px. The original is unchanged.",
                    $"{turns * 90}° in senso orario · {outputWidth} × {outputHeight} px. L’originale non cambia.");
                if (gray) details.Text += T(" Grayscale.", " Scala di grigi.");
                if (brightnessPercent != ChatImageQuarterTurn.NeutralBrightness)
                    details.Text += T($" Brightness: {brightnessPercent}%.", $" Luminosità: {brightnessPercent}%.");
                if (identity && turns != 0)
                    details.Text = T("These edits cancel each other. No copy is needed.",
                        "Queste modifiche si annullano a vicenda. Non serve salvare una copia.");
                dialog.IsPrimaryButtonEnabled = !identity;
                reset.IsEnabled = turns != 0 || mirrored || mirroredVertically || gray
                    || brightnessPercent != ChatImageQuarterTurn.NeutralBrightness;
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
            _gaming.StateChanged += OnGamingChanged;
        }

        internal bool IsCurrent()
        {
            if (Token.IsCancellationRequested) return false;
            if (!_gaming.IsActive && ReferenceEquals(_view.XamlRoot, _root)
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
            _gaming.StateChanged -= OnGamingChanged;
            _lifetime.Dispose();
        }
    }
}
