using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryMotionCopyTests
{
    private static readonly string Digest = new('a', 64);

    [Theory]
    [InlineData("Copy motion from storyboard scene 1 to scene 2.")]
    [InlineData("Copia il movimento dalla scena 1 alla scena 2 dello storyboard")]
    [InlineData("/character story motion-copy 1 2")]
    public void An_exact_bilingual_or_slash_command_locally_addresses_two_distinct_scenes(string input)
    {
        var turn = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, turn.Action);
        Assert.Equal(new ChatCharacterReferencePolicy.StoryCommand("motion-copy", string.Empty, 1, 2),
            ChatCharacterReferencePolicy.ParseStoryCommand(turn.Prompt));
    }

    [Fact]
    public void Ambiguous_and_same_scene_copy_are_not_executed_as_local_motion_edits()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can you copy motion from storyboard scene 1 to scene 2?",
            RouteKind.ChatNormal, hasPin: true).Action);
        foreach (string command in new[] { "motion-copy 1 1", "motion-copy 1 2 anything", "motion-copy 1\t2", "motion-copy 1 99" })
            Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(command).Operation);
    }

    [Fact]
    public void New_destination_revision_keeps_original_title_and_still_but_not_old_narration_or_clip()
    {
        var (chat, pin) = Fixture();
        var before = Read(chat);
        var source = before.Scenes[0];
        var destination = before.Scenes[1];

        var narrationTarget = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 2)!;
        var narration = Add(chat, ChatCharacterReferencePolicy.StoryNarration, "old narration", before.ScopeId, destination.RevisionId);
        narration.Role = "assistant";
        narration.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), Digest, 48, 2, 16000, 1);
        Assert.Same(narration, ChatCharacterReferencePolicy.ActiveNarration(chat, narrationTarget));
        var videoRequest = Add(chat, ChatCharacterReferencePolicy.Video, "old clips", before.ScopeId, destination.RevisionId);
        videoRequest.Attachments.Add(pin);
        videoRequest.CharacterReferenceDigest = Digest;
        var clip = Add(chat, ChatCharacterReferencePolicy.VideoRender, "render", before.ScopeId, destination.RevisionId);
        clip.Role = "assistant";
        clip.MediaJobState = ChatMediaJobReconciler.Completed;
        clip.MediaJobId = Guid.NewGuid().ToString("N");
        clip.Attachments.Add(new ChatAttachment { FileName = "clip.mp4", MediaType = "video/mp4", MediaJobId = clip.MediaJobId });
        Assert.Equal(ChatMediaJobReconciler.Completed,
            ChatCharacterReferencePolicy.SceneClipState(chat, destination.RevisionId, pin, Digest, before.ScopeId));

        var result = Prepare(chat, before, pin, "motion-copy 1 2");
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, result.Admission);
        Assert.Equal("Target | Sunset | Gentle dolly left", result.Fields);
        var edit = Add(chat, ChatCharacterReferencePolicy.StoryEdit, result.Fields!, before.ScopeId, destination.Id);
        edit.CharacterReferenceDigest = Digest;
        edit.CharacterStoryStillParentRevisionId = destination.RevisionId;
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = Read(reopened);
        Assert.Equal(source, after.Scenes[0]);
        Assert.Equal((destination.Id, edit.MessageId, destination.Title, destination.Still, source.Motion),
            (after.Scenes[1].Id, after.Scenes[1].RevisionId, after.Scenes[1].Title, after.Scenes[1].Still, after.Scenes[1].Motion));
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(reopened, ChatCharacterReferencePolicy.MakeNarrationTarget(reopened, 2)!));
        Assert.Null(ChatCharacterReferencePolicy.SceneClipState(reopened, after.Scenes[1].RevisionId, pin, Digest, after.ScopeId));
        Assert.Contains(reopened.Messages, m => m.MessageId == narration.MessageId);
        Assert.Contains(reopened.Messages, m => m.MessageId == clip.MessageId);
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, (string?)null), Prepare(reopened, after, pin, "motion-copy 1 2"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_stale_revision_on_either_side_refuses(int index)
    {
        var (chat, pin) = Fixture();
        var before = Read(chat);
        Add(chat, ChatCharacterReferencePolicy.StoryEdit, "New | Noon | Pan", before.ScopeId, before.Scenes[index].Id);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard, Prepare(chat, before, pin, "motion-copy 1 2").Admission);
    }

    [Fact]
    public void Copy_refuses_wrong_activation_missing_destination_active_job_and_wrong_pin()
    {
        var (chat, pin) = Fixture();
        var board = Read(chat);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            Prepare(chat, board with { ReopenedById = Guid.NewGuid().ToString("N") }, pin, "motion-copy 1 2").Admission);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.MissingScene, Prepare(chat, board, pin, "motion-copy 1 3").Admission);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareMotionCopy(chat, board, ChatCharacterReferencePolicy.ParseStoryCommand("motion-copy 1 2"), pin, new string('b', 64), null).Admission);
        var active = Add(chat, ChatCharacterReferencePolicy.Render, "running", board.ScopeId, board.Scenes[1].RevisionId);
        active.Role = "assistant";
        active.IsStreaming = true;
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Busy, Prepare(chat, board, pin, "motion-copy 1 2").Admission);
    }

    [Theory]
    [InlineData("Copy still prompt from storyboard scene 1 to scene 2.")]
    [InlineData("Copia la descrizione dell’immagine dalla scena 1 alla scena 2 dello storyboard")]
    [InlineData("/character story still-copy 1 2")]
    public void Text_only_copy_revises_exact_destination_without_reusing_media(string input)
    {
        var (chat, pin) = Fixture();
        var before = Read(chat);
        var source = before.Scenes[0];
        var destination = before.Scenes[1];
        var turn = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, turn.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(turn.Prompt);
        Assert.Equal(new ChatCharacterReferencePolicy.StoryCommand("still-copy", string.Empty, 1, 2), command);
        var result = ChatCharacterReferencePolicy.PrepareStillCopy(chat, before, command, pin, Digest, null);
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, "Target | Dawn | Static"), result);
        var edit = Add(chat, ChatCharacterReferencePolicy.StoryEdit, result.Fields!, before.ScopeId, destination.Id);
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = Read(reopened);
        Assert.Equal(source, after.Scenes[0]);
        Assert.Equal((destination.Id, edit.MessageId, destination.Title, source.Still, destination.Motion),
            (after.Scenes[1].Id, after.Scenes[1].RevisionId, after.Scenes[1].Title, after.Scenes[1].Still, after.Scenes[1].Motion));
        var revisedMarker = Assert.Single(reopened.Messages, message => message.MessageId == edit.MessageId);
        Assert.Empty(revisedMarker.Attachments);
        Assert.Null(revisedMarker.CharacterStoryStillParentRevisionId);
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, (string?)null),
            ChatCharacterReferencePolicy.PrepareStillCopy(reopened, after, command, pin, Digest, null));
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareStillCopy(reopened, before, command, pin, Digest, null).Admission);
    }

    [Fact]
    public void Ambiguous_and_same_scene_still_copies_do_not_mutate()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can you copy still prompt from storyboard scene 1 to scene 2?",
            RouteKind.ChatNormal, hasPin: true).Action);
        foreach (string command in new[] { "still-copy 1 1", "still-copy 1 2 anything", "still-copy 1\t2", "still-copy 1 99" })
            Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(command).Operation);
    }

    private static (Conversation Chat, ChatAttachment Pin) Fixture()
    {
        var chat = new Conversation();
        var marker = Add(chat, ChatCharacterReferencePolicy.Pin, "pin");
        marker.CharacterReferenceDigest = Digest;
        var pin = new ChatAttachment { FileName = "reference.png", SizeBytes = 32 };
        marker.Attachments.Add(pin);
        string scope = Add(chat, ChatCharacterReferencePolicy.StoryStart, "Storyboard").MessageId!;
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Source | Dawn | Gentle dolly left", scope);
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Target | Sunset | Static", scope);
        return (chat, pin);
    }

    private static (ChatCharacterReferencePolicy.SceneDuplicateAdmission Admission, string? Fields) Prepare(
        Conversation chat, ChatCharacterReferencePolicy.Storyboard board, ChatAttachment pin, string command) =>
        ChatCharacterReferencePolicy.PrepareMotionCopy(chat, board, ChatCharacterReferencePolicy.ParseStoryCommand(command), pin, Digest, null);

    private static ChatCharacterReferencePolicy.Storyboard Read(Conversation chat) =>
        Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(chat));

    private static ChatMessage Add(Conversation chat, string action, string content, string? scope = null, string? scene = null)
    {
        var message = new ChatMessage { Role = "user", Content = content, MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = scene };
        chat.Messages.Add(message);
        return message;
    }
}
