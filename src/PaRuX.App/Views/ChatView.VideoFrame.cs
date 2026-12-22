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
        FileStream held, long reviewedBytes, ChatVideoFrameRequest request, ChatVideoReviewLifetime visit, Func<bool> ownsReview)
    {
        ChatSession session = ChatSession.Current;
        bool CanSaveCopy() => visit.IsCurrent && ownsReview() && !GamingManager.Current.IsActive && (source is null
            ? session.CanSavePickedMediaCopy(owner) : session.CanEditChatMedia(owner, source, selectedPath));
        if (XamlRoot == null || !CanSaveCopy()) return;

        var attachedReview = source is null ? null : session.CaptureAttachedVideoCopy(owner, source, selectedPath);
        if (source is not null && attachedReview is null)
        {
            if (ownsReview())
                ShowTransientStatus(T("The saved conversation no longer matches this review. Reopen the video and try again.",
                    "La conversazione salvata non coincide più con questa anteprima. Riapri il video e riprova."));
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var inputProof = new ChatVideoHeldInput(reviewedBytes, cts.Token);
        bool OwnsExportPublication() => attachedReview is null
            ? inputProof.IsComplete && visit.IsCurrent && ownsReview()
            : !cts.IsCancellationRequested && inputProof.IsComplete && CanSaveCopy();
        void RequireCurrent()
        {
            cts.Token.ThrowIfCancellationRequested();
            if (!CanSaveCopy()) throw new OperationCanceledException(cts.Token);
        }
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
        void CancelRetiredExport()
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            void HideRetiredPanel()
            {
                if (finishing) return;
                try { progress.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) HideRetiredPanel();
            else DispatcherQueue.TryEnqueue(HideRetiredPanel);
        }
        // The review player was already closed; this visit now owns the export.
        visit.ReleaseOnRetire(CancelRetiredExport);
        Task<ContentDialogResult>? panel = null;
        try
        {
            RequireCurrent();
            panel = ShowProgressAsync();
            RequireCurrent();
            var input = await CreateReviewedVideoInputAsync(held, inputProof, cts.Token);
            RequireCurrent();
            var openClip = MediaClip.CreateFromFileAsync(input);
            MediaClip clip;
            using (ChatVideoNativeCancellation.Register(cts.Token, openClip.Cancel))
                clip = await openClip;
            await inputProof.RequireCompleteAsync();
            RequireCurrent();
            if (!ChatVideoRangePolicy.MatchesFrameTimeline(request, clip.OriginalDuration))
                throw new InvalidDataException("The selected video frame is outside the reviewed duration.");
            var composition = new MediaComposition();
            composition.Clips.Add(clip);
            var extract = composition.GetThumbnailAsync(request.Position, request.Width, request.Height,
                VideoFramePrecision.NearestFrame);
            using var cancelExtract = ChatVideoNativeCancellation.Register(cts.Token, extract.Cancel);
            using var thumbnail = await extract;
            cancelExtract.Dispose();
            RequireCurrent();
            if (thumbnail.Size is 0 or > (ulong)ChatVideoRangePolicy.MaximumFrameBytes)
                throw new InvalidDataException("The local frame stream exceeds its byte limit.");
            thumbnail.Seek(0);
            var openDecoder = BitmapDecoder.CreateAsync(thumbnail);
            BitmapDecoder decoder;
            using (ChatVideoNativeCancellation.Register(cts.Token, openDecoder.Cancel))
                decoder = await openDecoder;
            RequireCurrent();
            if (!ChatVideoRangePolicy.SupportsFrameOutput(decoder.PixelWidth, decoder.PixelHeight))
                throw new InvalidDataException("The local frame exceeds its dimension limit.");
            var readPixels = decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            PixelDataProvider pixels;
            using (ChatVideoNativeCancellation.Register(cts.Token, readPixels.Cancel))
                pixels = await readPixels;
            RequireCurrent();
            byte[] data = pixels.DetachPixelData();
            int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
            if (data.Length != width * height * 4)
                throw new InvalidDataException("The decoded local frame has inconsistent pixel storage.");

            RequireCurrent();
            byte[] png = await EncodePreviewPngAsync(data, width, height, cts.Token);
            RequireCurrent();
            if (png.LongLength is <= 0 or > ChatVideoRangePolicy.MaximumFrameBytes)
                throw new InvalidDataException("The encoded frame exceeds its byte limit.");

            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(png.LongLength);
            output = Path.Combine(AppPaths.GeneratedImagesDir, "frame-" + Guid.NewGuid().ToString("N") + ".png");
            var copy = new ChatAttachment
            {
                FileName = Path.GetFileName(output), LocalPath = output, MediaType = "image/png", SizeBytes = png.LongLength
            };
            string time = ChatVideoRangePolicy.FormatMark(request.Position);
            string notice = T($"Saved the nearest frame to {time} s as a separate image. The video is unchanged.",
                $"Ho salvato il fotogramma più vicino a {time} s come immagine separata. Il video è invariato.");
            if (attachedReview is null)
            {
                // Keep the separately picked, potentially unsaved draft workflow unchanged.
                await using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    await stream.WriteAsync(png, cts.Token);
                }
                RequireCurrent();
                retained = OwnsExportPublication() && CanSaveCopy()
                    && session.PublishPickedMediaCopy(owner, copy, notice, OwnsExportPublication);
            }
            else
            {
                Action? publishAfterClose = null;
                await using (var stage = DocumentFileIntake.OpenWindowsStage(output))
                {
                    try
                    {
                        DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, output);
                        await stage.WriteAsync(png.AsMemory(), cts.Token);
                        await stage.FlushAsync(cts.Token);
                        RequireCurrent();
                        if (stage.Length != png.LongLength) throw new IOException("The frame staging length changed.");
                        if (OwnsExportPublication())
                        {
                            publishAfterClose = session.CommitAttachedVideoCopy(attachedReview, copy, notice, frame: true, OwnsExportPublication);
                            retained = publishAfterClose is not null;
                        }
                    }
                    finally
                    {
                        if (!retained) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle);
                    }
                }
                publishAfterClose?.Invoke();
            }
            if (!retained && ownsReview())
                ShowTransientStatus(T("The frame was not added to the active chat.", "Il fotogramma non è stato aggiunto alla chat attiva."));
        }
        catch (OperationCanceledException)
        {
            if (ownsReview()) ShowTransientStatus(T("Frame export cancelled. The video is unchanged.",
                "Esportazione annullata. Il video è invariato."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local video frame export failed: " + ex.GetType().Name);
            if (ownsReview()) ShowTransientStatus(T("The selected frame could not be saved locally.",
                "Non è stato possibile salvare il fotogramma in locale."));
        }
        finally
        {
            finishing = true;
            inputProof.Refuse();
            cts.Cancel();
            if (panel != null && !panel.IsCompleted)
            {
                try { progress.Hide(); await panel; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (attachedReview is null && owned && !retained && output != null)
            {
                try { File.Delete(output); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        async Task<ContentDialogResult> ShowProgressAsync() => await progress.ShowAsync();
    }
}
