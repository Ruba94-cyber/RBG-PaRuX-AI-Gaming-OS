using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatExplicitCopyPrivacyTests
{
    [Fact]
    public void Both_explicit_message_copy_controls_use_the_same_owned_action()
    {
        string view = ReadView();
        InOrder(Member(view, "private FrameworkElement BuildAssistantActions(", "private Button? BuildReplyCodingTaskAction("),
            "Button copy = BuildActionButton(", "ConfigureMessageCopy(copy, message, assistant: true);", "actions.Children.Add(copy);");
        InOrder(Member(view, "private StackPanel BuildUserMessageActions(", "private void ConfigureMessageCopy("),
            "Button copy = BuildActionButton(", "Chat_UserMessage_Copy_Button", "ConfigureMessageCopy(copy, message, assistant: false);",
            "actions.Children.Add(copy);");
    }

    [Fact]
    public void The_origin_view_and_current_text_are_rechecked_before_entering_the_clipboard()
    {
        InOrder(Member(ReadView(), "private void ConfigureMessageCopy(", "private async Task EditAndResendAsync("),
            "_boundAttachmentVisit", "_visuals.TryGetValue(message, out MessageVisuals? originalVisuals)",
            "bool incognito = owner.IsIncognito;", "bool OwnsMessage() => IsLoaded && Visibility == Visibility.Visible",
            "owner.IsIncognito == incognito && OwnsComposerVisit(owner, visit)",
            "ReferenceEquals(displayed, originalVisuals)", "owner.Messages.Contains(message)", "if (!OwnsMessage()) return;",
            "string? originalText = message.Content;", "assistant && IsGrillMeTurn(message)", "package.SetText(toCopy);",
            "if (!OwnsMessage() || !string.Equals(originalText, message.Content, StringComparison.Ordinal)) return;",
            "Clipboard.SetContentWithOptions(");
    }

    [Fact]
    public void Private_copy_never_falls_back_to_ordinary_clipboard_and_reports_only_accepted_options()
    {
        string copy = Member(ReadView(), "private void ConfigureMessageCopy(", "private async Task EditAndResendAsync(");
        InOrder(copy, "Other apps can still read it.", "if (incognito)", "bool copied = Clipboard.SetContentWithOptions(",
            "IsAllowedInHistory = false", "IsRoamable = false", "ShowTransientStatus(copied",
            "Couldn't copy to the clipboard.", "return;", "Clipboard.SetContent(package);", "catch (Exception ex)",
            "ex.GetType().Name", "Couldn't copy to the clipboard.");
        Assert.Equal(copy.IndexOf("Clipboard.SetContent(", StringComparison.Ordinal),
            copy.LastIndexOf("Clipboard.SetContent(", StringComparison.Ordinal));
    }

    [Fact]
    public void Composer_intercepts_both_pre_clipboard_events_without_altering_paste_or_text()
    {
        string view = ReadView();
        string marks = ReadView(".xaml");
        string input = Member(marks, "x:Name=\"InputBox\"", "TextChanged=\"InputBox_TextChanged\"");
        InOrder(input, "PreviewKeyDown=\"InputBox_PreviewKeyDown\"", "CopyingToClipboard=\"InputBox_CopyingToClipboard\"",
            "CuttingToClipboard=\"InputBox_CuttingToClipboard\"");
        Assert.DoesNotContain("Paste=", input);
        Assert.DoesNotContain("IsReadOnly=", input);

        string copy = Member(view, "private void InputBox_CopyingToClipboard(", "private void InputBox_TextChanged(");
        InOrder(copy, "TextControlCopyingToClipboardEventArgs e", "ReferenceEquals(sender, InputBox) && ComposerClipboardMustStayLocal()",
            "e.Handled = true;", "TextControlCuttingToClipboardEventArgs e",
            "ReferenceEquals(sender, InputBox) && ComposerClipboardMustStayLocal()", "e.Handled = true;",
            "_composerDraftWasPrivate || _composerOwner?.IsIncognito == true || ChatSession.Current.Conversation.IsIncognito;");
        Assert.DoesNotContain("Clipboard.SetContent", copy);
        Assert.DoesNotContain("Clipboard.Clear", copy);
        Assert.DoesNotContain("InputBox.Text =", copy);
    }

    [Fact]
    public void Private_composer_latch_outlives_the_previous_text_and_its_undo_stack()
    {
        string view = ReadView();
        string change = Member(view, "private void OnConversationChanged()", "private void OnMessageAdded(");
        InOrder(change, "bool replacePrivateEditorState = _composerDraftWasPrivate || _composerOwner?.IsIncognito == true || current.IsIncognito;",
            "_composerDraftWasPrivate = replacePrivateEditorState;", "_composerOwner = current;", "if (changedVisit && InputBox != null)",
            "InputBox.Text = draft;", "if (replacePrivateEditorState)", "InputBox.ClearUndoRedoHistory();",
            "_composerDraftWasPrivate = current.IsIncognito;");
        Assert.Contains("_composerDraftWasPrivate = _composerOwner.IsIncognito;", view);

        string text = Member(view, "private void InputBox_TextChanged(", "private void InputBox_GotFocus(");
        InOrder(text, "!current.IsIncognito", "ChatDraftCoordinator.Current.SaveDraft(current.Id, InputBox.Text);");
    }

    private static string ReadView(string suffix = ".xaml.cs")
    {
        string relative = "src/PaRuX.App/Views/ChatView" + suffix;
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }

    private static string Member(string source, string start, string end)
    {
        int begin = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int finish = source.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin);
        return source[begin..finish];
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
