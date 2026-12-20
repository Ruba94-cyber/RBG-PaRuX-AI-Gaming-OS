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
    [InlineData("""{"id":"fixture","ID":"fixture"}""", false)]
    [InlineData("""{"Id":"fixture"}""", false)]
    [InlineData("""{"isIncognito":false}""", false)]
    [InlineData("null", false)]
    public void Paired_shelf_observes_privacy_before_decoding_a_summary(string json, bool admitted)
    {
        using var row = System.Text.Json.JsonDocument.Parse(json);
        var summary = DesktopChatWireHistory.ReadShareableSummary(row.RootElement);
        Assert.Equal(admitted, summary is not null);
        if (admitted) Assert.Equal("fixture", summary!.Id);
    }

    [Theory]
    [InlineData("ordinary-mobile", true)]
    [InlineData("ordinary-desktop", true)]
    [InlineData("private-outer", false)]
    [InlineData("unknown-outer-policy", false)]
    [InlineData("aliased-private-outer", false)]
    [InlineData("ambiguous-private-outer", false)]
    [InlineData("private-inner", false)]
    [InlineData("aliased-private-inner", false)]
    [InlineData("outer-id-mismatch", false)]
    [InlineData("aliased-outer-id", false)]
    [InlineData("ambiguous-outer-id", false)]
    [InlineData("inner-id-mismatch", false)]
    [InlineData("ambiguous-inner-id", false)]
    [InlineData("aliased-document", false)]
    [InlineData("invalid-inner", false)]
    public async Task Only_the_exact_ordinary_detail_can_call_the_existing_store(string scenario, bool accepted)
    {
        const string expected = "fixture";
        string inner = """{"Id":"fixture","Messages":[{"Role":"user","Content":"synthetic"}]}""";
        string outerId = expected, extra = "", key = "documentJson", idKey = "id";
        switch (scenario)
        {
            case "ordinary-desktop": inner = inner.Insert(1, "\"IsIncognito\":false,"); extra = ",\"isIncognito\":false"; break;
            case "private-outer": extra = ",\"isIncognito\":true"; break;
            case "unknown-outer-policy": extra = ",\"isIncognito\":null"; break;
            case "aliased-private-outer": extra = ",\"IsIncognito\":false"; break;
            case "ambiguous-private-outer": extra = ",\"isIncognito\":true,\"isIncognito\":false"; break;
            case "private-inner": inner = inner.Insert(1, "\"IsIncognito\":true,"); break;
            case "aliased-private-inner": inner = inner.Insert(1, "\"isIncognito\":false,"); break;
            case "outer-id-mismatch": outerId = "Fixture"; break;
            case "aliased-outer-id": idKey = "ID"; break;
            case "ambiguous-outer-id": extra = ",\"ID\":\"fixture\""; break;
            case "inner-id-mismatch": inner = inner.Replace("fixture", "Fixture"); break;
            case "ambiguous-inner-id": inner = inner.Insert(1, "\"id\":\"fixture\","); break;
            case "aliased-document": key = "DocumentJson"; break;
            case "invalid-inner": inner = "[]"; break;
        }
        using var response = PairedDetail("{" + $"\"{idKey}\":\"{outerId}\",\"{key}\":"
            + System.Text.Json.JsonSerializer.Serialize(inner) + extra + "}");
        int decoded = 0;
        var store = new Dictionary<string, string>(StringComparer.Ordinal) { ["unrelated"] = "untouched" };
        bool saved = await DesktopChatWireHistory.TryPersistShareablePairedDetailAsync(response, expected, raw =>
        {
            decoded++;
            return System.Text.Json.JsonSerializer.Deserialize<Conversation>(raw);
        }, item =>
        {
            store.Add(item.Id, Assert.Single(item.Messages).Content);
            return true;
        }, default);
        Assert.Equal(accepted, saved);
        Assert.Equal(accepted ? 1 : 0, decoded);
        Assert.Equal(accepted, store.ContainsKey(expected));
        if (accepted) Assert.Equal("synthetic", store[expected]);
        Assert.Equal("untouched", store["unrelated"]);
        Assert.Equal(accepted ? 2 : 1, store.Count);
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("ranged", false)]
    [InlineData("partial", false)]
    [InlineData("wrong-type", false)]
    [InlineData("short-declaration", false)]
    [InlineData("duplicate-declaration", false)]
    [InlineData("oversized", false)]
    public async Task Only_whole_bounded_JSON_can_admit_an_ordinary_detail(string scenario, bool accepted)
    {
        const string body = """{"id":"fixture","documentJson":"{\"Id\":\"fixture\"}"}""";
        using var response = PairedDetail(body);
        switch (scenario)
        {
            case "ranged": response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-4/5"); break;
            case "partial": response.StatusCode = System.Net.HttpStatusCode.PartialContent; break;
            case "wrong-type": response.Content.Headers.ContentType = new("text/plain"); break;
            case "short-declaration": response.Content.Headers.ContentLength = 1; break;
            case "duplicate-declaration":
                response.Content.Headers.ContentLength = null;
                response.Content.Headers.TryAddWithoutValidation("Content-Length", [body.Length.ToString(), "1"]);
                break;
        }
        var result = await DesktopChatWireHistory.ReadShareablePairedDetailAsync(response, "fixture", default,
            byteLimit: scenario == "oversized" ? 20 : 1000);
        Assert.Equal(accepted, result is not null);
    }

    [Fact]
    public async Task Cancellation_before_the_save_callback_does_not_write_a_retired_detail()
    {
        using var response = PairedDetail("""{"id":"fixture","documentJson":"{\"Id\":\"fixture\"}"}""");
        using var cancel = new CancellationTokenSource();
        int saves = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DesktopChatWireHistory.TryPersistShareablePairedDetailAsync(
            response, "fixture", raw =>
            {
                cancel.Cancel();
                return System.Text.Json.JsonSerializer.Deserialize<Conversation>(raw);
            }, _ => { saves++; return true; }, cancel.Token));
        Assert.Equal(0, saves);
    }

    private static System.Net.Http.HttpResponseMessage PairedDetail(string body) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json")
    };

    [Theory]
    [InlineData("whole", true)]
    [InlineData("non-array", false)]
    [InlineData("partial", false)]
    [InlineData("range", false)]
    [InlineData("encoded", false)]
    [InlineData("wrong-type", false)]
    [InlineData("length", false)]
    public async Task Paired_shelf_accepts_only_a_whole_bounded_JSON_list_with_individual_row_privacy(string scenario, bool accepted)
    {
        const string body = """
            [{"id":"older"},{"id":"ordinary","isIncognito":false},{"id":"private","isIncognito":true},
             {"id":"ambiguous","isIncognito":true,"isIncognito":false},{"id":"alias","IsIncognito":false}]
            """;
        using var reply = PairedDetail(scenario == "non-array" ? "{}" : body);
        switch (scenario)
        {
            case "partial": reply.StatusCode = System.Net.HttpStatusCode.PartialContent; break;
            case "range": reply.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-5/10"); break;
            case "encoded": reply.Content.Headers.ContentEncoding.Add("gzip"); break;
            case "wrong-type": reply.Content.Headers.ContentType = new("text/plain"); break;
            case "length": reply.Content.Headers.ContentLength = 1; break;
        }
        var rows = await DesktopChatWireHistory.ReadShareablePairedShelfAsync(reply, default);
        if (!accepted) Assert.Empty(rows);
        else Assert.Equal(new[] { "older", "ordinary" },
            rows.Select(row => row.Id));
    }

    [Theory]
    [InlineData(true, "private")]
    [InlineData(false, "private")]
    [InlineData(true, "aliased")]
    [InlineData(false, "ambiguous")]
    public async Task A_duplicate_privacy_claim_withholds_only_its_exact_identity(bool firstOrdinary, string conflicting)
    {
        const string ordinary = """{"id":"fixture","isIncognito":false}""";
        string opposite = conflicting switch
        {
            "private" => """{"id":"fixture","isIncognito":true}""",
            "aliased" => """{"Id":"fixture","isIncognito":true}""",
            _ => """{"id":"fixture","isIncognito":false,"isIncognito":true}"""
        };
        using var response = PairedDetail("[" + (firstOrdinary ? ordinary + "," + opposite : opposite + "," + ordinary)
            + "," + """{"id":"independent","isIncognito":false},{"id":"Fixture"}]""");
        var rows = await DesktopChatWireHistory.ReadShareablePairedShelfAsync(response, default);
        Assert.Equal(new[] { "independent", "Fixture" }, rows.Select(row => row.Id));
    }

    [Theory]
    [InlineData("\"updatedUtc\":\"2025-01-02T03:04:05Z\",", true)]
    [InlineData("\"updatedUtc\":\"2025-01-02T03:04:05+00:00\",", true)]
    [InlineData("\"updatedUtc\":\"2025-01-02T03:04:06Z\",", false)]
    [InlineData("\"UpdatedUtc\":\"2025-01-02T03:04:05Z\",", false)]
    [InlineData("\"updatedUtc\":\"2025-01-02T03:04:05\",", false)]
    [InlineData("\"updatedUtc\":\"2025-01-02T03:04:05Z\",\"UpdatedUtc\":null,", false)]
    [InlineData("", false)]
    public async Task Paired_detail_requires_the_exact_observed_utc_version(string envelopeVersion, bool accepted)
    {
        var expected = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        string documentJson = System.Text.Json.JsonSerializer.Serialize("""{"Id":"fixture"}""");
        using var response = PairedDetail("{" + envelopeVersion + "\"id\":\"fixture\",\"documentJson\":" + documentJson + "}");
        int decoded = 0;
        int saved = 0;
        Assert.Equal(accepted, await DesktopChatWireHistory.TryPersistShareablePairedDetailAsync(response, "fixture", _ =>
        {
            decoded++;
            return new Conversation { Id = "fixture" };
        }, conversation =>
        {
            Assert.Equal(expected, conversation.UpdatedUtc);
            Assert.Equal(DateTimeKind.Utc, conversation.UpdatedUtc.Kind);
            saved++;
            return true;
        }, default, expected));
        Assert.Equal(accepted ? 1 : 0, decoded);
        Assert.Equal(accepted ? 1 : 0, saved);
    }

    [Fact]
    public void Paired_desktop_refuses_private_summary_before_requesting_its_document()
    {
        string sync = ReadSource("Services", "ConversationSyncClient.cs");
        int begin = sync.IndexOf("public async Task<int> PullNewerAsync(", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string pull = sync[begin..];
        InOrder(pull, "TryReadReviewedCoreIdentity() is not { } peer", "peer, \"/api/v1/conversations\"",
            "readResponse: DesktopChatWireHistory.ReadShareablePairedShelfAsync", "if (!OwnsPull()) return 0;",
            "foreach (ConversationSummary summary in summaries)", "if (!OwnsPull()) break;",
            "HistoryStore.CapturePairedImport(summary.Id, remoteUpdated)",
            "peer, \"/api/v1/conversations/\" + Uri.EscapeDataString(summary.Id)",
            "TryPersistShareablePairedDetailAsync(reply, summary.Id", "HistoryStore.DeserializeDocument,",
            "conversation => OwnsPull() && !token.IsCancellationRequested", "HistoryStore.TrySavePairedImport(conversation, local");
        string wire = ReadSource("Services", "DesktopChatWireHistory.cs");
        InOrder(wire[wire.IndexOf("ReadShareablePairedShelfAsync(", StringComparison.Ordinal)..],
            "foreach (JsonElement row in shelf.RootElement.EnumerateArray())", "ReadShareableSummary(row)",
            "ordinary.Add(summary)", "ordinary.Where(item => !duplicated.Contains(item.Id))");
        Assert.DoesNotContain("GetCurrentBootstrap", pull);
        Assert.DoesNotContain("EnsureRunning", pull);
        Assert.DoesNotContain("PushAsync(", pull);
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
        Assert.Contains("DesktopChatWireHistory.TryPersistShareablePairedDetailAsync(reply, summary.Id", sync);
        Assert.Contains("HistoryStore.TrySavePairedImport(conversation, local", sync);
        string wire = ReadSource("Services", "DesktopChatWireHistory.cs");
        Assert.Contains("!HasShareablePrivacyMarker(envelope, \"isIncognito\")", wire);
        Assert.Contains("HasShareablePrivacyMarker(inner, nameof(Conversation.IsIncognito))", wire);
        Assert.Contains("return save(conversation);", wire);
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
