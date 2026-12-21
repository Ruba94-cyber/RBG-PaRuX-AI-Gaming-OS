using System;
using System.IO;
using Xunit;
using PaRuX.Services;

namespace PaRuX.Server.Tests;

public sealed class ChatDictationVisitTests
{
    [Fact]
    public void The_exact_attempt_is_retired_at_chat_change_before_the_visual_rebind()
    {
        string view = ReadView();
        InOrder(Member(view, "private void OnConversationChanged()", "private void OnMessageAdded("),
            "Interlocked.Increment(ref _dictationVisualRevision)", "ObserveComposerVisit(ChatSession.Current.Conversation)", "RetireDictationForHistoryChange();",
            "_dispatcher.TryEnqueue(", "if (changedVisit && !TryBindComposerEditor(current, visit)) return;");
        InOrder(Member(view, "private void RetireDictationForHistoryChange(", "private readonly WavPlayer"),
            "Volatile.Read(ref _dictationAttempt) is not { } attempt", "attempt.Retire();",
            "Volatile.Read(ref _dictationSequence) == attempt.Sequence", "_ptt.OnStartFailed();",
            "CancelDictationAttemptAsync(attempt, showNotice: false)");
    }

    [Fact]
    public void A_late_recorder_is_cancelled_instead_of_being_adopted_for_a_retired_chat()
    {
        InOrder(Member(ReadView(), "private async Task ToggleVoiceAsync()", "private static readonly SpeechWarmupCoordinator"),
            "if (owner.IsIncognito", "OwnsComposerVisit(owner, visit)", "new DictationAttempt(owner, ChatSession.Current.ConversationRevision,","visit, root, Interlocked.Increment(ref _dictationSequence))",
            "GetStatusAsync(attempt.Token).WaitAsync(attempt.Token)", "if (!OwnsDictation(attempt)) return;",
            "pendingRecorder = new MicrophoneRecorder();", "await pendingRecorder.StartAsync();",
            "if (!OwnsDictation(attempt) || !_voice.TryStart", "_recorder = pendingRecorder;",
            "if (OwnsDictation(attempt)) WarmSpeechEngineOnce();", "if (pendingRecorder != null) await pendingRecorder.CancelAsync();");
    }

    [Fact]
    public void Stop_warmup_and_transcription_require_the_same_visit_before_draft_or_auto_send()
    {
        string view = ReadView();
        string stop = Member(view, "private async Task StopVoiceAndTranscribeAsync(", "private void ShowPersistentVoiceStatus(");
        InOrder(stop, "await recorder.StopAsync();", "if (!OwnsDictation(attempt)) return;",
            "Task.Delay(VoiceMessages.ModelLoadWait, attempt.Token)", "if (!OwnsDictation(attempt)) return;",
            "CreateLinkedTokenSource(attempt.Token)", "await SpeechClient.Current.TranscribeAsync(",
            "WaitAsync(timeout.Token)", "timeout.Token.ThrowIfCancellationRequested();", "if (!OwnsDictation(attempt)) return;",
            "if (!OwnsDictation(attempt)) return;", "InputBox.Text = composed;", "if (!OwnsDictation(attempt)) return;",
            "TryAutoSendDictation(attempt, composed)");
        string entry = Member(view, "private bool TryAutoSendDictation(", "private void ShowPersistentVoiceStatus(");
        InOrder(entry, "_pendingAttachments.Count == 0", "string.Equals(InputBox.Text, composed, StringComparison.Ordinal)",
            "TryAdmitDictation(attempt.Owner, attempt.OwnerId, attempt.OwnerRevision,", "composed, OwnsExactDraft, attempt.Token)", "return false;",
            "if (OwnsExactDraft())", "ClearDraftIfMatches(attempt.OwnerId, composed);",
            "if (!OwnsExactDraft()) return true;", "InputBox.Text = string.Empty;");
        Assert.DoesNotContain("_pendingAttachments.Clear()", entry, StringComparison.Ordinal);
    }

    [Fact]
    public void The_real_session_admission_and_conversation_setter_share_one_gate_and_publish_after_it()
    {
        string main = Read("Services", "ChatSession.cs");
        string admission = Read("Services", "ChatSession.DictationAdmission.cs");
        InOrder(Member(main, "public Conversation Conversation", "private bool _isBusy;"),
            "private set", "lock (_persistGate)", "_conversation = value;", "Interlocked.Increment(ref _conversationRevision);");
        InOrder(admission, "route is not (RouteKind.ChatFast or RouteKind.ChatNormal or RouteKind.DeepReasoning)",
            "lock (_persistGate)", "ownsExactDraft() && !ct.IsCancellationRequested",
            "ReferenceEquals(Conversation, owner) && owner.Id == ownerId && ConversationRevision == ownerRevision", "ComicStoryChat.Parse(text)",
            "ModalityIntent.Classify(text) is not null", "ChatPrintableRevisionPolicy.InspectFollowUp", "if (!IsCurrent()) return false;",
            "owner.Messages.Add(request);", "Do not invoke view events", "PublishDictationRow(new(owner, ownerId, ownerRevision, request, request));",
            "StartDictatedTurnAsync(owner, ownerId, ownerRevision, request, text, route, ct)");
        string guarded = Member(admission, "internal bool TryAdmitDictation(", "// Do not invoke view events");
        Assert.DoesNotContain("PublishDictationRow(", guarded, StringComparison.Ordinal);
        Assert.DoesNotContain("await ", guarded, StringComparison.Ordinal);
        InOrder(admission, "private async Task StartDictatedTurnAsync(", "lock (_persistGate)",
            "ConversationRevision != ownerRevision", "request.Content != text", "await RunTurnAsync(",
            "dictationOwner: owner, dictatedRequest: request, dictationOwnerId: ownerId,", "dictationRevision: ownerRevision, dictatedText: text");
        InOrder(main, "bool OwnsDictationTurn()", "ConversationRevision == dictationRevision",
            "ReferenceEquals(dictationOwner.Messages.LastOrDefault(message => message.Role == \"user\"), dictatedRequest)",
            "string.Equals(dictatedRequest?.Content, dictatedText", "if (!DictationStillOwned()) return;",
            "Conversation turnConversation = dictationOwner ?? Conversation;",
            "if (!ReferenceEquals(turnConversation, Conversation) || !OwnsDictationTurn())",
            "await ChatClient.Current.StreamAsync(");
    }

