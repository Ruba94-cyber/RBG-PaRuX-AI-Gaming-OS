using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class FocusedStoryboardRenderTests
{
    private const int Limit = 1024;
    private static readonly string Digest = new('a', 64);

    [Theory]
    [InlineData("Render only storyboard scene 2.", "render-scene", 2)]
    [InlineData("Genera solo la scena 2 dello storyboard.", "render-scene", 2)]
    [InlineData("/character story render-scene 2", "render-scene", 2)]
    [InlineData("Render only storyboard scene 2 and scene 3.", "invalid", 0)]
    [InlineData("Render only storyboard scene 02", "invalid", 0)]
    [InlineData("Render only storyboard scene 13", "invalid", 0)]
    [InlineData("Render only storyboard scene 2\nextra", "invalid", 0)]
    [InlineData("Genera solo la scena 2 dello storyboard e pubblicala", "invalid", 0)]
    [InlineData("Render only storyboard scene 2?", null, 0)]
    [InlineData("Can you render only storyboard scene 2?", null, 0)]
    [InlineData("Explain how to render only storyboard scene 2", null, 0)]
    public void Exact_EN_and_IT_selection_never_turns_into_a_batch_or_model_fallback(string text, string? expected, int number)
    {
        var route = Parse(text, RouteKind.ChatNormal);
        Assert.Equal(expected is null ? null : Story, route.Action);
        if (expected is not null)
        {
            var command = ParseStoryCommand(route.Prompt);
            Assert.Equal((expected, number), (command.Operation, command.Number));
        }
    }

    [Theory]
    [InlineData("Render only storyboard scene named \"Caffè\".", "Caffè")]
    [InlineData("Genera solo la scena dello storyboard intitolata «Caffè».", "Caffè")]
    [InlineData("/character story render-named-scene “Caffè”", "Caffè")]
    [InlineData("Render only storyboard scene named \"Caffè\" then export", null)]
    [InlineData("Render only storyboard scene named Caffè", null)]
    [InlineData("Render only storyboard scene named “Caffè»", null)]
    [InlineData("Render only storyboard scene named \"Caffè\nNuovo\"", null)]
    public void Named_selection_is_an_exact_quoted_local_command(string prompt, string? expected)
    {
        var route = Parse(prompt, RouteKind.ChatNormal);
        Assert.Equal(Story, route.Action);
        var command = ParseStoryCommand(route.Prompt);
        Assert.Equal(expected is null ? "invalid" : "render-named-scene", command.Operation);
        Assert.Equal(expected, command.TargetTitle);
        Assert.Equal(0, command.Number);
    }

    [Theory]
    [InlineData("Render only storyboard scene named \"Caffè\"?")]
    [InlineData("Explain how to render only storyboard scene named \"Caffè\".")]
    [InlineData("Genera solo la scena dello storyboard intitolata «Caffè»?")]
    public void Discussion_and_questions_are_not_commands(string prompt) =>
        Assert.Null(Parse(prompt, RouteKind.ChatNormal).Action);

    [Fact]
    public void Named_selection_uses_only_a_unique_canonical_title_in_the_current_order()
    {
        var (_, _, board) = MakeBoard();
        Scene second = board.Scenes[1] with { Title = "Caffè" };
        board = board with { Scenes = [second, board.Scenes[0], board.Scenes[2]] };
        Assert.Equal([1], NamedSceneOrdinals(board, "CAFFE\u0300"));
        Assert.Equal((second, 1), Assert.Single(StoryRenderTargets(board, second.RevisionId)));
        var ambiguous = board with { Scenes = [second, board.Scenes[1] with { Title = "Caffe\u0300" }, board.Scenes[2]] };
        Assert.Equal([1, 2], NamedSceneOrdinals(ambiguous, "Caffè"));
        Assert.Empty(NamedSceneOrdinals(board, "Caffe"));
    }

    [Fact]
    public void Focused_ticket_never_queues_an_earlier_missing_or_unconfirmed_scene()
    {
        var (chat, pin, board) = MakeBoard();
        string first = board.Scenes[0].RevisionId, second = board.Scenes[1].RevisionId;
        chat.Messages.Add(Row(chat, Edit, "An earlier still was attempted", board.ScopeId, first));
        Assert.Equal(SceneRenderStage.Ambiguous, NextSceneRenderStage(chat, board, board.Scenes[0], Limit));
        Assert.Null(SelectStoryRenderResume(chat, board, pin, Digest, 1, nextOnly: true, Limit));
        string original = JsonSerializer.Serialize(chat);
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, Digest, second, Limit));
        Assert.Equal([second], ticket.AllowedRevisions);
        Assert.True(TryGetStoryRenderResumeFocus(chat, board, pin, Digest, ticket, out var chosen));
        Assert.Equal(second, chosen);
        Assert.Equal((board.Scenes[1], 2), Assert.Single(StoryRenderTargets(board, chosen)));
        Assert.Equal(original, JsonSerializer.Serialize(chat));
        Assert.Null(SelectFocusedStoryRenderResume(chat, board, pin, Digest, first, Limit));
    }

    [Fact]
    public void Reopened_focus_accepts_exact_private_checkpoint_record_but_not_another_revision_pin_or_mode()
    {
        var (chat, pin, board) = MakeBoard();
        string first = board.Scenes[0].RevisionId, third = board.Scenes[2].RevisionId;
        var focused = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, Digest, third, Limit));
        var legacy = Assert.IsType<StoryRenderResumeTicket>(SelectStoryRenderResume(chat, board, pin, Digest, 1, true, Limit));
        Assert.NotEqual(legacy.BoardSha256, focused.BoardSha256);
        var restored = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var restoredBoard = ReadStoryboard(restored)!;
        Assert.True(TryGetStoryRenderResumeFocus(restored, restoredBoard, pin, Digest, focused, out var target));
        Assert.Equal(third, target);
        Assert.True(TryGetStoryRenderResumeFocus(restored, restoredBoard, pin, Digest, legacy, out var unset));
        Assert.Null(unset);
        Assert.False(TryGetStoryRenderResumeFocus(restored, restoredBoard, pin, Digest, focused with { NextOnly = false }, out _));
        Assert.False(TryGetStoryRenderResumeFocus(restored, restoredBoard, pin, Digest, focused with { AllowedRevisions = [first] }, out _));
        Assert.False(TryGetStoryRenderResumeFocus(restored, restoredBoard, pin, new string('b', 64), focused, out _));
        Assert.False(TryGetStoryRenderResumeFocus(ConversationBranching.Duplicate(chat), board, pin, Digest, focused, out _));
        restored.Messages[0].MessageId = Guid.NewGuid().ToString("N");
        Assert.False(TryGetStoryRenderResumeFocus(restored, restoredBoard, pin, Digest, focused, out _));
        restored.IsIncognito = true;
        Assert.Null(SelectFocusedStoryRenderResume(restored, restoredBoard, pin, Digest, third, Limit));
    }

    [Fact]
    public void Retargeting_by_reordered_number_is_refused_even_when_both_revisions_survive()
    {
        var (chat, pin, board) = MakeBoard();
        string second = board.Scenes[1].RevisionId;
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, Digest, second, Limit));
        chat.Messages.Add(Row(chat, StoryMove, "1", board.ScopeId, board.Scenes[1].Id));
        var moved = ReadStoryboard(chat)!;
        Assert.Equal(second, moved.Scenes[0].RevisionId);
        Assert.False(TryGetStoryRenderResumeFocus(chat, moved, pin, Digest, ticket, out _));
        Assert.Empty(StoryRenderTargets(moved, Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void Existing_sqlite_archive_roundtrips_focus_and_only_exact_attempt_can_clear_it()
    {
        var (chat, pin, board) = MakeBoard();
        string second = board.Scenes[1].RevisionId;
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, Digest, second, Limit));
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        using var seed = connection.CreateCommand();
        seed.CommandText = "CREATE TABLE conversations(id TEXT PRIMARY KEY); INSERT INTO conversations VALUES ($id);";
        seed.Parameters.AddWithValue("$id", chat.Id);
        seed.ExecuteNonQuery();
        LocalStoryboardRenderArchive.EnsureSchema(connection);
        Assert.True(LocalStoryboardRenderArchive.Save(connection, chat.Id, ticket));
        var stale = ticket with { AttemptId = Guid.NewGuid().ToString("N") };
        Assert.False(LocalStoryboardRenderArchive.Save(connection, chat.Id, stale));
        Assert.False(LocalStoryboardRenderArchive.RemoveExact(connection, chat.Id, stale.AttemptId));
        var stored = Assert.IsType<StoryRenderResumeTicket>(LocalStoryboardRenderArchive.Read(connection, chat.Id));
        Assert.Equal(ticket.AttemptId, stored.AttemptId);
        Assert.True(TryGetStoryRenderResumeFocus(chat, board, pin, Digest, stored, out var target));
        Assert.Equal((board.Scenes[1], 2), Assert.Single(StoryRenderTargets(board, target)));
        Assert.True(LocalStoryboardRenderArchive.RemoveExact(connection, chat.Id, ticket.AttemptId));
        Assert.Null(LocalStoryboardRenderArchive.Read(connection, chat.Id));
    }

    [Fact]
    public void Dispatch_iterates_only_selected_revision_after_saving_and_keeps_existing_receipt_check()
    {
        const string file = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        Assert.Contains("RenderCharacterStoryAsync(board, 1, nextOnly: true, focusedRevision: scene.RevisionId)", view);
        Assert.Contains("Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)", view);
        Assert.Contains("TryGetStoryRenderResumeFocus(owner, board, pin, pinDigest!, resume, out focusedRevision)", view);
        int dispatch = view.IndexOf("if (command.Operation is ChatCharacterReferencePolicy.RenderSelectedScene or ChatCharacterReferencePolicy.RenderNamedScene)", StringComparison.Ordinal);
        Assert.True(dispatch >= 0, "Numbered and named selection must share the focused handler.");
        int endDispatch = view.IndexOf("if (command.Operation is \"render\"", dispatch, StringComparison.Ordinal);
        string focused = view[dispatch..endDispatch];
        Assert.Contains("boardVisit != ConversationRevision", focused);
        Assert.Contains("ChatCharacterReferencePolicy.NamedSceneOrdinals(board, title)", focused);
        Assert.Contains("if (matches.Length > 1)", focused);
        Assert.Contains("if (matches is [int exact]) number = exact;", focused);
        Assert.Contains("ChatCharacterReferencePolicy.NumberedScene(board, number)", focused);
        int target = view.IndexOf("var targets = ChatCharacterReferencePolicy.StoryRenderTargets(board, focusedRevision)", StringComparison.Ordinal);
        int saved = view.IndexOf("HistoryStore.SaveStoryRenderResume(owner, selected", target, StringComparison.Ordinal);
        int loop = view.IndexOf("foreach (var (scene, number) in targets)", saved, StringComparison.Ordinal);
        int submit = view.IndexOf("storySceneId: scene.RevisionId, storyScopeId: board.ScopeId, storyCancellation: ct", loop, StringComparison.Ordinal);
        int verify = view.IndexOf("VerifyCoreClipAsync(board.ScopeId!, expected, ct)", submit, StringComparison.Ordinal);
        int cleanup = view.IndexOf("HistoryStore.ClearCompletedStoryRenderResume(owner, checkpoint, CheckScope)", verify, StringComparison.Ordinal);
        Assert.True(target >= 0 && target < saved && saved < loop && loop < submit && submit < verify && verify < cleanup);
    }

    [Fact]
    public void Progress_exposes_only_the_exact_focused_ordinal_and_saved_stage_not_pin_or_receipt_details()
    {
        var (chat, pin, board) = MakeBoard();
        string second = board.Scenes[1].RevisionId;
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, Digest, second, Limit));
        string original = JsonSerializer.Serialize(chat);
        var saved = JsonSerializer.Deserialize<Conversation>(original)!;
        var progress = Assert.IsType<StoryboardProgress>(ReadSavedStoryboardProgress(chat, saved, board, Limit, ticket));
        Assert.True(progress.HasSavedSelection);
        Assert.Equal(new FocusedStoryboardProgress(2, SceneRenderStage.Image), progress.FocusedResume);
        Assert.Equal([1, 2, 3], progress.NeedsStill);
        string report = JsonSerializer.Serialize(progress);
        Assert.DoesNotContain(ticket.AttemptId, report);
        Assert.DoesNotContain(second, report);
        Assert.DoesNotContain(pin.LocalPath, report);
        Assert.Equal(original, JsonSerializer.Serialize(chat));

        var earlier = Assert.IsType<StoryRenderResumeTicket>(SelectStoryRenderResume(chat, board, pin, Digest, 1, true, Limit));
        var sequential = Assert.IsType<StoryboardProgress>(ReadSavedStoryboardProgress(chat, saved, board, Limit, earlier));
        Assert.True(sequential.HasSavedSelection);
        Assert.Null(sequential.FocusedResume);
        var stale = ticket with { AllowedRevisions = [board.Scenes[0].RevisionId] };
        var refused = Assert.IsType<StoryboardProgress>(ReadSavedStoryboardProgress(chat, saved, board, Limit, stale));
        Assert.False(refused.HasSavedSelection);
        Assert.Null(refused.FocusedResume);
    }

    [Fact]
    public void Focused_progress_reports_an_unconfirmed_attempt_as_review_not_ready_to_resume()
    {
        var (chat, pin, board) = MakeBoard();
        string second = board.Scenes[1].RevisionId;
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, Digest, second, Limit));
        chat.Messages.Add(Row(chat, Edit, "Earlier image request without a recorded outcome", board.ScopeId, second));
        var saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var projected = Assert.IsType<StoryboardProgress>(ReadSavedStoryboardProgress(chat, saved, board, Limit, ticket));
        Assert.Equal(new FocusedStoryboardProgress(2, SceneRenderStage.Ambiguous), projected.FocusedResume);
        Assert.Equal([2], projected.ReviewAttempt);
        saved.Messages.RemoveAt(saved.Messages.Count - 1);
        Assert.Null(ReadSavedStoryboardProgress(chat, saved, board, Limit, ticket));
    }

    [Fact]
    public void Receipt_reread_requires_exact_semantics_and_order_not_same_array_instance()
    {
        var (chat, pin, board) = MakeBoard();
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectStoryRenderResume(chat, board, pin, Digest, 2, false, Limit));
        Assert.True(SameSavedStoryRenderSelection(ticket, ticket with { AllowedRevisions = ticket.AllowedRevisions.ToArray() }));
        Assert.False(SameSavedStoryRenderSelection(ticket, null));
        Assert.False(SameSavedStoryRenderSelection(ticket, ticket with { AllowedRevisions = ticket.AllowedRevisions.Reverse().ToArray() }));
        Assert.False(SameSavedStoryRenderSelection(ticket, ticket with { AttemptId = Guid.NewGuid().ToString("N") }));
        Assert.False(SameSavedStoryRenderSelection(ticket, ticket with { BoardSha256 = new string('b', 64) }));
        Assert.False(SameSavedStoryRenderSelection(ticket, ticket with { NextOnly = true }));
    }

    [Fact]
    public void Ordinary_progress_uses_only_exact_focused_receipt_and_never_starts_media_work()
    {
        const string file = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        int start = view.IndexOf("if (command.Operation == ChatCharacterReferencePolicy.ShowStoryboardProgress)", StringComparison.Ordinal);
        int stop = view.IndexOf("if (command.Operation == ChatCharacterReferencePolicy.ComparePromptEdit)", start, StringComparison.Ordinal);
        string block = view[start..stop];
        Assert.Contains("SameSavedStoryRenderSelection(resume, HistoryStore.ReadStoryRenderResume(boardOwner, readOnly: true))", block);
        Assert.Contains("with { HasSavedSelection = false, FocusedResume = null }", block);
        Assert.Contains("Saved render: only scene {focus.Number}.", block);
        Assert.Contains("focus.Next == ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous", block);
        Assert.Contains("persist: false", block);
        Assert.DoesNotContain("await ", block);
        Assert.DoesNotContain("RenderCharacterStoryAsync", block);
        Assert.DoesNotContain("HistoryStore.Save", block);
    }

    [Theory]
    [InlineData("Discard the saved storyboard render for scene 2.", "discard-focused-render", 2)]
    [InlineData("Scarta la generazione salvata per la scena 2 dello storyboard.", "discard-focused-render", 2)]
    [InlineData("Scarta la generazione salvata per la scena dello storyboard", "invalid", 0)]
    [InlineData("Discard the saved storyboard render for scene 02", "invalid", 0)]
    [InlineData("Discard the saved storyboard render for scene 2 and render 3", "invalid", 0)]
    [InlineData("Discard the saved storyboard render for scene 2?", null, 0)]
    [InlineData("Discard the saved storyboard render", "discard-resume", 0)]
    public void Discard_has_an_exact_focused_command_but_does_not_change_the_generic_discard(string text, string? operation, int scene)
    {
        var route = Parse(text, RouteKind.ChatNormal);
        Assert.Equal(operation is null ? null : Story, route.Action);
        if (operation is not null)
        {
            var command = ParseStoryCommand(route.Prompt);
            Assert.Equal((operation, scene), (command.Operation, command.Number));
        }
    }

    [Fact]
    public void Scene_discard_never_applies_a_stale_another_scene_batch_or_legacy_next_receipt()
    {
        var (owner, pin, board) = MakeBoard();
        var exact = SelectFocusedStoryRenderResume(owner, board, pin, Digest, board.Scenes[1].RevisionId, Limit)!;
        var durable = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        Assert.True(CanDiscardFocusedStoryRender(owner, durable, board, 2, Limit, exact));
        Assert.False(CanDiscardFocusedStoryRender(owner, durable, board, 1, Limit, exact));
        Assert.False(CanDiscardFocusedStoryRender(owner, durable, board, 2, Limit, SelectStoryRenderResume(owner, board, pin, Digest, 3, false, Limit)!));
        Assert.False(CanDiscardFocusedStoryRender(owner, durable, board, 1, Limit, SelectStoryRenderResume(owner, board, pin, Digest, 1, true, Limit)!));
        Assert.False(CanDiscardFocusedStoryRender(owner, durable, board, 2, Limit, exact with { AllowedRevisions = [board.Scenes[0].RevisionId] }));
        durable.Messages.Add(Row(durable, StoryMove, "1", board.ScopeId, board.Scenes[1].Id));
        Assert.False(CanDiscardFocusedStoryRender(owner, durable, board, 2, Limit, exact));
        owner.IsIncognito = true;
        Assert.False(CanDiscardFocusedStoryRender(owner, durable, board, 2, Limit, exact));
    }

    [Fact]
    public void Focused_delete_keeps_same_attempt_with_different_receipt_and_never_deletes_the_chat()
    {
        var (chat, pin, board) = MakeBoard();
        var focused = SelectFocusedStoryRenderResume(chat, board, pin, Digest, board.Scenes[1].RevisionId, Limit)!;
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        using var seed = connection.CreateCommand();
        seed.CommandText = "CREATE TABLE conversations(id TEXT PRIMARY KEY); INSERT INTO conversations VALUES ($id);";
        seed.Parameters.AddWithValue("$id", chat.Id);
        seed.ExecuteNonQuery();
        LocalStoryboardRenderArchive.EnsureSchema(connection);
        Assert.True(LocalStoryboardRenderArchive.Save(connection, chat.Id, focused));
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            Assert.False(LocalStoryboardRenderArchive.RemoveReviewedFocus(connection, transaction, chat.Id, focused with { BoardSha256 = new string('b', 64) }));
            Assert.False(LocalStoryboardRenderArchive.RemoveReviewedFocus(connection, transaction, chat.Id, focused with { AllowedRevisions = [board.Scenes[0].RevisionId] }));
            Assert.True(SameSavedStoryRenderSelection(focused, LocalStoryboardRenderArchive.Read(connection, chat.Id, transaction)));
            Assert.True(LocalStoryboardRenderArchive.RemoveReviewedFocus(connection, transaction, chat.Id, focused));
            transaction.Rollback();
        }
        Assert.True(SameSavedStoryRenderSelection(focused, LocalStoryboardRenderArchive.Read(connection, chat.Id)));
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            Assert.True(LocalStoryboardRenderArchive.RemoveReviewedFocus(connection, transaction, chat.Id, focused));
            transaction.Commit();
        }
        Assert.Null(LocalStoryboardRenderArchive.Read(connection, chat.Id));
        seed.CommandText = "SELECT count(*) FROM conversations WHERE id=$id;";
        Assert.Equal(1L, seed.ExecuteScalar());
    }

    [Fact]
    public void Focused_discard_intersects_same_durable_board_receipt_and_active_visit_before_commit()
    {
        const string folder = "src/PaRuX.App/Services";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, folder, "HistoryStore.cs"))) root = root.Parent;
        Assert.NotNull(root);
        string history = File.ReadAllText(Path.Combine(root.FullName, folder, "HistoryStore.cs"));
        string method = history.Split("internal static bool ClearReviewedFocusedStoryRender")[1].Split("public static void Delete")[0];
        Assert.Contains("BeginTransaction(deferred: false)", method);
        Assert.Contains("ReadNamedStoryboardCheckpoint(connection, owner.Id, transaction)", method);
        Assert.Contains("!ownsVisit()) return false;\n                    transaction.Commit()", method);
        Assert.DoesNotContain("SaveCore(", method);
        string session = File.ReadAllText(Path.Combine(root.FullName, folder, "ChatSession.cs"));
        string handler = session.Split("private void DiscardReviewedFocusedStoryboardRender")[1].Split("private void RecordStoryNotice")[0];
        Assert.Contains("ReadStoryRenderResume(owner, readOnly: true)", handler);
        Assert.Contains("persist: false", handler);
        Assert.DoesNotContain("ClearStoryRenderResume(", handler);
        Assert.DoesNotContain("RenderCharacterStoryAsync", handler);
    }

    private static (Conversation Chat, ChatAttachment Pin, Storyboard Board) MakeBoard()
    {
        var chat = new Conversation();
        var pin = new ChatAttachment { LocalPath = "local-synthetic-pin.png", FileName = "local-synthetic-pin.png", MediaType = "image/png", SizeBytes = 32 };
        var reference = Row(chat, Pin, "Pin");
        reference.CharacterReferenceDigest = Digest;
        reference.Attachments.Add(pin);
        chat.Messages.Add(reference);
        var start = Row(chat, StoryStart, "Lighthouse");
        chat.Messages.Add(start);
        chat.Messages.Add(Row(chat, StoryScene, "Pier | Blue scarf at dawn | Walk", start.MessageId));
        chat.Messages.Add(Row(chat, StoryScene, "Boat | Blue scarf at noon | Row", start.MessageId));
        chat.Messages.Add(Row(chat, StoryScene, "Rescue | Blue scarf at dusk | Wave", start.MessageId));
        return (chat, pin, ReadStoryboard(chat)!);
    }

    private static ChatMessage Row(Conversation chat, string action, string content, string? scope = null, string? scene = null) =>
        new() { Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = content,
            CharacterReferenceAction = action, CharacterReferenceOwnerId = chat.Id, CharacterStoryScopeId = scope, CharacterStorySceneId = scene };
}
