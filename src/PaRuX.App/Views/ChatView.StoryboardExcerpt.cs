using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ExportReviewedStoryboardExcerptAsync(Conversation owner,
        HistoryStore.NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.StoryClipPreview exact,
        long imageLimit, FileStream held, ChatVideoClipRequest reviewed, ChatVideoReviewLifetime visit, Func<bool> ownsReview)
    {
        if (XamlRoot is not { } root || App.MainWin is not { } window || !OperatingSystem.IsWindows()) return;
        var session = ChatSession.Current;
        using var cts = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        bool Current() => !ct.IsCancellationRequested && visit.IsCurrent && XamlRoot == root && ownsReview()
            && session.CanEditChatMedia(owner, exact.Attachment, exact.AttachmentPath);
        bool Reviewed() => Current() && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint);
        if (!Reviewed() || reviewed.RemoveAudio) return;

        void Retire() { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        visit.ReleaseOnRetire(Retire);

        bool finishing = false;
        Task<ContentDialogResult>? panel = null;
        ContentDialog? progress = null;
        var inputProof = new ChatVideoHeldInput(exact.Receipt.SizeBytes, ct);
        ChatVideoHeldInput? outputProof = null;
        bool attempted = false, published = false;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || !Reviewed()) return;
            cts.CancelAfter(TimeSpan.FromMinutes(3));
            attempted = true;

            using var target = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(folder.Path, ct);
            using var originalFolder = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(
                Path.GetDirectoryName(exact.AttachmentPath)!, ct);
            if (target is null || originalFolder is null || !Reviewed()) return;
            DocumentFileIntake.VerifyWindowsHandle(held.SafeFileHandle, exact.AttachmentPath);
            progress = new ContentDialog
            {
                XamlRoot = root, Title = T("Saving a storyboard excerpt…", "Salvataggio di un estratto dello storyboard…"),
                Content = T("The excerpt is a separate file. The storyboard and the original clip stay unchanged.",
                    "L’estratto è un file separato. Lo storyboard e la clip originale non cambiano."),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            progress.Closing += (_, _) => { if (!finishing) Retire(); };
            panel = ShowProgressAsync(progress);
            if (!Reviewed()) return;

            var source = await CreateReviewedVideoInputAsync(held, inputProof, ct);
            if (!Reviewed()) return;
            var open = MediaClip.CreateFromFileAsync(source);
            MediaClip clip;
            using (ChatVideoNativeCancellation.Register(ct, open.Cancel)) clip = await open;
            await inputProof.RequireCompleteAsync();
            if (!Reviewed() || !inputProof.IsComplete) return;
            var original = clip.GetVideoEncodingProperties();
            int? tracks = clip.EmbeddedAudioTracks?.Count;
            if (original is null || !ChatStoryboardExcerpt.MatchesSource(reviewed, clip.OriginalDuration,
                    original.Width, original.Height, tracks)) return;

            clip.TrimTimeFromStart = reviewed.Range.Start;
            clip.TrimTimeFromEnd = clip.OriginalDuration - reviewed.Range.End;
            var composition = new MediaComposition();
            composition.Clips.Add(clip);
            if (composition.Duration != reviewed.Range.Length) return;
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
            var video = profile.Video ?? throw new InvalidOperationException("The local MP4 encoder is unavailable.");
            video.Width = original.Width;
            video.Height = original.Height;
            video.Bitrate = video.Bitrate == 0 ? 8_000_000u : Math.Min(8_000_000u, video.Bitrate);
            if (tracks == 0) profile.Audio = null;
            else if (profile.Audio is not { } audio) return;
            else audio.Bitrate = audio.Bitrate == 0 ? 192_000u : Math.Min(192_000u, audio.Bitrate);

            var buffer = new byte[ChatStoryboardExcerpt.MaximumOutputBytes];
            int length;
            using (var bounded = new MemoryStream(buffer, 0, buffer.Length, writable: true, publiclyVisible: false))
            {
                bounded.SetLength(0);
                using var output = bounded.AsRandomAccessStream();
                if (!Reviewed()) return;
                var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
                var prepare = transcoder.PrepareMediaStreamSourceTranscodeAsync(composition.GenerateMediaStreamSource(profile), output, profile);
                PrepareTranscodeResult result;
                using (ChatVideoNativeCancellation.Register(ct, prepare.Cancel)) result = await prepare;
                if (!Reviewed() || !result.CanTranscode) return;
                var encode = result.TranscodeAsync();
                using (ChatVideoNativeCancellation.Register(ct, encode.Cancel)) await encode;
                if (!Reviewed() || output.Size is < 24 or > ChatStoryboardExcerpt.MaximumOutputBytes
                    || (ulong)bounded.Length != output.Size) return;
                length = (int)output.Size;
            }

            string token = Guid.NewGuid().ToString("N");
            string name = "story-excerpt-" + token + ".mp4";
            string pending = Path.Combine(folder.Path, ".parux-excerpt-" + token + ".partial");
            string final = Path.Combine(folder.Path, name);
            if (!Reviewed()) return;
            using (var stage = DocumentFileIntake.OpenWindowsStage(pending, needRead: true))
            {
                try
                {
                    DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, pending);
                    if (!Reviewed()) return;
                    await stage.WriteAsync(buffer.AsMemory(0, length), ct);
                    await Task.Run(() => stage.Flush(flushToDisk: true), ct);
                    stage.Position = 0;
                    await CompleteMp4Envelope.RequireCompleteAsync(stage, ct);
                    if (!Reviewed() || stage.Length != length) return;

                    // Validate layout, cut duration and audio on the same held stage
                    // that is later published; no independent path-based reopen.
                    var exactOutput = new ChatVideoHeldInput(length, ct);
                    outputProof = exactOutput;
                    var stagedSource = await CreateReviewedVideoInputAsync(stage, exactOutput, ct);
                    if (!Reviewed()) return;
                    var reopening = MediaClip.CreateFromFileAsync(stagedSource);
                    MediaClip decoded;
                    using (ChatVideoNativeCancellation.Register(ct, reopening.Cancel)) decoded = await reopening;
                    await exactOutput.RequireCompleteAsync();
                    var actual = decoded.GetVideoEncodingProperties();
                    if (!Reviewed() || !exactOutput.IsComplete || actual is null || !ChatStoryboardExcerpt.MatchesOutput(
                        reviewed, decoded.OriginalDuration, length, actual.Width, actual.Height, original.Width, original.Height,
                        decoded.EmbeddedAudioTracks?.Count, tracks!.Value)) return;
                    HistoryStore.PublishReviewedStoryboardExcerpt(owner, checkpoint, exact, imageLimit, Current, () =>
                    {
                        if (!Current() || !inputProof.IsComplete || !exactOutput.IsComplete) return false;
                        DocumentFileIntake.VerifyWindowsHandle(held.SafeFileHandle, exact.AttachmentPath);
                        DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, pending);
                        if (!Current()) return false;
                        published = DocumentFileIntake.RenameWindowsStage(stage.SafeFileHandle, final);
                        return published;
                    });
                }
                finally
                {
                    // Once the no-replace rename succeeds the final file is the
                    // user's copy: never delete it in a late callback.
                    if (!published) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle);
                }
            }
            if (published && visit.IsCurrent)
                ShowTransientStatus(T($"Saved separate excerpt: {name}", $"Estratto separato salvato: {name}"));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException
            or UnauthorizedAccessException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local storyboard excerpt failed: " + ex.GetType().Name);

        }
        finally
        {
            finishing = true;
            bool report = attempted && !published && Current();
            inputProof.Refuse();
            outputProof?.Refuse();
            cts.Cancel();
            if (progress is not null && panel is { IsCompleted: false })
            {
                try { progress.Hide(); await panel; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (report && visit.IsCurrent && ownsReview())
                ShowTransientStatus(T("The reviewed excerpt could not be saved. The original is unchanged.",
                    "Non è stato possibile salvare l’estratto verificato. L’originale non cambia."));
        }

        static async Task<ContentDialogResult> ShowProgressAsync(ContentDialog dialog) => await dialog.ShowAsync();
    }
}
