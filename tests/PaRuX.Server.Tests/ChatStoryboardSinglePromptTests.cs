using System;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardSinglePromptTests
{
    [Theory]
    [InlineData("Change storyboard scene 2 motion: Track left", "edit-motion", "Track left")]
    [InlineData("Cambia immagine della scena 2 dello storyboard: Alba", "edit-still", "Alba")]
    [InlineData("Change storyboard scene 2 motion: pan | tilt", "invalid", "")]
    [InlineData("Change storyboard scene 99 still: Dawn", "invalid", "")]
    public void Normal_chat_accepts_only_bounded_single_field_commands(string input, string operation, string prompt)
    {
        var (action, command) = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, action);
        var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(command);
        Assert.Equal((operation, prompt, operation == "invalid" ? 0 : 2), (parsed.Operation, parsed.Text, parsed.Number));
    }

    [Fact]
    public void One_field_replays_in_the_same_scene_after_reopen_without_changing_its_neighbor()
    {
        var chat = NewBoard();
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var command = ChatCharacterReferencePolicy.ParseStoryCommand("edit-motion 2 Slow pan");
        var (admission, fields) = ChatCharacterReferencePolicy.PrepareScenePromptChange(chat, board, command, null, null, null);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, admission);
        Assert.Equal("Hill | Noon | Slow pan", fields);
        string revision = Append(chat, ChatCharacterReferencePolicy.StoryEdit, fields!, board.ScopeId, board.Scenes[1].Id);
        var reopened = System.Text.Json.JsonSerializer.Deserialize<Conversation>(System.Text.Json.JsonSerializer.Serialize(chat))!;
        var changed = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(board.Scenes[0], changed.Scenes[0]);
        Assert.Equal(board.Scenes[1] with { RevisionId = revision, Motion = "Slow pan" }, changed.Scenes[1]);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareScenePromptChange(reopened, board, command, null, null, null).Admission);
    }

    [Fact]
    public void Identical_prompt_is_not_written_and_missing_scene_does_not_fall_back()
    {
        var chat = NewBoard();
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var already = ChatCharacterReferencePolicy.ParseStoryCommand("edit-still 2 Noon");
        var missing = ChatCharacterReferencePolicy.ParseStoryCommand("edit-still 3 Noon");
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, (string?)null),
            ChatCharacterReferencePolicy.PrepareScenePromptChange(chat, board, already, null, null, null));
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.MissingScene,
            ChatCharacterReferencePolicy.PrepareScenePromptChange(chat, board, missing, null, null, null).Admission);
    }

    private static Conversation NewBoard()
    {
        var chat = new Conversation();
        Append(chat, ChatCharacterReferencePolicy.Pin, "Pin", digest: new string('a', 64));
        string scope = Append(chat, ChatCharacterReferencePolicy.StoryStart, "Local storyboard");
        Append(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Walk", scope);
        Append(chat, ChatCharacterReferencePolicy.StoryScene, "Hill | Noon | Run", scope);
        return chat;
    }

    private static string Append(Conversation chat, string action, string content, string? scope = null,
        string? scene = null, string? digest = null)
    {
        string id = Guid.NewGuid().ToString("N");
        chat.Messages.Add(new ChatMessage { Role = "user", Content = content, MessageId = id,
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = scene, CharacterReferenceDigest = digest });
        return id;
    }
}
