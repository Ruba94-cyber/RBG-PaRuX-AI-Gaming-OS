using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private ChatAttachmentAudioVisit? _chatAttachmentAudio;

    private sealed class ChatAttachmentAudioVisit(StackPanel card, Button start, StackPanel controls, Button close,
        MediaPlayer player, MediaSource source, Func<bool> ownsCard)
    {
        private int _revoked;
        internal StackPanel Card => card;
        internal Button Start => start;
        internal StackPanel Controls => controls;
        internal Button Close => close;
        internal RoutedEventHandler? CloseRequested { get; set; }
        internal MediaPlayer Player => player;
        internal MediaSource Source => source;
        internal TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs>? Failed { get; set; }
        internal bool IsCurrent() => Volatile.Read(ref _revoked) == 0 && ownsCard();
        internal void Revoke() => Interlocked.Exchange(ref _revoked, 1);
    }

    private FrameworkElement BuildChatAttachmentAudio(ChatMessage message, ChatAttachment attachment,
        HorizontalAlignment alignment)
    {
        ChatSession session = ChatSession.Current;
        Conversation owner = session.Conversation;
        string path = attachment.LocalPath;
        var card = new StackPanel { HorizontalAlignment = alignment, Margin = new Thickness(0, 8, 0, 4) };
        var start = new Button { Content = T("Play attached audio", "Riproduci l’audio allegato") };
        AutomationProperties.SetAutomationId(start, "Chat_AttachedAudio_Play");
        AutomationProperties.SetName(start, T("Play attached audio: ", "Riproduci l’audio allegato: ") + attachment.FileName);
        card.Children.Add(start);
        card.Unloaded += (_, _) =>
        {
            if (_chatAttachmentAudio is { } current && ReferenceEquals(current.Card, card))
                ReleaseChatAttachmentAudio(current);
        };
        start.Click += (_, _) =>
        {
            XamlRoot? root = XamlRoot;
            bool OwnsCard() => root is not null && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && card.IsLoaded && ReferenceEquals(card.XamlRoot, root)
                && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()
                && ReferenceEquals(session.Conversation, owner) && owner.Messages.Any(item => ReferenceEquals(item, message))
                && message.Attachments?.Any(item => ReferenceEquals(item, attachment)) == true
                && string.Equals(attachment.LocalPath, path, StringComparison.Ordinal);
            if (!OwnsCard() || start.Visibility != Visibility.Visible) return;
            OpenChatAttachmentAudio(card, start, attachment.FileName, path, OwnsCard);
        };
        if (!owner.IsIncognito && owner.ParentConversationId is null && owner.ParentMessageId is null
            && attachment.MediaType is ("audio/wav" or "audio/x-wav")
            && string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            var use = new Button { Content = T("Use as scene narration…", "Usa come narrazione della scena…") };
            AutomationProperties.SetAutomationId(use, "Chat_AttachedAudio_UseSceneNarration");
            AutomationProperties.SetHelpText(use, T("Review this saved WAV and choose a scene without narration in this chat.",
                "Verifica questo WAV salvato e scegli una scena senza narrazione nella stessa chat."));
            long revision = session.ConversationRevision;
            use.Click += async (_, _) =>
            {
                if (use.IsEnabled)
                    await ReviewChatWaveNarrationAsync(owner, revision, message, attachment, card, use);
            };
            card.Children.Add(use);
        }
        return card;
    }

    private bool _chatWaveNarrationReview;

    private async Task ReviewChatWaveNarrationAsync(Conversation owner, long revision, ChatMessage message,
        ChatAttachment attachment, StackPanel card, Button use)
    {
        if (_chatWaveNarrationReview || XamlRoot is not { } root) return;
        var session = ChatSession.Current;
        using var visit = CaptureVideoReviewVisit(owner);
        if (visit is null) return;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        CancellationToken ct = lifetime.Token;
        ContentDialog? dialog = null;
        bool OwnsCard() => !ct.IsCancellationRequested && visit.IsCurrent && revision == session.ConversationRevision
            && card.IsLoaded && ReferenceEquals(root, card.XamlRoot) && session.CanReviewStoryNarrationPicker;
        void Retire()
        {
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            void Close()
            {
                try { dialog?.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (_dispatcher.HasThreadAccess) Close();
            else _dispatcher.TryEnqueue(Close);
        }
        void RetireCard(object sender, RoutedEventArgs args) => Retire();

        _chatWaveNarrationReview = true;
        use.IsEnabled = false;
        card.Unloaded += RetireCard;
        visit.ReleaseOnRetire(Retire);
        using var closeOnTimeout = ct.Register(() => _dispatcher.TryEnqueue(() =>
        {
            try { dialog?.Hide(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }));
        try
        {
            if (!OwnsCard() || ChatWavNarrationHandoff.CaptureSource(owner, message, attachment) is not { } source
                || !CharacterReferenceFileReview.IsOrdinaryManagedReference(attachment, AppPaths.AttachmentsDir, AppPaths.GeneratedAudioDir))
            {
                if (OwnsCard()) ShowTransientStatus(T("Choose an exact saved local WAV in this chat.", "Scegli un WAV locale salvato in questa chat."));
                return;
            }

            // This verified ordinary file remains held through the explicit review and commit.
            await using var heldSource = StoryNarrationWav.OpenOrdinaryWindowsStageRead(source.Path);
            bool OwnsSource() => OwnsCard() && ChatWavNarrationHandoff.CaptureSource(owner, message, attachment) == source;
            if (await ChatWavNarrationHandoff.VerifyAsync(source, heldSource, OwnsSource, ct) is not { } verified
                || !OwnsSource())
            {
                if (OwnsCard()) ShowTransientStatus(T("This is not a supported canonical PCM16 WAV.", "Questo WAV non è in un formato PCM16 canonico supportato."));
                return;
            }
            var checkpoint = await Task.Run(() => HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true), ct);
            if (!OwnsSource() || checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || !ChatWavNarrationHandoff.MatchesSource(checkpoint.Conversation, source)) return;
            var options = Enumerable.Range(1, ChatCharacterReferencePolicy.MaximumScenes)
                .Select(number => ChatWavNarrationHandoff.CaptureTarget(owner, number))
                .OfType<ChatWavNarrationHandoff.Target>()
                .Where(target => ChatWavNarrationHandoff.CaptureTarget(checkpoint.Conversation, target.Number) == target).ToArray();
            if (options.Length == 0)
            {
                if (OwnsSource()) ShowTransientStatus(T("No scene has an exactly empty narration slot in this saved storyboard.",
                    "In questo storyboard salvato non ci sono scene con uno spazio narrazione verificato come libero."));
                return;
            }

            string length = verified.Review.DurationSeconds.ToString("0.00", System.Globalization.CultureInfo.CurrentUICulture);
            var choices = new ComboBox { Header = T("Scene without narration", "Scena senza narrazione"), SelectedIndex = -1 };
            AutomationProperties.SetAutomationId(choices, "Chat_AttachedAudio_NarrationScene");
            foreach (var target in options) choices.Items.Add($"{target.Number}. {target.Title}");
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = T($"Saved WAV: {source.Name}. {length} s, PCM16. An exact local copy will be linked; the original is unchanged.",
                    $"WAV salvato: {source.Name}. {length} s, PCM16. Verrà associata una copia locale esatta; l’originale non cambia."),
                TextWrapping = TextWrapping.Wrap
            });
            body.Children.Add(choices);
            dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Review narration attachment", "Verifica allegato di narrazione"), Content = body,
                PrimaryButtonText = T("Attach exact WAV copy", "Associa copia WAV esatta"), CloseButtonText = T("Cancel", "Annulla"),
                DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
            };
            AutomationProperties.SetAutomationId(dialog, "Chat_AttachedAudio_NarrationReview");
            ChatWavNarrationHandoff.Target? Target() => (uint)choices.SelectedIndex < (uint)options.Length
                ? options[choices.SelectedIndex] : null;
            bool OwnsTarget(ChatWavNarrationHandoff.Target selected) => OwnsSource() && Target() == selected
                && ChatWavNarrationHandoff.CaptureTarget(owner, selected.Number) == selected;
            choices.SelectionChanged += (_, _) =>
            {
                if (dialog is not null) dialog.IsPrimaryButtonEnabled = Target() is { } selected && OwnsTarget(selected);
            };
            ChatWavNarrationHandoff.Target? confirmed = null;
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (Target() is { } selected && OwnsTarget(selected)) confirmed = selected;
                else args.Cancel = true;
            };
            var outcome = await dialog.ShowAsync();
            dialog = null;
            if (outcome != ContentDialogResult.Primary || confirmed is not { } exact || !OwnsTarget(exact)) return;
            bool attached = await session.CommitReviewedChatWavNarrationAsync(owner, checkpoint, source, exact,
                verified.Review, heldSource, revision, () => OwnsTarget(exact), ct);
            if (!attached && OwnsCard()) ShowTransientStatus(T("The saved WAV was not linked. No existing track changed.",
                "Il WAV salvato non è stato associato. Nessuna traccia esistente è cambiata."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException || IsAttachmentAudioFailure(ex))
        {
            if (OwnsCard()) ShowTransientStatus(T("The saved WAV could not be verified and attached.",
                "Non è stato possibile verificare e associare il WAV salvato."));
        }
        finally
        {
            card.Unloaded -= RetireCard;
            dialog = null;
            _chatWaveNarrationReview = false;
            if (card.IsLoaded && ReferenceEquals(root, card.XamlRoot)) use.IsEnabled = true;
        }
    }

    private void OpenChatAttachmentAudio(StackPanel card, Button start, string displayName, string path, Func<bool> ownsCard)
    {
        if (!ownsCard()) return;
        if (_chatAttachmentAudio is { } previous) ReleaseChatAttachmentAudio(previous);
        if (!ownsCard()) return;
        MediaSource? source = null;
        MediaPlayer? player = null;
        ChatAttachmentAudioVisit? visit = null;
        try
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) || !uri.IsFile || uri.IsUnc || !File.Exists(path))
                throw new IOException("The attached audio is not available as a local file.");
            source = MediaSource.CreateFromUri(uri);
            player = new MediaPlayer { AutoPlay = false };
            var element = new MediaPlayerElement
            {
                AreTransportControlsEnabled = true, AutoPlay = false, MaxWidth = 520, Height = 110,
                HorizontalAlignment = card.HorizontalAlignment
            };
            AutomationProperties.SetName(element, T("Audio player: ", "Lettore audio: ") + displayName);
            var close = new Button { Content = T("Stop and close audio", "Interrompi e chiudi l’audio") };
            AutomationProperties.SetAutomationId(close, "Chat_AttachedAudio_Close");
            AutomationProperties.SetHelpText(close, T("Stops this preview and releases its audio player.",
                "Interrompe l’anteprima e libera il lettore audio."));
            var controls = new StackPanel { Spacing = 6, HorizontalAlignment = card.HorizontalAlignment };
            controls.Children.Add(element);
            controls.Children.Add(close);
            if (!ownsCard()) return;
            var admitted = new ChatAttachmentAudioVisit(card, start, controls, close, player, source, ownsCard);
            admitted.CloseRequested = (_, _) =>
            {
                if (!ReferenceEquals(_chatAttachmentAudio, admitted) || !admitted.IsCurrent()) return;
                ReleaseChatAttachmentAudio(admitted);
                if (_chatAttachmentAudio is null && ownsCard() && start.IsLoaded)
                    start.Focus(FocusState.Programmatic);
            };
            close.Click += admitted.CloseRequested;
            visit = admitted;
            admitted.Failed = (_, _) => _dispatcher.TryEnqueue(() => RefuseChatAttachmentAudio(admitted));
            player.MediaFailed += admitted.Failed;
            _chatAttachmentAudio = admitted;
            element.SetMediaPlayer(player);
            player.Source = source;
            if (!admitted.IsCurrent() || !ReferenceEquals(_chatAttachmentAudio, admitted))
            {
                ReleaseChatAttachmentAudio(admitted);
                return;
            }
            start.Visibility = Visibility.Collapsed;
            card.Children.Add(controls);
            if (!admitted.IsCurrent() || !ReferenceEquals(_chatAttachmentAudio, admitted))
            {
                ReleaseChatAttachmentAudio(admitted);
                return;
            }
            player.Play(); // The click explicitly requested playback; no attach or navigation auto-plays.
        }
        catch (Exception ex) when (IsAttachmentAudioFailure(ex))
        {
            if (visit is not null)
                RefuseChatAttachmentAudio(visit);
            else if (ownsCard())
                ShowChatAttachmentAudioUnavailable();
        }
        finally
        {
            if (visit is null)
            {
                TryReleaseAttachmentAudio(() => player?.Dispose());
                TryReleaseAttachmentAudio(() => source?.Dispose());
            }
        }
    }

    private void ShowChatAttachmentAudioUnavailable() =>
        ShowTransientStatus(T("The local audio could not be played.", "Non è stato possibile riprodurre l’audio locale."));

    private void RefuseChatAttachmentAudio(ChatAttachmentAudioVisit visit)
    {
        if (!ReferenceEquals(_chatAttachmentAudio, visit)) return;
        bool present = visit.IsCurrent();
        ReleaseChatAttachmentAudio(visit);
        if (present && _chatAttachmentAudio is null) ShowChatAttachmentAudioUnavailable();
    }

    private void RetireChatAttachmentAudioForUi()
    {
        if (Volatile.Read(ref _chatAttachmentAudio) is not { } exact) return;
        exact.Revoke();
        _dispatcher.TryEnqueue(() => ReleaseChatAttachmentAudio(exact));
    }

    private void StopChatAttachmentAudio()
    {
        if (_chatAttachmentAudio is { } current) ReleaseChatAttachmentAudio(current);
    }

    private void ReleaseChatAttachmentAudio(ChatAttachmentAudioVisit visit)
    {
        if (!ReferenceEquals(_chatAttachmentAudio, visit)) return;
        _chatAttachmentAudio = null;
        visit.Revoke();
        TryReleaseAttachmentAudio(() => { if (visit.Failed is { } failure) visit.Player.MediaFailed -= failure; });
        TryReleaseAttachmentAudio(() => visit.Player.Pause());
        TryReleaseAttachmentAudio(() => visit.Player.Source = null);
        TryReleaseAttachmentAudio(() => { if (visit.CloseRequested is { } close) visit.Close.Click -= close; });
        TryReleaseAttachmentAudio(() => visit.Card.Children.Remove(visit.Controls));
        TryReleaseAttachmentAudio(() => visit.Player.Dispose());
        TryReleaseAttachmentAudio(() => visit.Source.Dispose());
        TryReleaseAttachmentAudio(() => visit.Start.Visibility = Visibility.Visible);
    }

    private static bool IsAttachmentAudioFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException;

    private static void TryReleaseAttachmentAudio(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) when (IsAttachmentAudioFailure(ex)) { }
    }
}
