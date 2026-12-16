using System;
using System.IO;
using System.Linq;
using System.Threading;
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

    private sealed class ChatAttachmentAudioVisit(StackPanel card, Button start, MediaPlayerElement element,
        MediaPlayer player, MediaSource source, Func<bool> ownsCard)
    {
        private int _revoked;
        internal StackPanel Card => card;
        internal Button Start => start;
        internal MediaPlayerElement Element => element;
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
        return card;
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
            if (!ownsCard()) return;
            var admitted = new ChatAttachmentAudioVisit(card, start, element, player, source, ownsCard);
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
            card.Children.Add(element);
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
        TryReleaseAttachmentAudio(() => visit.Card.Children.Remove(visit.Element));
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
