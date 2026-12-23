using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatAttachmentAudioPreviewWiringTests
{
    private static string Source(string file)
    {
        const string relative = "src/PaRuX.App/Views";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative, file));
    }

    [Fact]
    public void The_audio_row_starts_only_on_its_explicit_current_action_and_does_not_change_video()
    {
        string view = Source("ChatView.xaml.cs");
        int video = view.IndexOf("attachment.MediaType.StartsWith(\"video/\"", StringComparison.Ordinal);
        int audio = view.IndexOf("attachment.MediaType.StartsWith(\"audio/\"", video, StringComparison.Ordinal);
        int next = view.IndexOf("attachment.MediaType == null", audio, StringComparison.Ordinal);
        Assert.True(video >= 0 && audio > video && next > audio);
        Assert.Contains("Source = MediaSource.CreateFromUri(", view[video..audio]);
        Assert.Contains("AutoPlay = false", view[video..audio]);
        Assert.Contains("BuildChatAttachmentAudio(message, attachment, alignment)", view[audio..next]);
        Assert.DoesNotContain("MediaSource.CreateFromUri(", view[audio..next]);

        string owner = Source("ChatView.AudioAttachments.cs");
        Assert.Contains("start.Click +=", owner);
        Assert.Contains("ReferenceEquals(session.Conversation, owner)", owner);
        Assert.Contains("ReferenceEquals(item, attachment)", owner);
        Assert.Contains("if (!OwnsCard() || start.Visibility != Visibility.Visible) return;", owner);
        Assert.Contains("player.Play();", owner);
        Assert.Contains("card.Unloaded +=", owner);
    }

    [Fact]
    public void Explicit_close_releases_only_the_current_preview_and_restores_owned_focus()
    {
        string owner = Source("ChatView.AudioAttachments.cs");
        int begin = owner.IndexOf("admitted.CloseRequested =", StringComparison.Ordinal);
        int end = owner.IndexOf("close.Click += admitted.CloseRequested;", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string click = owner[begin..end];
        Assert.Contains("if (!ReferenceEquals(_chatAttachmentAudio, admitted) || !admitted.IsCurrent()) return;", click);
        Assert.Contains("ReleaseChatAttachmentAudio(admitted);", click);
        Assert.Contains("if (_chatAttachmentAudio is null && ownsCard() && start.IsLoaded)", click);
        Assert.Contains("start.Focus(FocusState.Programmatic);", click);
        Assert.DoesNotContain("Play(", click);
        Assert.Contains("controls.Children.Add(close);", owner);
        Assert.Contains("visit.Close.Click -= close;", owner);
    }

    [Fact]
    public void Hidden_unloaded_or_replaced_chat_can_release_only_the_owned_player()
    {
        string view = Source("ChatView.xaml.cs");
        Assert.Contains("if (Visibility != Visibility.Visible) StopChatAttachmentAudio();", view);
        Assert.Contains("Unloaded += (_, _) => StopChatAttachmentAudio();", view);
        // 73f870125 retires the voice visit in the same gaming block, ahead of the player release.
        Assert.Matches(@"if \(gaming\)\s*\{[^{}]*voiceAtEntry\?\.RetireForGaming\([^;]*;\s*RetireChatAttachmentAudioForUi\(\);", view);
        Assert.Contains("if (gaming) StopChatAttachmentAudio();", view);
        Assert.Contains("RetireReadAloudForUi(Volatile.Read(ref _readAloudAttempt));", view);
        string owner = Source("ChatView.AudioAttachments.cs");
        Assert.Contains("exact.Revoke();", owner);
        Assert.Contains("_dispatcher.TryEnqueue(() => ReleaseChatAttachmentAudio(exact));", owner);
        Assert.Contains("if (!ReferenceEquals(_chatAttachmentAudio, visit)) return;", owner);
        Assert.Contains("_chatAttachmentAudio = null;", owner);
        Assert.Contains("visit.Player.Source = null", owner);
        Assert.Contains("visit.Card.Children.Remove(visit.Controls)", owner);
        Assert.Contains("visit.Player.Dispose()", owner);
        Assert.Contains("visit.Source.Dispose()", owner);
    }
}
