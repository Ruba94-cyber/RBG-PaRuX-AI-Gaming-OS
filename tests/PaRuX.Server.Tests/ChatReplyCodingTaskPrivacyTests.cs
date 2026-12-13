using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatReplyCodingTaskPrivacyTests
{
    [Fact]
    public void Private_reply_never_builds_the_durable_coding_handoff_control()
    {
        string view = ReadView();
        InOrder(view, "BuildReplyCodingTaskAction(message, visuals)", "actions.Children.Add(codingTask);");
        InOrder(Handoff(view), "ComposerAttachmentVisit? visit = _boundAttachmentVisit;",
            "if (owner.IsIncognito || !OwnsComposerVisit(owner, visit)) return null;",
            "Button button = BuildActionButton(", "button.Click +=");
    }

    [Fact]
    public void The_current_ordinary_visit_and_exact_reply_are_checked_before_reading_any_payload()
    {
        InOrder(Handoff(ReadView()), "bool OwnsReply() => !owner.IsIncognito && IsLoaded && Visibility == Visibility.Visible",
            "ReferenceEquals(XamlRoot, root)", "owner.Id == ownerId", "OwnsComposerVisit(owner, visit)",
            "_visuals.TryGetValue(message", "ReferenceEquals(displayed, visuals)", "owner.Messages.Contains(message)",
            "if (!OwnsReply()) return;", "SettingsStore.Current.Data.AgentCodingWorkspaceRoot",
            "string? proposalSource = message.Content;", "owner.Messages.IndexOf(message)", "ChatMessage? requestMessage = PreviousUser();",
            "owner.Messages.Take(replyPosition).LastOrDefault(item => item.Role == \"user\")",
            "string.Equals(requestSource, requestMessage?.Content, StringComparison.Ordinal)",
            "string.Equals(proposalSource, message.Content, StringComparison.Ordinal)");
    }

    [Fact]
    public void Dispatch_and_result_require_the_exact_review_and_never_automatically_replay()
    {
        string handoff = Handoff(ReadView());
        InOrder(handoff, "if (pending || XamlRoot is not { } root) return;", "if (!OwnsReview()) return;",
            "string goal =", "pending = true;", "if (!OwnsReview()) return;",
            "AgentOrchestratorClient.Current.CreateCodingTaskAsync(", "if (!OwnsReview()) return;",
            "ShowTransientStatus(T(\"Coding task", "catch (Exception ex)", "if (!OwnsReview()) return;");
        Assert.Equal(handoff.IndexOf("CreateCodingTaskAsync(", StringComparison.Ordinal),
            handoff.LastIndexOf("CreateCodingTaskAsync(", StringComparison.Ordinal));
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }

    private static string Handoff(string source)
    {
        int start = source.IndexOf("private Button? BuildReplyCodingTaskAction(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("private async Task ShowImageViewerAsync(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return source[start..end];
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
