using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ExportChatVideoFrameAsync(Conversation owner, ChatAttachment? source, string selectedPath,
        StorageFile input, ChatVideoFrameRequest request)
    {
        ChatSession session = ChatSession.Current;
        bool CanSaveCopy() => !GamingManager.Current.IsActive && (source is null
            ? session.CanSavePickedMediaCopy(owner) : session.CanEditChatMedia(owner, source, selectedPath));
        if (XamlRoot == null || !CanSaveCopy()) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        EventHandler stopForGaming = (_, _) =>
        {
            if (GamingManager.Current.IsActive)
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };
        bool finishing = false, retained = false, owned = false;
        string? output = null;
        var progress = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Saving a separate frame…", "Salvataggio di un fotogramma separato…"),
            Content = T("The nearest frame is extracted locally. The source video is unchanged.",
                "Il fotogramma più vicino viene estratto in locale. Il video originale è invariato."),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
        };
        progress.Closing += (_, _) => { if (!finishing) cts.Cancel(); };
        GamingManager.Current.StateChanged += stopForGaming;
        Task<ContentDialogResult>? panel = null;
        try
        {
            panel = ShowProgressAsync();
            if (!CanSaveCopy()) cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            MediaClip clip = await MediaClip.CreateFromFileAsync(input);
            cts.Token.ThrowIfCancellationRequested();
            if (!ChatVideoRangePolicy.MatchesFrameTimeline(request, clip.OriginalDuration))
                throw new InvalidDataException("The selected video frame is outside the reviewed duration.");
            var composition = new MediaComposition();
            composition.Clips.Add(clip);
            var extract = composition.GetThumbnailAsync(request.Position, request.Width, request.Height,
                VideoFramePrecision.NearestFrame);
            using var cancelExtract = cts.Token.Register(() =>
            {
                try { extract.Cancel(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
            using var thumbnail = await extract;
            cts.Token.ThrowIfCancellationRequested();
            if (thumbnail.Size is 0 or > (ulong)ChatVideoRangePolicy.MaximumFrameBytes)
                throw new InvalidDataException("The local frame stream exceeds its byte limit.");
            thumbnail.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(thumbnail);
            if (!ChatVideoRangePolicy.SupportsFrameOutput(decoder.PixelWidth, decoder.PixelHeight))
                throw new InvalidDataException("The local frame exceeds its dimension limit.");
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            byte[] data = pixels.DetachPixelData();
            int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
            if (data.Length != width * height * 4)
                throw new InvalidDataException("The decoded local frame has inconsistent pixel storage.");

            cts.Token.ThrowIfCancellationRequested();
            if (!CanSaveCopy()) return;
            byte[] png = await EncodePreviewPngAsync(data, width, height);
            if (png.LongLength is <= 0 or > ChatVideoRangePolicy.MaximumFrameBytes)
                throw new InvalidDataException("The encoded frame exceeds its byte limit.");
            cts.Token.ThrowIfCancellationRequested();
            if (!CanSaveCopy()) return;

            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(png.LongLength);
            output = Path.Combine(AppPaths.GeneratedImagesDir, "frame-" + Guid.NewGuid().ToString("N") + ".png");
            await using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                await stream.WriteAsync(png, cts.Token);
            }
            cts.Token.ThrowIfCancellationRequested();
            var copy = new ChatAttachment
            {
                FileName = Path.GetFileName(output), LocalPath = output, MediaType = "image/png", SizeBytes = png.LongLength
            };
            string time = ChatVideoRangePolicy.FormatMark(request.Position);
            string notice = T($"Saved the nearest frame to {time} s as a separate image. The video is unchanged.",
                $"Ho salvato il fotogramma più vicino a {time} s come immagine separata. Il video è invariato.");
            retained = CanSaveCopy() && (source is null
                ? session.PublishPickedMediaCopy(owner, copy, notice)
                : session.PublishLocalMediaCopy(owner, source, selectedPath, copy, notice, requireGamingIdle: true));
            if (!retained)
                ShowTransientStatus(T("The frame was not added to the active chat.", "Il fotogramma non è stato aggiunto alla chat attiva."));
        }
        catch (OperationCanceledException)
        {
            ShowTransientStatus(T("Frame export cancelled. The video is unchanged.",
                "Esportazione annullata. Il video è invariato."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local video frame export failed: " + ex.GetType().Name);
            ShowTransientStatus(T("The selected frame could not be saved locally.",
                "Non è stato possibile salvare il fotogramma in locale."));
        }
        finally
        {
            GamingManager.Current.StateChanged -= stopForGaming;
            finishing = true;
            if (panel != null && !panel.IsCompleted)
            {
                try { progress.Hide(); await panel; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (owned && !retained && output != null)
            {
                try { File.Delete(output); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        async Task<ContentDialogResult> ShowProgressAsync() => await progress.ShowAsync();
    }
}
