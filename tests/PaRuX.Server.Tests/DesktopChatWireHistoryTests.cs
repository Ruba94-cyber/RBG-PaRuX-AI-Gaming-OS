using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DesktopChatWireHistoryTests
{
    [Fact]
    public void Private_request_keeps_local_text_and_model_choice_but_no_shared_context_or_actions()
    {
        var request = new PaRuX.Contracts.ChatCompletionRequest
        {
            Model = "parux-manual:reviewed.gguf",
            ConversationId = "shared-id",
            IncludeConversationHistory = true,
            Documents = new(),
            SkillId = "shared-skill",
            PresetId = "shared-preset",
            ComputerUseConsent = true,
            Messages = [new() { Role = "user", Content = "private example" }]
        };
        request.SkillParameters["__parux_project_scope"] = "shared-project";

        DesktopChatWireHistory.ApplyIncognitoPolicy(request);

        Assert.Equal("/api/v1/chat/incognito/completions", DesktopChatWireHistory.CompletionPath(true));
        Assert.Equal("/api/v1/chat/completions", DesktopChatWireHistory.CompletionPath(false));
        Assert.True(request.Incognito);
        Assert.False(request.IncludeConversationHistory);
        Assert.Null(request.ConversationId);
        Assert.Null(request.Documents);
        Assert.Null(request.SkillId);
        Assert.Null(request.PresetId);
        Assert.False(request.ComputerUseConsent);
        Assert.Empty(request.SkillParameters);
        Assert.Equal("private example", Assert.Single(request.Messages).Content);
        Assert.Equal("parux-manual:reviewed.gguf", request.Model);
    }

    [Theory]
    [InlineData("""{"parux_event":"model_routed"}""", false)]
    [InlineData("""{"parux_event":"computer_use_handoff","task":"untrusted data"}""", false)]
    [InlineData("""{"Parux_Event":"rag_sources","choices":[]}""", false)]
    [InlineData("""{"parux_\u0065vent":"cloud_fallback"}""", false)]
    [InlineData("""{"parux_event":null,"parux_event":"model_routed"}""", false)]
    [InlineData("""{"choices":[{"delta":{"content":"parux_event is just text"}}]}""", true)]
    [InlineData("""{"usage":{"completion_tokens":2}}""", true)]
    [InlineData("""{"\ud800":null}""", false)]
    [InlineData("[]", false)]
    [InlineData("{", false)]
    public void Private_reply_admission_rejects_shared_top_level_controls_not_model_text(string data, bool admitted) =>
        Assert.Equal(admitted, DesktopChatWireHistory.IsAdmittedPrivateReplyFrame(data));

    [Fact]
    public void Private_stream_checks_admission_before_any_ordinary_routing_or_handoff_callback()
    {
        string client = ReadSource("Services", "ChatClient.cs");
        int begin = client.IndexOf("var replyStream = new", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        InOrder(client[begin..], "data = await replyStream.ReadPayloadAsync(ct)",
            "if (incognito && !DesktopChatWireHistory.IsAdmittedPrivateReplyFrame(data))",
            "throw new LocalAiException(italian", "if (!incognito)", "ModelRouted?.Invoke(modelRoute)",
            "onComputerUseHandoff?.Invoke(handoffTask)");
    }

    [Fact]
    public void Shared_desktop_history_admits_only_identifiable_nonprivate_conversations()
    {
        Assert.False(DesktopChatWireHistory.IsShareable(null));
        Assert.False(DesktopChatWireHistory.IsShareable(new Conversation { Id = "" }));
        Assert.False(DesktopChatWireHistory.IsShareable(new Conversation { IsIncognito = true }));
        Assert.True(DesktopChatWireHistory.IsShareable(new Conversation()));
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"IsIncognito\":false}", true)]
    [InlineData("{\"IsIncognito\":true,\"IsIncognito\":false}", false)]
    [InlineData("{\"IsIncognito\":false,\"IsIncognito\":false}", false)]
    [InlineData("{\"isIncognito\":true,\"IsIncognito\":false}", false)]
    [InlineData("{\"IsIncognito\":null}", false)]
    [InlineData("{\"IsIncognito\":\"false\"}", false)]
    [InlineData("[]", false)]
    public void Legacy_shared_history_requires_one_exact_false_marker_or_no_marker(string json, bool expected) =>
        Assert.Equal(expected, DesktopChatWireHistory.HasShareablePrivacyMarker(json));

    [Theory]
    [InlineData("""{"id":"fixture","title":"ordinary"}""", true)]
    [InlineData("""{"id":"fixture","isIncognito":false}""", true)]
    [InlineData("""{"id":"fixture","other":{"isIncognito":true}}""", true)]
    [InlineData("""{"id":"fixture","isIncognito":true}""", false)]
    [InlineData("""{"id":"fixture","isIncognito":true,"isIncognito":false}""", false)]
    [InlineData("""{"id":"fixture","isIncognito":false,"isIncognito":false}""", false)]
    [InlineData("""{"id":"fixture","IsIncognito":false}""", false)]
    [InlineData("""{"id":"fixture","isIncognito":null}""", false)]
    [InlineData("""{"id":"fixture","isIncognito":"false"}""", false)]
    [InlineData("""{"id":"fixture","isIncognit\u006f":true}""", false)]
    [InlineData("""{"id":"fixture","updatedUtc":"not-a-date"}""", false)]
    [InlineData("""{"isIncognito":false}""", false)]
    [InlineData("null", false)]
    public void Paired_shelf_observes_privacy_before_decoding_a_summary(string json, bool admitted)
    {
        using var row = System.Text.Json.JsonDocument.Parse(json);
        var summary = DesktopChatWireHistory.ReadShareableSummary(row.RootElement);
        Assert.Equal(admitted, summary is not null);
        if (admitted) Assert.Equal("fixture", summary!.Id);
    }

    [Fact]
    public void Paired_desktop_refuses_private_summary_before_requesting_its_document()
    {
        string sync = ReadSource("Services", "ConversationSyncClient.cs");
        int begin = sync.IndexOf("public async Task<int> PullNewerAsync(", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        InOrder(sync[begin..], "ReadFromJsonAsync<List<JsonElement>>", "foreach (JsonElement row in summaries)",
            "DesktopChatWireHistory.ReadShareableSummary(row)", "if (summary == null) continue;",
            "using var getReq", "HasShareablePrivacyMarker(document.DocumentJson)", "HistoryStore.Save(conversation)");
    }

    [Fact]
    public void Switching_from_private_to_normal_cannot_send_or_save_the_old_composer()
    {
        string view = ReadSource("Views", "ChatView.xaml.cs");
        Assert.Contains("if (!ReferenceEquals(_composerOwner, owner)) return;", view);
        Assert.Contains("|| !OwnsComposerVisit(current, _boundAttachmentVisit)) return;", view);
        Assert.Contains("if (!current.IsIncognito && !_composerDraftWasPrivate)", view);
        Assert.Contains("string draft = current.IsIncognito ? string.Empty :", view);
        string client = ReadSource("Services", "ChatClient.cs");
        Assert.Contains("DesktopChatWireHistory.CompletionPath(incognito)", client);
        Assert.Contains("if (incognito) DesktopChatWireHistory.ApplyIncognitoPolicy(payload);", client);
        Assert.Contains("if (!incognito) ApplyDocumentMention(payload, wire);", client);
        string sync = ReadSource("Services", "ConversationSyncClient.cs");
        Assert.Contains("!DesktopChatWireHistory.IsShareable(conversation)", sync);
        Assert.Contains("!DesktopChatWireHistory.HasShareablePrivacyMarker(document.DocumentJson)", sync);
        Assert.Contains("if (HistoryStore.Save(conversation)) pulled++;", sync);
    }

    [Fact]
    public void Composer_attachments_require_the_same_visit_before_adoption_or_send()
    {
        string view = ReadSource("Views", "ChatView.xaml.cs");
        int begin = view.IndexOf("private void OnConversationChanged()", StringComparison.Ordinal);
        int end = view.IndexOf("private void OnMessageAdded(", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string rebind = view[begin..end];
        InOrder(rebind, "ObserveComposerVisit(ChatSession.Current.Conversation)", "_dispatcher.TryEnqueue",
            "!ReferenceEquals(visit, Volatile.Read(ref _observedAttachmentVisit))",
            "|| !ReferenceEquals(visit.Owner, current)) return;",
            "bool changedVisit = !ReferenceEquals(_boundAttachmentVisit, visit);",
            "if (changedVisit)", "_pendingAttachments.Clear();", "_audioDurations.Clear();",
            "RefreshAttachmentPanel();", "}", "if (changedVisit && !TryBindComposerEditor(current, visit)) return;",
            "if (_boundedChatRenderingInitialized)",
            "RebuildMessagesWindowed(resetBudget: true, preserveViewport: false, owner: current)");
        Assert.Equal(1, rebind.Split("_pendingAttachments.Clear();", StringSplitOptions.None).Length - 1);

        string renderWindow = ReadSource("Views", "ChatView.RenderWindow.cs");
        Assert.Contains("ChatSession.Current.ConversationChanged += OnConversationChanged;", view);
        Assert.Contains("InitializeBoundedChatRendering();", view);
        Assert.DoesNotContain("ConversationChanged -= OnConversationChanged", renderWindow);

        int owns = view.IndexOf("private bool OwnsComposerVisit(", StringComparison.Ordinal);
        int attach = view.IndexOf("private bool CanAttachToComposer(", owns, StringComparison.Ordinal);
        Assert.True(owns >= 0 && attach > owns);
        InOrder(view[owns..attach], "ReferenceEquals(visit.Owner, owner)",
            "ReferenceEquals(_boundAttachmentVisit, visit)",
            "ReferenceEquals(Volatile.Read(ref _observedAttachmentVisit), visit)",
            "ReferenceEquals(ChatSession.Current.Conversation, owner)");

        int send = view.IndexOf("private void Send()", StringComparison.Ordinal);
        int sendEnd = view.IndexOf("private async Task ChooseStoryRuntimeAsync(", send, StringComparison.Ordinal);
        Assert.True(send >= 0 && sendEnd > send);
        InOrder(view[send..sendEnd], "Conversation owner = ChatSession.Current.Conversation;",
            "if (!ReferenceEquals(_composerOwner, owner)) return;",
            "if (!OwnsComposerVisit(owner, _boundAttachmentVisit)) return;",
            "var attachments = new List<ChatAttachment>(_pendingAttachments);",
            "_pendingAttachments.Clear();", "ChatSession.Current.SendAsync(");
        Assert.Contains("!owner.IsIncognito && OwnsComposerVisit(owner, visit)", view);
        int audio = view.IndexOf("private async void AttachAudio_Click", StringComparison.Ordinal);
        Assert.True(audio >= 0);
        InOrder(view[audio..], "if (!CanAttachToComposer(owner, visit)) return;",
            "if (!await CopyToExactComposerAsync(owner, visit, destination, extensionName, attachment,",
            "await file.CopyAsync(stage, name, NameCollisionOption.FailIfExists)", "RefreshAttachmentPanel();");
        string drop = ReadSource("Views", "ChatView.Drop.cs");
        int exactCopy = drop.IndexOf("private async Task<bool> CopyToExactComposerAsync(", StringComparison.Ordinal);
        Assert.True(exactCopy >= 0);
        InOrder(drop[exactCopy..], "string copiedPath = await copy(stage, payloadName);",
            "if (!CanAttachToComposer(owner, visit)) return false;",
            "File.Move(stagedFile, final, overwrite: false);", "_pendingAttachments.Add(attachment);");
        Assert.Contains("AttachStorageItemsAsync(owner, visit, await e.DataView.GetStorageItemsAsync())", drop);
        Assert.Contains("AttachStorageItemsAsync(owner, visit, await view.GetStorageItemsAsync())", drop);
        Assert.Contains("if (!OwnsComposerVisit(owner, visit)) return;", drop);
    }

    private static void InOrder(string source, params string[] pieces)
    {
        int position = 0;
        foreach (string piece in pieces)
        {
            int found = source.IndexOf(piece, position, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Expected after offset {position}: {piece}");
            position = found + piece.Length;
        }
    }

    private static string ReadSource(string folder, string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", folder, name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }

    [Theory]
    [InlineData("cancelled", false)]
    [InlineData("failed", false)]
    [InlineData("restart", false)]
    [InlineData(null, true)]
    public void Ordinary_history_keeps_completed_answers_and_user_questions_without_sending_partial_text(
        string? interruption, bool streaming)
    {
        var previous = new ChatMessage { Role = "user", Content = "Describe the report." };
        var completed = new ChatMessage { Role = "assistant", Content = "One completed summary." };
        var question = new ChatMessage { Role = "user", Content = "Now describe the appendix." };
        var incomplete = new ChatMessage
        {
            Role = "Assistant", Content = "This draft is unfinished", TextInterruption = interruption, IsStreaming = streaming
        };
        var followUp = new ChatMessage { Role = "user", Content = "Please list the headings." };
        ChatMessage[] history = [previous, completed, question, incomplete, followUp];

        Assert.Equal(new[] { previous, completed, question, followUp },
            DesktopChatWireHistory.Select(history, continueFinalMessage: false));
        Assert.Equal("This draft is unfinished", history[3].Content);
        Assert.Equal(interruption, history[3].TextInterruption);
        Assert.Equal(streaming, history[3].IsStreaming);
    }

    [Fact]
    public void An_ineligible_final_message_does_not_allow_continuing_an_older_valid_answer()
    {
        var prior = new ChatMessage { Role = "assistant", Content = "Earlier valid text" };
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([]));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "assistant", Content = "  " }]));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "assistant", Content = "Error notice", IsError = true }]));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "user", Content = "New question" }]));
        Assert.True(DesktopChatWireHistory.HasUsableContinuation([prior,
            new ChatMessage { Role = "assistant", Content = "Reviewed draft", TextInterruption = "cancelled" }]));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData(null)]
    public void Explicit_continuation_keeps_exact_final_prefix_and_required_user_but_not_older_drafts(string? selectedInterruption)
    {
        var older = new ChatMessage { Role = "assistant", Content = "Do not send", TextInterruption = "failed" };
        var question = new ChatMessage { Role = "user", Content = "Describe the report." };
        // Desktop sets IsStreaming on the selected reply before calling ContinueAsync.
        var selected = new ChatMessage
        {
            Role = "assistant", Content = "The reviewed prefix", TextInterruption = selectedInterruption, IsStreaming = true
        };
        ChatMessage[] history = [older, question, selected];
        Assert.Equal(new[] { question, selected }, DesktopChatWireHistory.Select(history, continueFinalMessage: true));
        Assert.Equal(new[] { question }, DesktopChatWireHistory.Select(history, continueFinalMessage: false));

        var unrelated = new ChatMessage { Role = "user", Content = "New question" };
        Assert.Equal(new[] { question, unrelated },
            DesktopChatWireHistory.Select([older, question, selected, unrelated], continueFinalMessage: true));
    }
}
