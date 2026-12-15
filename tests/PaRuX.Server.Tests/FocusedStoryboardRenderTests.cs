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
        int target = view.IndexOf("var targets = ChatCharacterReferencePolicy.StoryRenderTargets(board, focusedRevision)", StringComparison.Ordinal);
        int saved = view.IndexOf("HistoryStore.SaveStoryRenderResume(owner, selected", target, StringComparison.Ordinal);
        int loop = view.IndexOf("foreach (var (scene, number) in targets)", saved, StringComparison.Ordinal);
        int submit = view.IndexOf("storySceneId: scene.RevisionId, storyScopeId: board.ScopeId, storyCancellation: ct", loop, StringComparison.Ordinal);
        int verify = view.IndexOf("VerifyCoreClipAsync(board.ScopeId!, expected, ct)", submit, StringComparison.Ordinal);
        int cleanup = view.IndexOf("HistoryStore.ClearStoryRenderResume(owner, checkpoint.AttemptId)", verify, StringComparison.Ordinal);
        Assert.True(target >= 0 && target < saved && saved < loop && loop < submit && submit < verify && verify < cleanup);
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
