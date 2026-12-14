using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryPromptUndoTests
{
    private static readonly string Digest = new('a', 64);
    private static readonly string OtherId = new('b', 32);

    [Theory]
    [InlineData("Undo the last storyboard prompt edit.")]
    [InlineData("Annulla l’ultima modifica dei prompt dello storyboard")]
    [InlineData("/character story undo-prompt-edit")]
    public void Only_an_explicit_local_undo_is_a_story_command(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("undo-prompt-edit", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can I undo the last storyboard prompt edit?", RouteKind.ChatNormal, hasPin: true).Action);
    }

    [Theory]
    [InlineData("Compare the last storyboard prompt edit.")]
    [InlineData("Confronta l’ultima modifica dei prompt dello storyboard")]
    [InlineData("/character story compare-prompt-edit")]
    public void Exact_prompt_comparison_is_local_and_never_implicit(string input)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
            Assert.Equal(ChatCharacterReferencePolicy.ComparePromptEdit, ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        }
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can I compare the last storyboard prompt edit?", RouteKind.ChatNormal, hasPin: true).Action);
    }

    [Fact]
    public void Comparison_uses_saved_before_and_after_fields_without_showing_an_unchanged_still()
    {
        var (chat, _, _, edit) = Fixture();
        edit.Content = "Renamed | Dawn | Slow zoom";
        string serialized = JsonSerializer.Serialize(chat);
        var reopened = JsonSerializer.Deserialize<Conversation>(serialized)!;
        var board = Read(reopened);
        var actual = Assert.IsType<ChatCharacterReferencePolicy.StoryPromptComparison>(
            ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(reopened, board));
        Assert.Equal(1, actual.Number);
        Assert.Equal("Renamed", actual.Title);
        Assert.Collection(actual.Changes,
            title => Assert.Equal((ChatCharacterReferencePolicy.StoryPromptField.Title, "First", "Renamed"), (title.Field, title.Before, title.After)),
            motion => Assert.Equal((ChatCharacterReferencePolicy.StoryPromptField.Motion, "Run", "Slow zoom"), (motion.Field, motion.Before, motion.After)));
        Assert.Equal(serialized, JsonSerializer.Serialize(reopened));
    }

    [Fact]
    public void Legacy_wrong_owner_and_retired_projection_never_supply_an_older_edit()
    {
        var (chat, _, _, edit) = Fixture();
        var originalScope = edit.CharacterStoryScopeId;
        edit.CharacterStoryScopeId = null;
        Assert.Null(ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(chat, Read(chat)));
        edit.CharacterStoryScopeId = originalScope;
        var reviewed = Read(chat);
        Assert.NotNull(ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(chat, reviewed));
        edit.CharacterReferenceOwnerId = OtherId;
        Assert.Null(ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(chat, reviewed));
        edit.CharacterReferenceOwnerId = chat.Id;
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "Third | Night | Track");
        Assert.Null(ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(chat, reviewed));
        Assert.Null(ChatCharacterReferencePolicy.CompareCurrentStoryPromptEdit(chat, Read(chat)));
    }

    [Fact]
    public void Undo_restores_prior_text_under_a_new_revision_and_never_reuses_still_lineage()
    {
        var (chat, start, first, edit) = Fixture();
        var before = Read(chat);
        Assert.Equal(first.MessageId, before.Scenes[0].StillLineage);
        Assert.Equal(edit.MessageId, before.UndoPromptEdit!.Edited.RevisionId);
        var marker = Undo(chat, start, first, edit);
        chat.Messages.Add(marker);
        chat.Messages.Add(marker);
        var reloaded = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = Read(reloaded);
        var restored = after.Scenes[0];
        Assert.Equal(first.MessageId, restored.Id);
        Assert.Equal(marker.MessageId, restored.RevisionId);
        Assert.NotEqual(edit.MessageId, restored.RevisionId);
        Assert.Equal(("First", "Dawn", "Run"), (restored.Title, restored.Still, restored.Motion));
        Assert.Null(restored.StillLineage);
        Assert.Null(restored.StillAnchor);
        Assert.Null(after.UndoPromptEdit);
        Assert.Equal(before.Scenes[1], after.Scenes[1]);
        Assert.Equal("Zoom", edit.Content.Split('|')[^1].Trim());
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(marker));
        Assert.True(ChatCharacterReferencePolicy.IsStoryTurn(marker));
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("activation")]
    [InlineData("owner")]
    [InlineData("pin")]
    [InlineData("edit")]
    [InlineData("scene")]
    [InlineData("content")]
    public void Undo_does_not_follow_a_foreign_or_stale_marker(string field)
    {
        var (chat, start, first, edit) = Fixture();
        var marker = Undo(chat, start, first, edit);
        switch (field)
        {
            case "scope": marker.CharacterStoryScopeId = OtherId; break;
            case "activation": marker.CharacterStoryLifecycleParentId = OtherId; break;
            case "owner": marker.CharacterReferenceOwnerId = OtherId; break;
            case "pin": marker.CharacterReferenceDigest = new string('b', 64); break;
            case "edit": marker.CharacterStoryPromptEditId = OtherId; break;
            case "scene": marker.CharacterStorySceneId = OtherId; break;
            case "content": marker.Content = "stale"; break;
        }
        chat.Messages.Add(marker);
        Assert.Equal(edit.MessageId, Read(chat).Scenes[0].RevisionId);
    }

    [Fact]
    public void A_subsequent_board_change_retires_the_previous_undo()
    {
        var (chat, start, first, edit) = Fixture();
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "Third | Night | Track");
        chat.Messages.Add(Undo(chat, start, first, edit));
        Assert.Equal(edit.MessageId, Read(chat).Scenes[0].RevisionId);
        Assert.Null(Read(chat).UndoPromptEdit);
    }

    [Fact]
    public void Close_and_reopen_cannot_reinstate_the_previous_activation_undo()
    {
        var (chat, start, first, edit) = Fixture();
        var close = Record(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        var reopen = Record(chat, ChatCharacterReferencePolicy.StoryReopen, "reopen");
        reopen.CharacterStoryScopeId = start.MessageId;
        reopen.CharacterStoryLifecycleParentId = close.MessageId;
        reopen.CharacterReferenceDigest = Digest;
        var stale = Undo(chat, start, first, edit);
        stale.CharacterStoryLifecycleParentId = reopen.MessageId;
        chat.Messages.Add(stale);
        Assert.Equal(reopen.MessageId, Read(chat).ReopenedById);
        Assert.Equal(edit.MessageId, Read(chat).Scenes[0].RevisionId);
        Assert.Null(Read(chat).UndoPromptEdit);
    }

    [Fact]
    public void Only_the_current_idle_active_board_can_prepare_the_exact_edit()
    {
        var (chat, _, _, edit) = Fixture();
        var before = Read(chat);
        var prepared = ChatCharacterReferencePolicy.PrepareScenePromptUndo(chat, before, null, Digest, null);
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed, prepared.Admission);
        Assert.Equal(edit.MessageId, prepared.Edit!.Edited.RevisionId);
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareScenePromptUndo(chat, before, null, new string('b', 64), null).Admission);
        var active = Record(chat, ChatCharacterReferencePolicy.Render, "running");
        active.Role = "assistant";
        active.IsStreaming = true;
        active.CharacterStorySceneId = edit.MessageId;
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy,
            ChatCharacterReferencePolicy.PrepareScenePromptUndo(chat, before, null, Digest, null).Admission);
        chat.Messages.Remove(active);
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "Other | Night | Tilt");
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareScenePromptUndo(chat, before, null, Digest, null).Admission);
    }

    [Fact]
    public void The_exact_saved_render_selection_keeps_priority_over_undo()
    {
        var (chat, _, _, _) = Fixture();
        var directory = Directory.CreateTempSubdirectory("parux-undo-fixture-");
        try
        {
            byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
            string path = Path.Combine(directory.FullName, "reference.png");
            File.WriteAllBytes(path, bytes);
            var pin = new ChatAttachment { LocalPath = path, FileName = "reference.png", MediaType = "image/png", SizeBytes = bytes.Length };
            chat.Messages[0].Attachments.Add(pin);
            var board = Read(chat);
            var ticket = Assert.IsType<StoryRenderResumeTicket>(
                ChatCharacterReferencePolicy.SelectStoryRenderResume(chat, board, pin, Digest, 1, nextOnly: true, 1024));
            Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume,
                ChatCharacterReferencePolicy.PrepareScenePromptUndo(chat, board, pin, Digest, ticket).Admission);
            Assert.NotNull(Read(chat).UndoPromptEdit);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static (Conversation Chat, ChatMessage Start, ChatMessage First, ChatMessage Edit) Fixture()
    {
        var chat = new Conversation();
        var pin = Record(chat, ChatCharacterReferencePolicy.Pin, "pin");
        pin.CharacterReferenceDigest = Digest;
        var start = Record(chat, ChatCharacterReferencePolicy.StoryStart, "Storyboard");
        var first = Record(chat, ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Run");
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Noon | Walk");
        var edit = Record(chat, ChatCharacterReferencePolicy.StoryEdit, "Edited | Dawn | Zoom");
        edit.CharacterStorySceneId = first.MessageId;
        edit.CharacterStoryScopeId = start.MessageId;
        edit.CharacterReferenceDigest = Digest;
        edit.CharacterStoryStillParentRevisionId = first.MessageId;
        return (chat, start, first, edit);
    }

    private static ChatCharacterReferencePolicy.Storyboard Read(Conversation chat) =>
        Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(chat));

    private static ChatMessage Undo(Conversation chat, ChatMessage start, ChatMessage first, ChatMessage edit) => new()
    {
        Role = "user", Content = "undo-prompt-edit", MessageId = Guid.NewGuid().ToString("N"),
        CharacterReferenceAction = ChatCharacterReferencePolicy.StoryUndoPromptEdit,
        CharacterReferenceOwnerId = chat.Id, CharacterReferenceDigest = Digest,
        CharacterStoryScopeId = start.MessageId, CharacterStoryLifecycleParentId = start.MessageId,
        CharacterStorySceneId = first.MessageId, CharacterStoryPromptEditId = edit.MessageId
    };

    private static ChatMessage Record(Conversation chat, string action, string text)
    {
        var marker = new ChatMessage
        {
            Role = "user", Content = text, MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceAction = action, CharacterReferenceOwnerId = chat.Id
        };
        chat.Messages.Add(marker);
        return marker;
    }
}
