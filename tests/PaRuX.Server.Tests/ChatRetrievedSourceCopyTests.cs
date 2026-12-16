using System;
using System.IO;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatRetrievedSourceCopyTests
{
    [Fact]
    public void Copies_exact_order_and_distinct_labels_without_splitting_commas()
    {
        string[] labels = ["Guide, version 2.pdf, p. 4 (indexed copy 1)",
            "Previous indexed version: Guide, version 2.pdf, p. 4", "Overview 📄.docx, Heading: Scope"];
        Assert.Equal(string.Join("\n", labels), ChatRetrievedSourceCopy.Read(labels));
    }

    [Fact]
    public void Incomplete_or_unbounded_receipts_are_never_partially_copied()
    {
        Assert.Null(ChatRetrievedSourceCopy.Read(null));
        Assert.Null(ChatRetrievedSourceCopy.Read([]));
        foreach (string invalid in new[] { "", " ", "line\nreplacement", "fake\u2028line", "\uD800", new string('a', 513) })
            Assert.Null(ChatRetrievedSourceCopy.Read(["Visible.pdf", invalid]));
        Assert.Null(ChatRetrievedSourceCopy.Read(new string[33]));
    }

    [Fact]
    public void Ordinary_final_receipt_copy_checks_exact_view_revision_and_never_uses_ordinary_clipboard_fallback()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("private void ConfigureRetrievedSourceCopy(", StringComparison.Ordinal);
        int end = view.IndexOf("private void ConfigureMessageCopy(", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string copy = view[begin..end];
        Assert.Contains("if (!owner.IsIncognito && message.Role == \"assistant\")", view);
        Assert.Contains("visuals.DisplayedSourceCopy = !streaming && !message.IsError", view);
        Assert.Contains("ReferenceEquals(displayed, visuals)", copy);
        Assert.Contains("ConversationRevision == revision && OwnsComposerVisit(owner, visit)", copy);
        Assert.Contains("!owner.IsIncognito", copy);
        Assert.Contains("!message.IsStreaming", copy);
        Assert.Contains("owner.Messages.Contains(message)", copy);
        Assert.Equal(2, copy.Split("ChatRetrievedSourceCopy.Read(message.RagSources) != text", StringSplitOptions.None).Length - 1);
        Assert.Contains("Clipboard.SetContentWithOptions", copy);
        Assert.Contains("IsAllowedInHistory = false", copy);
        Assert.Contains("IsRoamable = false", copy);
        Assert.DoesNotContain("Clipboard.SetContent(", copy);
        Assert.DoesNotContain("message.Content", copy);
        Assert.DoesNotContain("await ", copy);
    }
}
