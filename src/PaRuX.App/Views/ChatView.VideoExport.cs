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
        StorageFile input, ChatVideoClipRequest request)
    {
        ChatVideoRange selected = request.Range;
        ChatSession session = ChatSession.Current;
        bool CanSaveCopy() => !GamingManager.Current.IsActive && (source is null
            ? session.CanSavePickedMediaCopy(owner) : session.CanEditChatMedia(owner, source, selectedPath));
        if (XamlRoot == null || !ChatVideoRangePolicy.CanExport(selected) || !CanSaveCopy()) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        EventHandler stopForGaming = (_, _) =>
        {
            if (GamingManager.Current.IsActive)
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };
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
        GamingManager.Current.StateChanged += stopForGaming;
        Task<ContentDialogResult>? panel = null;
        try
        {
            panel = ShowProgressAsync();
            if (GamingManager.Current.IsActive) cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            MediaClip clip = await MediaClip.CreateFromFileAsync(input);
            cts.Token.ThrowIfCancellationRequested();
            if (!ChatVideoRangePolicy.MatchesClipTimeline(request, clip.OriginalDuration))
            {
                if (CanSaveCopy())
                    ShowTransientStatus(T("The video duration no longer matches the review. Reopen the video and check your marks; no clip was saved.",
                        "La durata del video non coincide più con l’anteprima. Riapri il video e controlla i riferimenti; nessuna clip è stata salvata."));
                return;
            }
            clip.TrimTimeFromStart = selected.Start;
            clip.TrimTimeFromEnd = clip.OriginalDuration - selected.End;
            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(ChatVideoRangePolicy.MaximumClipBytes);
            var folder = await StorageFolder.GetFolderFromPathAsync(AppPaths.GeneratedVideosDir);
            output = await folder.CreateFileAsync("clip-" + Guid.NewGuid().ToString("N") + ".mp4", CreationCollisionOption.FailIfExists);
            cts.Token.ThrowIfCancellationRequested();
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
            var video = profile.Video ?? throw new InvalidOperationException("The local MP4 encoder profile is unavailable.");
            video.Bitrate = video.Bitrate == 0 ? 12_000_000u : Math.Min(video.Bitrate, 12_000_000u);
            if (request.RemoveAudio) profile.Audio = null;
            else if (profile.Audio is { } audio)
                audio.Bitrate = audio.Bitrate == 0 ? 256_000u : Math.Min(audio.Bitrate, 256_000u);
            var render = composition.RenderToFileAsync(output, MediaTrimmingPreference.Precise, profile);
            using (cts.Token.Register(() =>
            {
                try { render.Cancel(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }))
            {
                if (await render != TranscodeFailureReason.None)
                    throw new InvalidOperationException("The local video encoder did not complete successfully.");
            }
            cts.Token.ThrowIfCancellationRequested();
            var result = await MediaClip.CreateFromFileAsync(output);
            long bytes = new FileInfo(output.Path).Length;
            int? audioTracks = request.RemoveAudio ? result.EmbeddedAudioTracks?.Count : null;
            if (!ChatVideoRangePolicy.MatchesClipOutput(request, result.OriginalDuration, bytes, audioTracks))
                throw new InvalidDataException("The encoded clip did not match the reviewed export settings.");
            cts.Token.ThrowIfCancellationRequested();
            var copy = new ChatAttachment
            {
                FileName = output.Name, LocalPath = output.Path, MediaType = "video/mp4", SizeBytes = bytes
            };
            string notice = request.RemoveAudio
                ? T("Saved a separate clip with no audio tracks. The original video is unchanged.",
                    "Ho salvato una clip separata senza tracce audio. Il video originale è invariato.")
                : T("Saved a separate clip from the selected interval. The original video is unchanged.",
                    "Ho salvato una clip separata dall’intervallo selezionato. Il video originale è invariato.");
            retained = CanSaveCopy() && (source is null
                ? session.PublishPickedMediaCopy(owner, copy, notice)
                : session.PublishLocalMediaCopy(owner, source, selectedPath, copy, notice, requireGamingIdle: true));
            if (!retained)
                ShowTransientStatus(T("The clip no longer belongs to the active chat; it was not added.",
                    "La clip non appartiene più alla chat attiva e non è stata aggiunta."));
        }
        catch (OperationCanceledException)
        {
            ShowTransientStatus(T("Clip export cancelled. The original is unchanged.",
                "Esportazione annullata. Il video originale è invariato."));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local video clip export failed: " + ex.GetType().Name);
            ShowTransientStatus(T("The selected clip could not be saved locally.", "Non è stato possibile salvare la clip selezionata in locale."));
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
            if (output != null && !retained)
            {
                try { await output.DeleteAsync(StorageDeleteOption.PermanentDelete); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
            }
        }

        async Task<ContentDialogResult> ShowProgressAsync() => await progress.ShowAsync();
    }
}
