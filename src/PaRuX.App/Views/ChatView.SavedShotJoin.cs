using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage.Pickers;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private bool _savedShotJoinOpen;
    private sealed record HeldShot(MediaClip Clip, ChatVideoHeldInput Input, ChatSavedShotJoin.Shape Shape, string Sha256);

    private async Task ReviewSavedShotJoinAsync(Conversation owner, string originalText)
    {
        if (_savedShotJoinOpen) return;
        var origin = _boundAttachmentVisit;
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        if (owner.IsIncognito || XamlRoot is not { } root || App.MainWin is not { } window || origin is null
            || !IsLoaded || Visibility != Visibility.Visible || !OwnsComposerVisit(owner, origin)) return;
        using var lifetime = new CancellationTokenSource();
        var ct = lifetime.Token;
        long visit = session.ConversationRevision;
        string folder = AppPaths.GeneratedVideosDir;
        bool SameVisit() => ReferenceEquals(session.Conversation, owner)
            && !owner.IsIncognito && !session.IsBusy && !gaming.IsActive && session.ConversationRevision == visit
            && IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root) && OwnsComposerVisit(owner, origin)
            && _pendingAttachments.Count == 0 && InputBox.Text == originalText && AppPaths.GeneratedVideosDir == folder;
        bool Owns() => !ct.IsCancellationRequested && SameVisit();
        if (!Owns() || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
        var choices = ChatSavedShotJoin.Choices(checkpoint.Conversation, folder);
        if (!Owns() || choices.Count < 2)
        {
            if (Owns()) ShowTransientStatus(T("This saved chat needs two completed local MP4 clips. No media was opened.",
                "Servono due clip MP4 locali completate in questa chat salvata. Nessun file è stato aperto."));
            return;
        }

        ContentDialog? activeDialog = null;
        void Retire()
        {
            try { lifetime.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            void Hide()
            {
                try { activeDialog?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) Hide(); else DispatcherQueue.TryEnqueue(Hide);
        }
        void RetireUnloaded(object sender, RoutedEventArgs args) => Retire();
        void RetireGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        _savedShotJoinOpen = true;
        session.ConversationChanged += Retire;
        Unloaded += RetireUnloaded;
        gaming.StateChanged += RetireGaming;
        long? visibilityToken = null;
        try
        {
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) Retire();
            });
            var first = new ComboBox { Header = T("First clip", "Prima clip") };
            var second = new ComboBox { Header = T("Second clip", "Seconda clip") };
            for (int i = 0; i < choices.Count; i++)
            {
                string display = T($"Clip {i + 1}: {choices[i].Display}", $"Clip {i + 1}: {choices[i].Display}");
                first.Items.Add(display);
                second.Items.Add(display);
            }
            var choose = new ContentDialog
            {
                XamlRoot = root, Title = T("Choose two saved clips in order", "Scegli due clip salvate in ordine"),
                Content = new StackPanel { Spacing = 8, Children = { first, second } },
                PrimaryButtonText = T("Review this order", "Controlla questo ordine"), IsPrimaryButtonEnabled = false,
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            activeDialog = choose;
            bool Positions() => Owns() && first.SelectedIndex >= 0 && first.SelectedIndex < choices.Count
                && second.SelectedIndex >= 0 && second.SelectedIndex < choices.Count && first.SelectedIndex != second.SelectedIndex;
            void Update(object sender, SelectionChangedEventArgs args) => choose.IsPrimaryButtonEnabled = Positions();
            first.SelectionChanged += Update;
            second.SelectionChanged += Update;
            ChatSavedShotJoin.OrderedPair? selected = null;
            choose.PrimaryButtonClick += (_, args) =>
            {
                if (!Positions() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                { args.Cancel = true; return; }
                selected = ChatSavedShotJoin.Capture(owner, folder, choices[first.SelectedIndex], choices[second.SelectedIndex]);
                if (selected is null) args.Cancel = true;
            };
            if (!Owns() || await choose.ShowAsync() != ContentDialogResult.Primary || !Owns() || selected is not { } pair) return;
            activeDialog = null;
            bool OwnsPair() => Owns() && ChatSavedShotJoin.Capture(owner, folder, pair.First, pair.Second) == pair;
            bool ExactReview() => OwnsPair() && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint);
            if (!ExactReview()) return;

            lifetime.CancelAfter(TimeSpan.FromMinutes(2));
            using var sourceParent = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(folder, ct);
            if (sourceParent is null || !ExactReview()) return;
            await using var a = StoryNarrationWav.OpenOrdinaryWindowsStageRead(pair.First.Path);
            await using var b = StoryNarrationWav.OpenOrdinaryWindowsStageRead(pair.Second.Path);
            var shotA = await DecodeHeldShortShotAsync(a, pair.First.Size, ChatSavedShotJoin.MaximumInputFrames, OwnsPair, ct);
            var shotB = await DecodeHeldShortShotAsync(b, pair.Second.Size, ChatSavedShotJoin.MaximumInputFrames, OwnsPair, ct);
            if (!ExactReview() || ChatSavedShotJoin.Combined(shotA.Shape, shotB.Shape) is not { } plan)
                throw new InvalidDataException("The selected clips do not have the same verified short-video format.");
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            // MediaSource borrows the exact same file handles already proven
            // above. Keep both stream adapters alive until encoding ends;
            // disposing an adapter could close its underlying FileStream.
            a.Position = 0;
            b.Position = 0;
            using var previewInputA = a.AsRandomAccessStream();
            using var previewInputB = b.AsRandomAccessStream();
            using var previewA = MediaSource.CreateFromStream(previewInputA, "video/mp4");
            using var previewB = MediaSource.CreateFromStream(previewInputB, "video/mp4");
            if (!await ConfirmHeldShotPlaybackAsync(root, previewA, previewB, shotA.Shape, shotB.Shape,
                    first.SelectedIndex + 1, second.SelectedIndex + 1, ExactReview, dialog => activeDialog = dialog)
                || !ExactReview()) return;

            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var destination = await picker.PickSingleFolderAsync();
            if (destination is null || !ExactReview()) return;
            lifetime.CancelAfter(TimeSpan.FromMinutes(2));
            var progress = new ContentDialog
            {
                XamlRoot = root, Title = T("Joining the two local clips…", "Unione delle due clip locali…"),
                Content = T("The original clips stay unchanged.", "Le clip originali non cambiano."),
                CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close
            };
            bool finishing = false;
            progress.Closing += (_, _) =>
            {
                if (!finishing)
                    try { lifetime.Cancel(); }
                    catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
            };
            activeDialog = progress;
            async Task<ContentDialogResult> ShowProgressAsync() => await progress.ShowAsync();
            Task<ContentDialogResult> panel = ShowProgressAsync();
            string? name;
            try
            {
                name = await EncodeSavedShotJoinAsync(owner, checkpoint, folder, pair, a, b, shotA, shotB,
                    plan, destination.Path, OwnsPair, ct);
            }
            finally
            {
                finishing = true;
                activeDialog = null;
                if (!panel.IsCompleted)
                {
                    try { progress.Hide(); await panel; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
            }
            if (!OwnsPair()) return;
            if (name is null)
                ShowTransientStatus(T("The ordered copy could not be saved safely. Both original clips were left unchanged.",
                    "Non è stato possibile salvare in sicurezza la copia ordinata. Le clip originali non sono cambiate."));
            else
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
                ShowTransientStatus(T($"Saved {name} in the chosen folder. Both originals are unchanged.",
                    $"Salvato {name} nella cartella scelta. Le clip originali non sono cambiate."));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (SameVisit()) ShowTransientStatus(T("The join was stopped. Both original clips are unchanged.",
                "L’unione è stata interrotta. Le clip originali non sono cambiate."));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            if (Owns()) ShowTransientStatus(T("Choose two matching short silent H.264 MP4 clips. No output was saved.",
                "Scegli due clip brevi H.264 MP4 senza audio, con lo stesso formato. Nessuna copia è stata salvata."));
        }
        finally
        {
            if (visibilityToken is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
            gaming.StateChanged -= RetireGaming;
            Unloaded -= RetireUnloaded;
            session.ConversationChanged -= Retire;
            _savedShotJoinOpen = false;
        }
    }

    private async Task<bool> ConfirmHeldShotPlaybackAsync(XamlRoot root, MediaSource first, MediaSource second,
        ChatSavedShotJoin.Shape shapeA, ChatSavedShotJoin.Shape shapeB, int labelA, int labelB,
        Func<bool> ownsReview, Action<ContentDialog?> setActive)
    {
        if (!ownsReview()) return false;
        using var playerA = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false };
        using var playerB = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false };
        playerA.CommandManager.IsEnabled = playerB.CommandManager.IsEnabled = false;
        var viewA = new MediaPlayerElement { Height = 128, AreTransportControlsEnabled = false };
        var viewB = new MediaPlayerElement { Height = 128, AreTransportControlsEnabled = false, Visibility = Visibility.Collapsed };
        viewA.SetMediaPlayer(playerA);
        viewB.SetMediaPlayer(playerB);
        var playA = new Button { Content = T($"Play first: clip {labelA}", $"Riproduci prima: clip {labelA}"), IsEnabled = false };
        var playB = new Button { Content = T($"Play second: clip {labelB}", $"Riproduci seconda: clip {labelB}"), IsEnabled = false };
        AutomationProperties.SetAutomationId(playA, "Chat_SavedJoin_FirstPlayback");
        AutomationProperties.SetAutomationId(playB, "Chat_SavedJoin_SecondPlayback");
        var status = new TextBlock
        {
            Text = T("Play both previews in order before saving. Neither saved clip will be changed.",
                "Riproduci entrambe le anteprime in ordine prima di salvare. Le clip salvate non cambiano."),
            TextWrapping = TextWrapping.Wrap
        };
        var confirm = new ContentDialog
        {
            XamlRoot = root, Title = T("Review the two ordered clips", "Controlla le due clip in ordine"),
            Content = new ScrollViewer
            {
                Content = new StackPanel { Spacing = 6, Children = { status, playA, playB, viewA, viewB } }
            },
            PrimaryButtonText = T("Choose folder and save copy", "Scegli cartella e salva copia"),
            CloseButtonText = T("Cancel", "Annulla"), DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
        };
        var review = new ChatSavedShotJoin.PlaybackReview(ownsReview);
        bool approved = false;
        bool Match(MediaPlayer player, ChatSavedShotJoin.Shape expected)
        {
            try
            {
                return ChatSavedShotJoin.MatchesReportedDuration(player.PlaybackSession.NaturalDuration, expected.Duration)
                    && player.PlaybackSession.NaturalVideoWidth == (uint)expected.Width
                    && player.PlaybackSession.NaturalVideoHeight == (uint)expected.Height;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
        }
        void Update()
        {
            playA.IsEnabled = review.CanPlay(1);
            playB.IsEnabled = review.CanPlay(2);
            confirm.IsPrimaryButtonEnabled = review.CanConfirm;
        }
        void Fail()
        {
            if (!review.Current) return;
            review.Fail();
            status.Text = T("Both exact previews could not be played. No copy can be saved.",
                "Non è stato possibile riprodurre entrambe le anteprime esatte. Nessuna copia può essere salvata.");
            Update();
        }
        void Opened(MediaPlayer player, int index, ChatSavedShotJoin.Shape shape)
        {
            if (!review.Current) return;
            if (!Match(player, shape)) { Fail(); return; }
            review.Opened(index, exact: true);
            Update();
        }
        void Ended(MediaPlayer player, int index, ChatSavedShotJoin.Shape shape)
        {
            if (!review.Current) return;
            if (!Match(player, shape)) { Fail(); return; }
            review.Ended(index, exact: true);
            Update();
        }
        void Play(MediaPlayer player, int index, ChatSavedShotJoin.Shape shape)
        {
            if (!review.CanPlay(index)) return;
            if (!Match(player, shape)) { Fail(); return; }
            if (!review.TryPlay(index, exact: true)) return;
            viewA.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            viewB.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
            Update();
            try
            {
                player.PlaybackSession.Position = TimeSpan.Zero;
                if (review.Current) player.Play();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { Fail(); }
        }
        void Playing(MediaPlaybackSession playback, MediaPlayerElement element, int index)
        {
            try { if (playback.PlaybackState != MediaPlaybackState.Playing) return; }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return; }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (review.Current && element.IsLoaded && element.Visibility == Visibility.Visible
                    && element.ActualWidth > 0 && element.ActualHeight > 0)
                    review.ObservedPlaying(index);
            });
        }
        playerA.PlaybackSession.PlaybackStateChanged += (sender, _) => Playing(sender, viewA, 1);
        playerB.PlaybackSession.PlaybackStateChanged += (sender, _) => Playing(sender, viewB, 2);
        playerA.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() => Opened(playerA, 1, shapeA));
        playerB.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() => Opened(playerB, 2, shapeB));
        playerA.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => Ended(playerA, 1, shapeA));
        playerB.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => Ended(playerB, 2, shapeB));
        playerA.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(Fail);
        playerB.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(Fail);
        playA.Click += (_, _) => Play(playerA, 1, shapeA);
        playB.Click += (_, _) => Play(playerB, 2, shapeB);
        confirm.PrimaryButtonClick += (_, args) =>
        {
            approved = review.CanConfirm && Match(playerA, shapeA) && Match(playerB, shapeB);
            if (!approved) args.Cancel = true;
        };
        setActive(confirm);
        try
        {
            if (!review.Current) return false;
            playerA.Source = first;
            if (!review.Current) return false;
            playerB.Source = second;
            if (!review.Current || await confirm.ShowAsync() != ContentDialogResult.Primary || !review.Current || !approved) return false;
            return true;
        }
        finally
        {
            review.Retire();
            setActive(null);
            playerA.Source = null;
            playerB.Source = null;
        }
    }

    private static async Task<HeldShot> DecodeHeldShortShotAsync(FileStream held, long length, int frameLimit,
        Func<bool> owns, CancellationToken ct)
    {
        if (!owns() || held.Length != length || length is < 1 or > ChatSavedShotJoin.MaximumInputBytes)
            throw new InvalidDataException("The reviewed short clip is unavailable.");
        // Prove one self-contained AVC track with exact bounded timing
        // before any decoder is given access to the selected bytes.
        var inspected = await ChatSavedShotJoin.InspectAsync(held, length, owns, ct);
        if (!owns() || inspected is null || inspected.Shape.Frames > frameLimit)
            throw new InvalidDataException("The selected short clip could not be verified.");
        var input = new ChatVideoHeldInput(length, ct);
        try
        {
            var storageFile = await CreateReviewedVideoInputAsync(held, input, ct);
            if (!owns()) throw new OperationCanceledException(ct);
            var opening = MediaClip.CreateFromFileAsync(storageFile);
            MediaClip clip;
            using (ChatVideoNativeCancellation.Register(ct, opening.Cancel)) clip = await opening;
            await input.RequireCompleteAsync();
            if (!owns()) throw new OperationCanceledException(ct);
            var props = clip.GetVideoEncodingProperties();
            if (props is null || props.FrameRate is not { } fps || props.Width > int.MaxValue || props.Height > int.MaxValue
                || ChatSavedShotJoin.Measure((int)props.Width, (int)props.Height, fps.Numerator, fps.Denominator,
                    clip.OriginalDuration, clip.EmbeddedAudioTracks?.Count, frameLimit) is not { } shape)
                throw new InvalidDataException("The exact silent short-video metrics could not be verified.");
            if (shape != inspected.Shape || !owns() || !input.IsComplete)
                throw new InvalidDataException("Native decode disagreed with the exact held clip.");
            return new(clip, input, shape, inspected.Sha256);
        }
        catch { input.Refuse(); throw; }
    }

    private static async Task<string?> EncodeSavedShotJoinAsync(Conversation owner,
        HistoryStore.NamedStoryboardCheckpoint checkpoint, string sourceFolder, ChatSavedShotJoin.OrderedPair pair,
        FileStream a, FileStream b, HeldShot shotA, HeldShot shotB, ChatSavedShotJoin.Shape plan,
        string destination, Func<bool> owns, CancellationToken ct)
    {
        bool Current() => owns() && !ct.IsCancellationRequested && shotA.Input.IsComplete && shotB.Input.IsComplete;
        bool Reviewed() => Current() && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint);
        if (!Reviewed() || ChatSavedShotJoin.Combined(shotA.Shape, shotB.Shape) != plan
            || shotA.Sha256 == shotB.Sha256) return null;
        using var target = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(destination, ct);
        if (target is null || !Reviewed()) return null;

        var composition = new MediaComposition();
        composition.Clips.Add(shotA.Clip);
        composition.Clips.Add(shotB.Clip);
        if (shotA.Clip.StartTimeInComposition != TimeSpan.Zero
            || !ChatSavedShotJoin.MatchesReportedDuration(shotA.Clip.EndTimeInComposition, shotA.Shape.Duration)
            || shotB.Clip.StartTimeInComposition != shotA.Clip.EndTimeInComposition
            || !ChatSavedShotJoin.MatchesReportedDuration(shotB.Clip.EndTimeInComposition, plan.Duration, reportCount: 2)
            || composition.Duration != shotB.Clip.EndTimeInComposition) return null;

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        var video = profile.Video ?? throw new InvalidOperationException("The local MP4 encoder is unavailable.");
        profile.Audio = null;
        video.Width = (uint)plan.Width;
        video.Height = (uint)plan.Height;
        video.FrameRate.Numerator = ChatSavedShotJoin.FramesPerSecond;
        video.FrameRate.Denominator = 1;
        video.PixelAspectRatio.Numerator = video.PixelAspectRatio.Denominator = 1;
        video.Bitrate = 8_000_000;
        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
        byte[] buffer = new byte[ChatSavedShotJoin.MaximumOutputBytes];
        int length;
        // A fixed-capacity stream is the only encoder destination. An
        // unsupported profile or an oversize write cannot touch a file.
        using (var bounded = new MemoryStream(buffer, 0, buffer.Length, writable: true, publiclyVisible: false))
        {
            bounded.SetLength(0);
            using var output = bounded.AsRandomAccessStream();
            if (!Reviewed()) return null;
            var preparation = transcoder.PrepareMediaStreamSourceTranscodeAsync(composition.GenerateMediaStreamSource(profile), output, profile);
            PrepareTranscodeResult result;
            using (ChatVideoNativeCancellation.Register(ct, preparation.Cancel)) result = await preparation;
            if (!Reviewed() || !result.CanTranscode) return null;
            var rendering = result.TranscodeAsync();
            using (ChatVideoNativeCancellation.Register(ct, rendering.Cancel)) await rendering;
            if (!Reviewed() || output.Size is < 1 or > ChatSavedShotJoin.MaximumOutputBytes
                || (ulong)bounded.Length != output.Size) return null;
            length = (int)output.Size;
        }
        using var encoded = new MemoryStream(buffer, 0, length, writable: false, publiclyVisible: false);
        var inspected = await ChatSavedShotJoin.InspectAsync(encoded, length, Reviewed, ct);
        if (inspected is null || inspected.Shape != plan || !Reviewed()) return null;

        string token = Guid.NewGuid().ToString("N");
        string name = "joined-" + token + ".mp4";
        string pending = Path.Combine(destination, ".parux-join-" + token + ".partial");
        string final = Path.Combine(destination, name);
        bool retained = false;
        using var stage = DocumentFileIntake.OpenWindowsStage(pending, needRead: true);
        try
        {
            DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, pending);
            if (!Reviewed()) return null;
            await stage.WriteAsync(buffer.AsMemory(0, length), ct);
            await Task.Run(() => stage.Flush(flushToDisk: true), ct);
            var encodedShot = await DecodeHeldShortShotAsync(stage, length, plan.Frames, Reviewed, ct);
            if (!Reviewed() || encodedShot.Shape != plan || encodedShot.Sha256 != inspected.Sha256 || !encodedShot.Input.IsComplete) return null;
            retained = HistoryStore.PublishReviewedSavedShotJoin(owner, checkpoint, sourceFolder, pair, Current, () =>
            {
                if (!Current()) return false;
                DocumentFileIntake.VerifyWindowsHandle(a.SafeFileHandle, pair.First.Path);
                DocumentFileIntake.VerifyWindowsHandle(b.SafeFileHandle, pair.Second.Path);
                DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, pending);
                if (!DocumentFileIntake.RenameWindowsStage(stage.SafeFileHandle, final)) return false;
                DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, final);
                return Current();
            });
            return retained ? name : null;
        }
        finally
        {
            if (!retained) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle);
        }
    }
}
