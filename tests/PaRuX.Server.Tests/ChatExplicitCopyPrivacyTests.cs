using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatExplicitCopyPrivacyTests
{
    [Fact]
    public void Private_transport_refuses_before_reading_any_rejection_body()
    {
        string client = ReadChatService("ChatClient.cs");
        string rejection = Member(client, "if (!resp.IsSuccessStatusCode)", "// The upstream model never sees");
        InOrder(rejection, "if (incognito)", "throw new LocalAiException(PrivateRefusalMessage(resp.StatusCode, italian));",
            "string body", "resp.Content.ReadAsStringAsync", "ModalityRefusalPresenter.TryParse(body)", "Trim(body)");
        string note = Member(client, "internal static string PrivateRefusalMessage(", "public async Task StreamAsync(");
        Assert.Contains("HttpStatusCode.NotFound", note);
        Assert.Contains("request was not sent to ordinary Chat", note);
        Assert.Contains("HttpStatusCode.ServiceUnavailable", note);
        Assert.DoesNotContain("Trim(body)", note);
    }

    [Fact]
    public void Private_continuation_does_not_log_provider_or_transport_exception_details()
    {
        string session = ReadChatService("ChatSession.cs");
        string continuation = Member(session, "private async Task RunContinueTurnAsync(", "private void AddComputerUseApproval(");
        InOrder(continuation, "incognito: turnConversation.IsIncognito", "catch (LocalAiException ex)",
            """if (!turnConversation.IsIncognito) Log.Write("Continue turn refused: " + ex.Message);""",
            """targetAssistant.TextInterruption = "failed";""", "catch (Exception ex)",
            """if (!turnConversation.IsIncognito) Log.Write("Continue turn failed: " + ex);""",
            """targetAssistant.TextInterruption = "failed";""");
    }

    private static string ReadChatService(string name) => ReadRepoSource("src/PaRuX.App/Services/" + name);

    [Fact]
    public void Earlier_message_paging_keeps_exact_chat_visit_and_keyboard_focus()
    {
        string render = ReadView(".RenderWindow.cs");
        Assert.Contains("BuildLoadEarlierMessagesButton(hidden, owner, visit)", render);
        string pager = render[render.IndexOf("private Button BuildLoadEarlierMessagesButton(", StringComparison.Ordinal)..];
        InOrder(pager, "ReferenceEquals(button.XamlRoot, root)", "OwnsComposerVisit(owner, visit)",
            "MessagesPanel.Children.Contains(button)", "if (!OwnsPager()) return;",
            "button.FocusState == FocusState.Keyboard", "FocusManager.GetFocusedElement(root), button",
            "MessagesScroll.Focus(FocusState.Keyboard)", "if (!OwnsPager()) return;",
            "GrowBudget(owner.Messages.Count, _renderedMessageBudget)",
            "preserveViewport: true, owner: owner");
        Assert.DoesNotContain("ChatSession.Current", pager);
        Assert.DoesNotContain("remains saved", pager);
        string xaml = ReadView(".xaml");
        InOrder(xaml, "x:Name=\"MessagesScroll\"", "Chat_Transcript_ScrollViewer", "IsTabStop=\"True\"");
    }

    [Fact]
    public void Privacy_badge_updates_on_an_exact_local_visit_without_Core_status()
    {
        string view = ReadView();
        InOrder(Member(view, "public ChatView()", "_dispatcher = DispatcherQueue.GetForCurrentThread();"),
            "_observedAttachmentVisit = _boundAttachmentVisit", "RefreshConversationPrivacyBadge(_composerOwner, _boundAttachmentVisit);");
        InOrder(Member(view, "private void OnConversationChanged()", "private void OnMessageAdded("),
            "ReferenceEquals(visit, Volatile.Read(ref _observedAttachmentVisit))", "ReferenceEquals(visit.Owner, current)",
            "if (changedVisit && !TryBindComposerEditor(current, visit)) return;", "RefreshConversationPrivacyBadge(current, visit);");
        InOrder(Member(view, "private void RefreshConversationPrivacyBadge(", "private void RefreshLocalMediaTools("),
            "if (!OwnsComposerVisit(owner, visit)) return;",
            "IncognitoBadge.Visibility = owner.IsIncognito ? Visibility.Visible : Visibility.Collapsed;");
        Assert.Equal(2, view.Split("IncognitoBadge.Visibility", StringSplitOptions.None).Length);
        string badge = Member(ReadView(".xaml"), "x:Name=\"IncognitoBadge\"", "x:Name=\"ChatHelpButton\"");
        Assert.Contains("Chat_Incognito_Badge", badge);
        Assert.Contains("Chat history and sync are off.", badge);
        Assert.Contains("Cronologia chat e sincronizzazione disattivate.", badge);
    }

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
        string bind = Member(view, "private bool TryBindComposerEditor(", "private bool OwnsComposerVisit(");
        InOrder(bind, "bool replacePrivateEditorState = _composerDraftWasPrivate || _composerOwner?.IsIncognito == true || current.IsIncognito;",
            "_composerDraftWasPrivate = replacePrivateEditorState;", "InputBox.Text = draft;",
            "if (replacePrivateEditorState)", "InputBox.ClearUndoRedoHistory();", "if (!StillObserved()) return false;",
            "_composerDraftWasPrivate = current.IsIncognito;", "_composerOwner = current;", "_boundAttachmentVisit = visit;");
        Assert.Contains("_composerDraftWasPrivate = _composerOwner.IsIncognito;", view);

        string text = Member(view, "private void InputBox_TextChanged(", "private void InputBox_GotFocus(");
        InOrder(text, "!OwnsComposerVisit(current, _boundAttachmentVisit)) return;",
            "!current.IsIncognito && !_composerDraftWasPrivate", "ChatDraftCoordinator.Current.SaveDraft(current.Id, InputBox.Text);");
    }

    [Fact]
    public void Private_composer_restricts_input_assistance_until_the_exact_ordinary_visit_is_scrubbed_and_bound()
    {
        string view = ReadView();
        InOrder(Member(view, "public ChatView()", "private void OnLoaded("),
            "InitializeComponent();", "_composerDraftWasPrivate = _composerOwner.IsIncognito;",
            "if (_composerDraftWasPrivate)", "RestrictComposerInputAssistance();",
            "_observedAttachmentVisit = _boundAttachmentVisit = new ComposerAttachmentVisit(_composerOwner);");
        InOrder(Member(view, "private bool TryBindComposerEditor(", "private bool OwnsComposerVisit("),
            "if (current.IsIncognito)", "RestrictComposerInputAssistance();", "if (!StillObserved()) return false;",
            "InputBox.Text = draft;", "InputBox.ClearUndoRedoHistory();", "if (!StillObserved()) return false;",
            "_boundAttachmentVisit = visit;", "if (!current.IsIncognito && _ordinaryComposerInputSettings is { } ordinary)",
            "InputBox.IsSpellCheckEnabled = ordinary.SpellCheck;", "if (!StillObserved()) return false;",
            "InputBox.IsTextPredictionEnabled = ordinary.Prediction;", "if (!StillObserved()) return false;",
            "_ordinaryComposerInputSettings = null;");
    }

    [Fact]
    public void Both_message_editors_mark_input_private_before_assigning_private_text()
    {
        string view = ReadView();
        foreach (string editor in new[]
        {
            Member(view, "private void BeginEditingMessage(", "private static bool IsGrillMeTurn("),
            Member(view, "private async Task EditAndResendAsync(", "private async Task<string?> ReadPrivateMessageEditAsync("),
        })
            InOrder(editor, "var box = new TextBox", "ProtectPrivateMessageEditor(box, incognito);",
                "box.Text = message.Content ?? string.Empty;");

        InOrder(Member(view, "private static void ProtectPrivateMessageEditor(", "private Button BuildActionButton("),
            "if (!incognito) return;", "SetPrivateEditorInputHints(box);",
            "box.CopyingToClipboard +=", "box.CuttingToClipboard +=");
        InOrder(Member(view, "private static void SetPrivateEditorInputHints(", "private bool OwnsComposerVisit("),
            "box.IsSpellCheckEnabled = false;", "box.IsTextPredictionEnabled = false;");
    }

    [Fact]
    public void Composer_send_draft_and_activation_do_not_consume_the_editor_until_its_exact_visit_is_bound()
    {
        string view = ReadView();
        InOrder(Member(view, "private bool OwnsComposerVisit(", "private void RefreshConversationPrivacyBadge("),
            "ReferenceEquals(_boundAttachmentVisit, visit)", "ReferenceEquals(Volatile.Read(ref _observedAttachmentVisit), visit)",
            "ReferenceEquals(ChatSession.Current.Conversation, owner)");
        InOrder(Member(view, "private void Send()", "private void HideStatus()"),
            "if (!OwnsComposerVisit(owner, _boundAttachmentVisit)) return;", "string text = InputBox.Text");
        InOrder(Member(view, "private bool CanRestoreWorkspaceComposerDraft(", "public void ShowTransientStatus("),
            "OwnsComposerVisit(current, _boundAttachmentVisit)", "ChatDraftCoordinator.Current.HasDraft(current.Id)",
            "if (CanRestoreWorkspaceComposerDraft(current))", "InputBox.Text = ChatDraftCoordinator.Current.GetDraft(current.Id);");
    }

    [Fact]
    public void Private_message_row_disables_native_selection_and_actions_on_every_render_pass()
    {
        string view = ReadView();
        Assert.Contains("new MessageVisuals { RenderAsIncognito = owner.IsIncognito }", view);
        string render = Member(view, "private void RenderInto(", "private sealed record ReasoningTag(");
        InOrder(render, "bool incognito = visuals?.RenderAsIncognito != false || ComposerClipboardMustStayLocal();",
            "IsTextSelectionEnabled = !incognito", "defaultExpanded: true, incognito", "!incognito && message.IsStreaming",
            "!incognito && !message.IsStreaming", "tag.Incognito == incognito",
            "MarkdownRenderer.RenderStreaming(message.Content, panel, lead, incognito);",
            "MarkdownRenderer.Render(message.Content, panel, incognito);",
            "private FrameworkElement BuildReasoningPanel(", "IsTextSelectionEnabled = !incognito");
        Assert.DoesNotContain("IsTextSelectionEnabled = true", render);
    }

    [Fact]
    public void Delayed_message_rows_cannot_attach_to_a_different_or_revisited_conversation()
    {
        string view = ReadView();
        InOrder(Member(view, "private void OnMessageAdded(", "private void OnDictationRowAdded("),
            "QueueMessagePaint(message, windowed: false)", "Volatile.Read(ref _observedAttachmentVisit)",
            "ReferenceEquals(visit.Owner, session.Conversation)", "Conversation owner = visit.Owner;",
            "bool incognito = owner.IsIncognito;", "long revision = session.ConversationRevision;",
            "_dispatcher.TryEnqueue", "session.ConversationRevision == revision",
            "visualRevision == Interlocked.Read(ref _dictationVisualRevision)",
            "owner.IsIncognito == incognito && OwnsComposerVisit(owner, visit)",
            "owner.Messages.Contains(message)", "if (!OwnsPaint()) return;",
            "PaintMessageAddedWindowed(message, owner)", "PaintMessageAdded(message, OwnsPaint)");
        string bounded = ReadView(".RenderWindow.cs");
        InOrder(bounded, "QueueMessagePaint(message, windowed: true)",
            "if (!OwnsComposerVisit(owner, visit) || !owner.Messages.Contains(message)",
            "AppendMessageElement(message, true, owner, visit);",
            "if (!OwnsComposerVisit(owner, visit)) return;", "List<ChatMessage> messages = owner.Messages;",
            "AppendMessageElement(messages[index], false, owner, visit)");
        InOrder(Member(view, "private void RebuildMessages()", "private void BeginEditingMessage("),
            "if (!OwnsComposerVisit(owner, visit)) return;", "List<ChatMessage> messages = owner.Messages;",
            "AppendMessageElement(m, false, owner, visit)");
    }

    [Fact]
    public void Private_markdown_preserves_structure_but_neither_offers_native_copy_nor_launch_actions()
    {
        string renderer = ReadRepoSource("src/PaRuX.App/Services/MarkdownRenderer.cs");
        InOrder(renderer, "Render(string markdown, Panel target, bool incognito = false)",
            "BuildBlock(block, target.Children, incognito, out _)",
            "RenderStreaming(string markdown, Panel target, int lead, bool incognito = false)",
            "state.Incognito == incognito", "Lead = lead, Incognito = incognito",
            "BuildBlock(blocks[b], children, incognito, out TextBlock?");
        foreach (string entry in new[] { "AddParagraph", "BuildTable", "BuildHeading", "BuildListItem", "BuildCodeBlock" })
            Assert.Contains(entry + "(", renderer);
        Assert.Equal(5, renderer.Split("IsTextSelectionEnabled = !incognito", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("IsTextSelectionEnabled = true", renderer);
        InOrder(renderer, "bool previewable = !incognito && CodePreviewHandler", "if (previewable)",
            "CodePreviewHandler?.Invoke", "AddInlines(bold.Inlines,", "close - i - 2), incognito",
            "AddInlines(italic.Inlines,", "close - i - 1), incognito", "var labelRun = new Run",
            "if (incognito)", "target.Add(labelRun);", "else", "var link = new Hyperlink");
    }

    [Fact]
    public void Message_editors_intercept_native_private_copy_and_recheck_their_exact_visit_before_submission()
    {
        string view = ReadView();
        string inline = Member(view, "private void BeginEditingMessage(", "private static bool IsGrillMeTurn(");
        InOrder(inline, "_boundAttachmentVisit", "if (!OwnsMessageEdit(owner, visit, message, revision, incognito)) return;",
            "ProtectPrivateMessageEditor(box, incognito);", "continueBtn.Click +=",
            "if (!OwnsMessageEdit(owner, visit, message, revision, incognito)) return;", "ChatSession.Current.ContinueAsync");
        string modal = Member(view, "private async Task EditAndResendAsync(", "private Button BuildActionButton(");
        InOrder(modal, "_boundAttachmentVisit", "if (!OwnsMessageEdit(owner, visit, message, revision, incognito)) return;",
            "ProtectPrivateMessageEditor(box, incognito);",
            "await dialog.ShowAsync() != ContentDialogResult.Primary || !OwnsMessageEdit(owner, visit, message, revision, incognito)",
            "ChatSession.Current.ResendEditedUserMessageAsync",
            "ChatSession.Current.ConversationRevision == revision && owner.IsIncognito == incognito", "OwnsComposerVisit(owner, visit) && owner.Messages.Contains(message)",
            "if (!incognito) return;", "box.CopyingToClipboard +=", "args.Handled = true;",
            "box.CuttingToClipboard +=", "args.Handled = true;");
        Assert.DoesNotContain("Clipboard.SetContent", modal);
    }

    [Fact]
    public void Private_resend_retires_and_clears_the_exact_modal_without_changing_normal_edit()
    {
        string modal = Member(ReadView(), "private async Task EditAndResendAsync(", "private bool OwnsMessageEdit(");
        InOrder(modal, "if (incognito)", "await ReadPrivateMessageEditAsync(session, dialog, box, OwnsEdit)",
            "if (privateText is not null && OwnsEdit())", "session.ResendEditedUserMessageAsync(message, privateText);",
            "return;", "await dialog.ShowAsync() != ContentDialogResult.Primary",
            "ChatSession.Current.ResendEditedUserMessageAsync(message, box.Text);");
        InOrder(modal, "bool Current() => Volatile.Read(ref retired) == 0", "ReferenceEquals(XamlRoot, root) && ownsEdit()",
            "box.Text = string.Empty;", "box.ClearUndoRedoHistory();", "dialog.Content = null;",
            "Interlocked.Exchange(ref retired, 1)", "ClearEditor();", "dialog.Hide();",
            "session.ConversationChanged += Retire;", "Unloaded += OnUnloaded;",
            "if (!Current() || await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return null;",
            "return box.Text;", "finally", "session.ConversationChanged -= Retire;", "Unloaded -= OnUnloaded;", "ClearEditor();");
    }

    private static string ReadView(string suffix = ".xaml.cs") => ReadRepoSource("src/PaRuX.App/Views/ChatView" + suffix);

    private static string ReadRepoSource(string relative)
    {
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