    [Fact]
    public void Dictation_request_and_reply_rows_are_scoped_at_queue_and_paint_in_the_live_windowed_renderer()
    {
        string view = ReadView();
        string windowed = Read("Views", "ChatView.RenderWindow.cs");
        string main = Read("Services", "ChatSession.cs");
        string admission = Read("Services", "ChatSession.DictationAdmission.cs");
        Assert.Contains("DictationRowAdded += OnDictationRowAdded;", view, StringComparison.Ordinal);
        Assert.DoesNotContain("ConversationChanged -= OnConversationChanged", windowed, StringComparison.Ordinal);
        InOrder(Member(view, "private void OnConversationChanged()", "private void OnMessageAdded("),
            "if (changedVisit && !TryBindComposerEditor(current, visit)) return;", "RebuildMessagesWindowed(resetBudget: true, preserveViewport: false, owner: current)");
        InOrder(Member(view, "private void OnDictationRowAdded(", "private void PaintMessageAdded("),
            "Interlocked.Read(ref _dictationVisualRevision)", "Volatile.Read(ref _observedAttachmentVisit)",
            "session.OwnsDictationRow(row)", "_dispatcher.TryEnqueue", "IsLoaded && visualRevision ==",
            "OwnsComposerVisit(row.Owner, visit)", "session.OwnsDictationRow(row)", "if (!OwnsPaint()) return;",
            "PaintMessageAddedWindowed(row.Message, row.Owner)");
        InOrder(Member(admission, "internal bool OwnsDictationRow(", "private bool TryAppendDictationReply("),
            "lock (_persistGate)", "ReferenceEquals(Conversation, row.Owner)", "ConversationRevision == row.Revision",
            "row.Owner.Id == row.OwnerId && !row.Owner.IsIncognito",
            "ReferenceEquals(message, row.Request)", "ReferenceEquals(message, row.Message)");
        InOrder(Member(admission, "private bool TryAppendDictationReply(", "private void PublishDictationRow("),
            "lock (_persistGate)", "if (!ownsTurn()) return false;", "row.Owner.Messages.Add(row.Message);");
        InOrder(main, "DictationRow? dictationReply", "TryAppendDictationReply(dictationReply, DictationStillOwned)",
            "PublishDictationRow(dictationReply)", "else", "MessageAdded?.Invoke(reply);");
    }

    [Fact]
    public void Clearing_the_sent_draft_never_consumes_a_newer_draft_or_another_conversation()
    {
        var drafts = new ChatDraftCoordinator();
        drafts.SaveDraft("A", "Reviewed");
        drafts.SaveDraft("B", "Another conversation");
        drafts.SaveDraft("A", "Newer draft");
        drafts.ClearDraftIfMatches("A", "Reviewed");
        Assert.Equal("Newer draft", drafts.GetDraft("A"));
        Assert.Equal("Another conversation", drafts.GetDraft("B"));
        drafts.ClearDraftIfMatches("A", "Newer draft");
        Assert.False(drafts.HasDraft("A"));
        Assert.Equal("Another conversation", drafts.GetDraft("B"));
    }

    [Fact]
    public void Escape_unload_and_observed_gaming_cancel_dictation_without_changing_other_voice_entry_points()
    {
        string view = ReadView();
        InOrder(Member(view, "private void OnChatPreviewKeyDownVoice(", "private void OnChatUnloadedStopVoice("),
            "e.Key == VirtualKey.Escape && _voiceConversation != null", "_voiceConversation.Stop()",
            "e.Key == VirtualKey.Escape && _dictationAttempt is not null", "CancelVoiceRecording();");
        InOrder(Member(view, "private void OnChatUnloadedStopVoice(", "private VoiceConversationController? _voiceConversation;"),
            "_dictationAttempt)?.Retire();", "StopVoiceUiResources();");
        InOrder(Member(view, "private void OnVoiceGamingStateChanged(", "private async void VoiceMode_Click("),
            "bool gaming = LocalVoiceEnvironment.IsGamingActive();",
            "DictationAttempt? attempt = gaming ? Volatile.Read(ref _dictationAttempt) : null;",
            "attempt?.Retire();",
            "_dispatcher.TryEnqueue", "CancelDictationAttemptAsync(attempt, showNotice: false);");
        InOrder(Member(view, "private async void VoiceMode_Click(", "private void ApplyVoiceModeUi("),
            "if (_voiceStarting || _dictationAttempt is not null || _voice.Phase != VoiceRecordingPhase.Idle)",
            "var controller = new VoiceConversationController(");
    }

    private static string ReadView() => Read("Views", "ChatView.xaml.cs");

    private static string Read(string dir, string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", dir, file);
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
