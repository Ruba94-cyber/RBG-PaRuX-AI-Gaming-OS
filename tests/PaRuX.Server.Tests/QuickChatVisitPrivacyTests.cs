using System;
using System.IO;
using PaRuX.Shell;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class QuickChatVisitPrivacyTests
{
    [Fact]
    public void Private_visit_never_owns_content_and_preserves_the_exact_ordinary_draft()
    {
        var state = new QuickChatVisitState();
        object ordinary = new();
        var original = new QuickChatVisitState.Visit(ordinary, "ordinary-fixture", 1, false);
        Assert.True(state.Observe(original));
        state.UpdateDraft(original, "keep this ordinary draft");
        Assert.Equal("keep this ordinary draft", state.Draft(original));

        // Even a same-ID private visit cannot inherit the ordinary input.
        var hidden = new QuickChatVisitState.Visit(new object(), original.OwnerId, 2, true);
        Assert.True(state.Observe(hidden));
        Assert.False(state.Allows(hidden));
        Assert.Equal(string.Empty, state.Draft(hidden));
        state.UpdateDraft(hidden, "must never be carried forward");
        state.UpdateDraft(original, "stale editor must be refused");
        Assert.False(state.Allows(original));

        var another = new QuickChatVisitState.Visit(new object(), "different-ordinary-fixture", 3, false);
        Assert.True(state.Observe(another));
        Assert.Equal(string.Empty, state.Draft(another));
        state.UpdateDraft(another, string.Empty); // Visiting, not replacing, the prior draft.

        var reopened = original with { Revision = 4 };
        Assert.True(state.Observe(reopened));
        Assert.False(state.Allows(original)); // Ordinary → private → same ordinary object.
        Assert.Equal("keep this ordinary draft", state.Draft(reopened));
        Assert.False(state.Observe(reopened));
    }

    [Fact]
    public void Only_the_exact_ordinary_reply_admitted_this_visit_can_report_completion()
    {
        var state = new QuickChatVisitState();
        var ordinary = new QuickChatVisitState.Visit(new object(), "ordinary-fixture", 1, false);
        var hidden = new QuickChatVisitState.Visit(new object(), "private-fixture", 2, true);
        object ordinaryReply = new(), privateReply = new();

        state.Observe(ordinary);
        Assert.False(state.TryCompleteBusyCycle(ordinary, ordinaryReply));
        state.ObserveStreamingReply(ordinary, ordinaryReply);
        Assert.True(state.OwnsStreamingReply(ordinary, ordinaryReply));
        Assert.False(state.TryCompleteBusyCycle(ordinary, privateReply));

        state.Observe(hidden);
        state.ObserveStreamingReply(hidden, privateReply);
        Assert.False(state.OwnsStreamingReply(hidden, privateReply));
        Assert.False(state.TryCompleteBusyCycle(hidden, privateReply));

        var reopened = ordinary with { Revision = 3 };
        state.Observe(reopened);
        state.ObserveStreamingReply(ordinary, ordinaryReply); // Delayed callback from the previous visit.
        Assert.False(state.TryCompleteBusyCycle(reopened, ordinaryReply));
        Assert.False(state.TryCompleteBusyCycle(reopened, privateReply));
        state.ObserveStreamingReply(reopened, ordinaryReply);
        Assert.True(state.TryCompleteBusyCycle(reopened, ordinaryReply));
        Assert.False(state.TryCompleteBusyCycle(reopened, ordinaryReply));

        state.ObserveStreamingReply(reopened, ordinaryReply);
        state.ForgetBusyCycle(); // Window hidden before completion.
        Assert.False(state.TryCompleteBusyCycle(reopened, ordinaryReply));
    }

    [Fact]
    public void Quick_Chat_checks_the_visit_at_dispatch_shell_and_session_entry()
    {
        string view = ReadSource("src/PaRuX.App/Windows/BubbleWindow.xaml.cs");
        string session = ReadSource("src/PaRuX.App/Services/ChatSession.cs");
        InOrder(view, "private void SendFromBubble()", "ReadQuickChatVisit()", "!AllowsQuickChat(visit)",
            "BubbleInput.Text", "TrySendFromQuickChat((Conversation)visit.Owner, visit.Revision, text)",
            "_quickChat.UpdateDraft(visit, string.Empty);", "if (!AllowsQuickChat(visit)) return;", "BubbleInput.Text = string.Empty;");
        InOrder(session, "internal bool TrySendFromQuickChat(", "lock (_persistGate)",
            "!ReferenceEquals(owner, Conversation) || ConversationRevision != revision || owner.IsIncognito",
            "_ = SendAsync(text);");
        InOrder(view, "private void BindQuickChatVisit(", "visit.IsSame(ReadQuickChatVisit())",
            "BubbleComposerBorder.Visibility = Visibility.Collapsed", "BubbleInput.IsEnabled = false",
            "BubbleContent.Children.Clear()", "BubbleStatus.Text = string.Empty", "_notificationTimer?.Stop()",
            "BubbleInput.Text = _quickChat.Draft(visit)", "BubbleInput.ClearUndoRedoHistory()",
            "if (!ordinary) return;", "BubbleInput.IsEnabled = true;");
        InOrder(view, "private void QueueOrdinaryReply(", "if (visit.Incognito) return;",
            "_dispatcher.TryEnqueue", "!AllowsQuickChat(visit) || !((Conversation)visit.Owner).Messages.Contains(message)",
            "if (admitStreamingReply) _quickChat.ObserveStreamingReply(visit, message);", "RenderLatestReply(visit);");
        InOrder(view, "private void OnSessionStateChanged()", "if (visit.Incognito) return;",
            "LatestOrdinaryReply(visit)", "_quickChat.OwnsStreamingReply(visit, latest)",
            "_quickChat.TryCompleteBusyCycle(visit, latest)", "ShowCollapsedNotification(visit,");
        InOrder(view, "private void ShowCollapsedNotification(QuickChatVisitState.Visit visit", "if (!AllowsQuickChat(visit)) return;",
            "CollapsedStatusText.Text = message;");
        InOrder(view, "private void RenderLatestReply(QuickChatVisitState.Visit visit)", "!AllowsQuickChat(visit)",
            "LatestOrdinaryReply(visit)", "if (!AllowsQuickChat(visit)) return;", "MarkdownRenderer.Render(last.Content, BubbleContent)");
        Assert.DoesNotContain("ChatSession.Current.Status", view);
        Assert.Contains("if (!AllowsQuickChat(ReadQuickChatVisit())) args.Handled = true", view);
    }

    private static string ReadSource(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int found = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing or out of order: " + snippet);
            position = found + snippet.Length;
        }
    }
}
