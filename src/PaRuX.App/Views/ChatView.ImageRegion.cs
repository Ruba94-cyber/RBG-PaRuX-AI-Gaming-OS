using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Graphics.Imaging;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task EditChatImageRegionAsync(ImageTransformScope scope, Conversation owner,
        ChatAttachment source, string sourcePath, byte[] original, int width, int height,
        ChatImageCropBounds area, bool oval, IReadOnlyList<ChatImageLassoPoint>? lasso = null)
    {
        ChatSession session = ChatSession.Current;
        if (XamlRoot is not { } root || !scope.IsCurrent() || !ChatImageRegionPixels.Supports(width, height, area)) return;

        var instruction = new TextBox
        {
            Header = T("What should change inside the selected area?", "Cosa vuoi cambiare nell’area selezionata?"),
            MaxLength = 1000, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 90
        };
        AutomationProperties.SetAutomationId(instruction, "Chat_ImageRegion_Instruction");
        var prompt = new ContentDialog
        {
            XamlRoot = root, Title = T("Edit only the selected area", "Modifica solo l’area selezionata"),
            Content = instruction, PrimaryButtonText = T("Generate locally", "Genera in locale"),
            CloseButtonText = T("Cancel", "Annulla"), IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Close
        };
        instruction.TextChanged += (_, _) => prompt.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(instruction.Text);
        if (await scope.ShowAsync(prompt) != ContentDialogResult.Primary || !scope.IsCurrent()
            || string.IsNullOrWhiteSpace(instruction.Text)) return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
        cts.CancelAfter(TimeSpan.FromMinutes(8));
        bool Eligible() => !cts.IsCancellationRequested && scope.IsCurrent();
        void RequireCurrentRegion()
        {
            cts.Token.ThrowIfCancellationRequested();
            if (!scope.IsCurrent()) throw new OperationCanceledException(cts.Token);
        }
        var status = new TextBlock { Text = T("Preparing the local image and mask…", "Preparazione locale di immagine e maschera…"),
            TextWrapping = TextWrapping.Wrap };
        var progress = new ContentDialog
        {
            XamlRoot = root, Title = T("Local image edit", "Modifica locale immagine"), Content = status,
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        bool finishing = false;
        progress.Closing += (_, _) => { if (!finishing) cts.Cancel(); };
        Task<ContentDialogResult>? panel = null;
        byte[]? png = null;
        try
        {
            panel = ShowProgressAsync();
            if (panel.IsCompleted)
            {
                await panel;
                return;
            }
            if (!Eligible()) return;
            byte[] image = await EncodePreviewPngAsync(original, width, height);
            byte[]? lassoMask = null;
            if (lasso != null)
            {
                try
                {
                    lassoMask = await Task.Run(() => ChatImageRegionPixels.BuildLassoMask(width, height, area, lasso, cts.Token), cts.Token);
                }
                catch (ArgumentException)
                {
                    ShowTransientStatus(T("The outline enclosed no usable area. Draw a new selection.",
                        "Il contorno non racchiude un’area utilizzabile. Traccia una nuova selezione."));
                    return;
                }
            }
            byte[] maskPixels = lassoMask ?? await Task.Run(
                () => ChatImageRegionPixels.BuildMask(width, height, area, oval, cts.Token), cts.Token);
            if (!Eligible()) return;
            byte[] mask = await EncodePreviewPngAsync(maskPixels, width, height);
            cts.Token.ThrowIfCancellationRequested();
            if (!Eligible()) return;
            if (image.Length > 20 * 1024 * 1024 || mask.Length > 4 * 1024 * 1024)
                throw new InvalidDataException("The selected source or mask exceeds the local editing limit.");

            var report = new Progress<MediaJobStatus>(update =>
            {
                if (!finishing && Eligible())
                    status.Text = T("Local generation: ", "Generazione locale: ") + Math.Clamp(update.ProgressPercent, 0, 100) + "%";
            });
            MediaAsset result = await MediaJobClient.Current.RunAsync(new MediaJobRequest
            {
                Type = "inpaint",
                Prompt = instruction.Text.Trim(),
                Seed = -1,
                MaskGrowPixels = 0,
                SourceImageBase64 = Convert.ToBase64String(image),
                MaskImageBase64 = Convert.ToBase64String(mask)
            }, report, cts.Token, onJobCreated: null, verifyBeforeCreate: RequireCurrentRegion);
            cts.Token.ThrowIfCancellationRequested();
            if (!Eligible() || string.IsNullOrEmpty(result.Base64Data) || result.Base64Data.Length > 32 * 1024 * 1024)
                throw new InvalidDataException("The local job returned no bounded inline image.");
            using var raw = new MemoryStream(Convert.FromBase64String(result.Base64Data), writable: false);
            using var stream = raw.AsRandomAccessStream();
            var decoded = await BitmapDecoder.CreateAsync(stream);
            if (decoded.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
                || decoded.PixelWidth is < 8 or > 4096 || decoded.PixelHeight is < 8 or > 4096
                || (long)decoded.PixelWidth * decoded.PixelHeight > 4_000_000)
                throw new InvalidDataException("The local job returned an unsupported image.");
            var pixels = await decoded.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            if (!Eligible()) return;
            byte[] rendered = pixels.DetachPixelData();
            int renderedWidth = (int)decoded.PixelWidth, renderedHeight = (int)decoded.PixelHeight;
            byte[] composed = await Task.Run(
                () => ChatImageRegionPixels.Compose(original, width, height, rendered,
                    renderedWidth, renderedHeight, area, oval, lassoMask, cts.Token), cts.Token);
            png = await EncodeVerifiedPremultipliedPngCopyAsync(composed, width, height, Eligible, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (scope.IsCurrent())
                ShowTransientStatus(T("Image edit cancelled. The original is unchanged.",
                    "Modifica annullata. L’originale non cambia."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or FormatException or LocalAiException
            or MediaDependencyJobException or System.Net.Http.HttpRequestException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local image region edit failed: " + ex.GetType().Name);
            if (scope.IsCurrent())
                ShowTransientStatus(T("Local edit unavailable. Check the inpaint model in Create. No copy was added to Chat.",
                    "Modifica locale non disponibile. Controlla il modello in Crea. Nessuna copia è stata aggiunta alla chat."));
        }
        finally
        {
            finishing = true;
            if (panel != null && !panel.IsCompleted)
                try { progress.Hide(); await panel; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        if (png == null || cts.IsCancellationRequested || !Eligible()) return;
        var bitmap = new BitmapImage { DecodePixelWidth = Math.Min(430, width) };
        using (var reviewStream = new MemoryStream(png, writable: false))
        using (var reviewImage = reviewStream.AsRandomAccessStream())
            await bitmap.SetSourceAsync(reviewImage);
        if (!Eligible()) return;
        var approve = new ContentDialog
        {
            XamlRoot = root, Title = T("Review the edited copy", "Controlla la copia modificata"),
            Content = new Image { Source = bitmap, MaxWidth = 430, MaxHeight = 350, Stretch = Stretch.Uniform },
            PrimaryButtonText = T("Save copy", "Salva copia"), CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await scope.ShowAsync(approve) == ContentDialogResult.Primary && Eligible())
            if (!await session.SaveImageCropAsync(owner, source, sourcePath, png, area, regionEdit: true,
                ct: cts.Token) && Eligible())
                ShowTransientStatus(T("The edited copy was not added to this chat.", "La copia modificata non è stata aggiunta alla chat."));

        async Task<ContentDialogResult> ShowProgressAsync() => await scope.ShowAsync(progress);
    }

    private static async Task<byte[]> EncodePreviewPngAsync(byte[] pixels, int width, int height, CancellationToken ct = default)
    {
        using var bytes = new MemoryStream();
        using var stream = bytes.AsRandomAccessStream();
        ct.ThrowIfCancellationRequested();
        var openEncoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        BitmapEncoder encoder;
        using (ChatVideoNativeCancellation.Register(ct, openEncoder.Cancel))
            encoder = await openEncoder;
        ct.ThrowIfCancellationRequested();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)width, (uint)height, 96, 96, pixels);
        var flush = encoder.FlushAsync();
        using (ChatVideoNativeCancellation.Register(ct, flush.Cancel))
            await flush;
        ct.ThrowIfCancellationRequested();
        return bytes.ToArray();
    }
}
