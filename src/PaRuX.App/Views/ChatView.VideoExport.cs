using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ExportChatVideoClipAsync(Conversation owner, ChatAttachment? source, string selectedPath,
        FileStream held, long reviewedBytes, ChatVideoClipRequest request, ChatVideoReviewLifetime visit, Func<bool> ownsReview)
    {
        ChatVideoRange selected = request.Range;
        ChatSession session = ChatSession.Current;
        bool CanSaveCopy() => visit.IsCurrent && ownsReview() && !GamingManager.Current.IsActive && (source is null
            ? session.CanSavePickedMediaCopy(owner) : session.CanEditChatMedia(owner, source, selectedPath));
        if (XamlRoot == null || !ChatVideoRangePolicy.CanExport(selected) || !CanSaveCopy()) return;

        var attachedReview = source is null ? null : session.CaptureAttachedVideoCopy(owner, source, selectedPath);
        if (source is not null && attachedReview is null)
        {
            if (ownsReview())
                ShowTransientStatus(T("The saved conversation no longer matches this review. Reopen the video and try again.",
                    "La conversazione salvata non coincide più con questa anteprima. Riapri il video e riprova."));
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var inputProof = new ChatVideoHeldInput(reviewedBytes, cts.Token);
        bool OwnsExportPublication() => attachedReview is null
            ? inputProof.IsComplete && visit.IsCurrent && ownsReview()
            : !cts.IsCancellationRequested && inputProof.IsComplete && CanSaveCopy();
        void RequireCurrent()
        {
            cts.Token.ThrowIfCancellationRequested();
            if (!CanSaveCopy()) throw new OperationCanceledException(cts.Token);
        }
        bool finishing = false, retained = false;
        StorageFile? output = null;
        var progress = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Saving a new video clip…", "Salvataggio di una nuova clip…"),
            Content = T("The original is unchanged. The selected interval is encoded locally as MP4.",
                "L’originale non cambia. L’intervallo selezionato viene codificato in locale come MP4."),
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
            if (!ChatVideoRangePolicy.MatchesClipTimeline(request, clip.OriginalDuration))
            {
                if (CanSaveCopy())
                    ShowTransientStatus(T("The video duration no longer matches the review. Reopen the video and check your marks; no clip was saved.",
                        "La durata del video non coincide più con l’anteprima. Riapri il video e controlla i riferimenti; nessuna clip è stata salvata."));
                return;
            }
            bool? expectAudio = ChatVideoRangePolicy.ExpectedClipAudio(request, request.RemoveAudio ? null : clip.EmbeddedAudioTracks?.Count);
            if (expectAudio is null)
                throw new InvalidDataException("The selected video’s audio tracks could not be verified.");
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
            var video = profile.Video ?? throw new InvalidOperationException("The local MP4 encoder profile is unavailable.");
            video.Bitrate = video.Bitrate == 0 ? 12_000_000u : Math.Min(video.Bitrate, 12_000_000u);
            if (expectAudio == false) profile.Audio = null;
            else
            {
                var audio = profile.Audio ?? throw new InvalidOperationException("The local MP4 audio profile is unavailable.");
                audio.Bitrate = audio.Bitrate == 0 ? 256_000u : Math.Min(audio.Bitrate, 256_000u);
            }
            clip.TrimTimeFromStart = selected.Start;
            clip.TrimTimeFromEnd = clip.OriginalDuration - selected.End;
            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(ChatVideoRangePolicy.MaximumClipBytes);
            var folder = await StorageFolder.GetFolderFromPathAsync(AppPaths.GeneratedVideosDir);
            RequireCurrent();
            output = await folder.CreateFileAsync("clip-" + Guid.NewGuid().ToString("N") + ".mp4", CreationCollisionOption.FailIfExists);
            RequireCurrent();
            var render = composition.RenderToFileAsync(output, MediaTrimmingPreference.Precise, profile);
            using (ChatVideoNativeCancellation.Register(cts.Token, render.Cancel))
            {
                if (await render != TranscodeFailureReason.None)
                    throw new InvalidOperationException("The local video encoder did not complete successfully.");
            }
            RequireCurrent();
            using var heldOutput = attachedReview is not null
                ? new FileStream(output.Path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            if (heldOutput is not null) DocumentFileIntake.VerifyWindowsHandle(heldOutput.SafeFileHandle, output.Path);
            var verifyClip = MediaClip.CreateFromFileAsync(output);
            MediaClip result;
            using (ChatVideoNativeCancellation.Register(cts.Token, verifyClip.Cancel))
                result = await verifyClip;
            RequireCurrent();
            long bytes = heldOutput?.Length ?? new FileInfo(output.Path).Length;
            if (!ChatVideoRangePolicy.MatchesClipOutput(request, result.OriginalDuration, bytes, expectAudio,
                result.EmbeddedAudioTracks?.Count))
                throw new InvalidDataException("The encoded clip did not match the reviewed export settings.");
            RequireCurrent();
            var copy = new ChatAttachment
            {
                FileName = output.Name, LocalPath = output.Path, MediaType = "video/mp4", SizeBytes = bytes
            };
            string notice = request.RemoveAudio
                ? T("Saved a separate clip with no audio tracks. The original video is unchanged.",
                    "Ho salvato una clip separata senza tracce audio. Il video originale è invariato.")
                : T("Saved a separate clip from the selected interval. The original video is unchanged.",
                    "Ho salvato una clip separata dall’intervallo selezionato. Il video originale è invariato.");
            if (OwnsExportPublication() && CanSaveCopy())
            {
                if (attachedReview is null)
                    retained = session.PublishPickedMediaCopy(owner, copy, notice, OwnsExportPublication);
                else
                {
                    var publish = session.CommitAttachedVideoCopy(attachedReview, copy, notice, frame: false, OwnsExportPublication);
                    retained = publish is not null;
                    heldOutput?.Dispose();
                    publish?.Invoke();
                }
            }
            if (!retained && ownsReview())
                ShowTransientStatus(T("The clip no longer belongs to the active chat; it was not added.",
                    "La clip non appartiene più alla chat attiva e non è stata aggiunta."));
        }
        catch (OperationCanceledException)
        {
            if (ownsReview()) ShowTransientStatus(T("Clip export cancelled. The original is unchanged.",
                "Esportazione annullata. Il video originale è invariato."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local video clip export failed: " + ex.GetType().Name);
            if (ownsReview()) ShowTransientStatus(T("The selected clip could not be saved locally.", "Non è stato possibile salvare la clip selezionata in locale."));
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
            // A StorageFile path is not a retained deletion handle. If ownership
            // cannot be proven from creation, do not delete whatever now uses it.
            if (output != null && !retained)
            {
                if (attachedReview is null)
                {
                    try { await output.DeleteAsync(StorageDeleteOption.PermanentDelete); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
                }
                else Log.Write("Unattached video export retained: output deletion ownership was not established.");
            }
        }

        async Task<ContentDialogResult> ShowProgressAsync() => await progress.ShowAsync();
    }
}
