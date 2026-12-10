using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryInsertionTests
{
    private const string Fields = "Bridge | Night | Tracking";
    private static readonly string Digest = new('A', 64);

    [Theory]
    [InlineData("Insert before storyboard scene 2: Bridge | Night | Tracking")]
    [InlineData("Inserisci prima della scena 2 dello storyboard: Bridge | Night | Tracking")]
    [InlineData("/character story insert 2 Bridge | Night | Tracking")]
    public void Exact_insert_is_local_and_numbered(string phrase)
    {
        var route = ChatCharacterReferencePolicy.Parse(phrase, RouteKind.ChatNormal);
        Assert.Equal("story", route.Action);
        Assert.Equal(new ChatCharacterReferencePolicy.StoryCommand("insert", Fields, 2),
            ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt));
    }

    [Fact]
    public void Malformed_and_conversational_phrases_do_not_insert()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can I insert before storyboard scene 2?", RouteKind.ChatNormal).Action);
        var route = ChatCharacterReferencePolicy.Parse("Insert before storyboard scene 2: missing fields", RouteKind.ChatNormal);
        Assert.Equal("story", route.Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("insert 0 " + Fields).Operation);
    }

    [Fact]
    public void Insertion_preserves_existing_scenes_and_cannot_replay_after_reload()
    {
        var (chat, start, before) = Fixture();
        var inserted = Insert(chat, start, before);
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(inserted));
        Assert.True(ChatCharacterReferencePolicy.IsStoryTurn(inserted));
        chat.Messages.Add(inserted);
        chat.Messages.Add(inserted);
        var clone = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = Read(clone);
        Assert.Equal(new[] { "First", "Bridge", "Second" }, after.Scenes.Select(x => x.Title));
        Assert.Equal(before.Scenes, new[] { after.Scenes[0], after.Scenes[2] });
        Assert.Equal(inserted.MessageId, after.Scenes[1].RevisionId);
    }

    [Theory]
    [InlineData("position")]
    [InlineData("scene")]
    [InlineData("revision")]
    [InlineData("scope")]
    [InlineData("activation")]
    [InlineData("owner")]
    [InlineData("pin")]
    public void Changed_target_cannot_accept_the_insert(string part)
    {
        var (chat, start, before) = Fixture();
        var marker = Insert(chat, start, before);
        switch (part)
        {
            case "position": marker.CharacterStoryInsertion = marker.CharacterStoryInsertion! with { Position = 1 }; break;
            case "scene": marker.CharacterStorySceneId = OtherId; break;
            case "revision": marker.CharacterStoryInsertion = marker.CharacterStoryInsertion! with { AnchorRevision = OtherId }; break;
            case "scope": marker.CharacterStoryScopeId = OtherId; break;
            case "activation": marker.CharacterStoryLifecycleParentId = OtherId; break;
            case "owner": marker.CharacterReferenceOwnerId = OtherId; break;
            case "pin": marker.CharacterReferenceDigest = new string('b', 64); break;
        }
        chat.Messages.Add(marker);
        Assert.Equal(before.Scenes, Read(chat).Scenes);
    }

    [Fact]
    public void Prior_activation_insert_is_refused_after_the_same_story_reopens()
    {
        var (chat, start, before) = Fixture();
        var close = Record(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        var reopen = Record(chat, ChatCharacterReferencePolicy.StoryReopen, "reopen");
        reopen.CharacterStoryScopeId = start.MessageId;
        reopen.CharacterStoryLifecycleParentId = close.MessageId;
        reopen.CharacterReferenceDigest = Digest;
        Assert.Equal(reopen.MessageId, Read(chat).ReopenedById);
        chat.Messages.Add(Insert(chat, start, before));
        Assert.Equal(before.Scenes, Read(chat).Scenes);
        var next = Insert(chat, start, Read(chat));
        next.CharacterStoryLifecycleParentId = reopen.MessageId;
        chat.Messages.Add(next);
        Assert.Equal(3, Read(chat).Scenes.Count);
    }

    [Fact]
    public void Admission_checks_exact_current_board_and_pin_before_allowing_insert()
    {
        var (chat, _, before) = Fixture();
        var allow = ChatCharacterReferencePolicy.PrepareSceneInsertion(chat, before, 2, Fields, null, Digest, null);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, allow.Admission);
        Assert.Equal(before.Scenes[1], allow.Anchor);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareSceneInsertion(chat, before, 2, Fields, null, new string('b', 64), null).Admission);
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "Other | New | Tilt");
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareSceneInsertion(chat, before, 2, Fields, null, Digest, null).Admission);
    }

    [Fact]
    public void Admission_refuses_a_busy_or_full_board_without_appending()
    {
        var (chat, _, before) = Fixture();
        var busy = Record(chat, ChatCharacterReferencePolicy.Render, "busy");
        busy.Role = "assistant";
        busy.CharacterStorySceneId = before.Scenes[0].Id;
        busy.IsStreaming = true;
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Busy,
            ChatCharacterReferencePolicy.PrepareSceneInsertion(chat, before, 2, Fields, null, Digest, null).Admission);
        chat.Messages.Remove(busy);
        while (Read(chat).Scenes.Count < ChatCharacterReferencePolicy.MaximumScenes)
            Record(chat, ChatCharacterReferencePolicy.StoryScene, "Extra | Sky | Tilt");
        int messages = chat.Messages.Count;
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.FullBoard,
            ChatCharacterReferencePolicy.PrepareSceneInsertion(chat, Read(chat), 2, Fields, null, Digest, null).Admission);
        Assert.Equal(messages, chat.Messages.Count);
    }

    private const string OtherId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static (Conversation Chat, ChatMessage Start, ChatCharacterReferencePolicy.Storyboard Before) Fixture()
    {
        var chat = new Conversation();
        var pin = Record(chat, ChatCharacterReferencePolicy.Pin, "pin");
        pin.CharacterReferenceDigest = Digest;
        var start = Record(chat, ChatCharacterReferencePolicy.StoryStart, "Story");
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Run");
        Record(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Day | Walk");
        return (chat, start, Read(chat));
    }

    private static ChatCharacterReferencePolicy.Storyboard Read(Conversation chat) =>
        Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(chat));

    private static ChatMessage Insert(Conversation chat, ChatMessage start, ChatCharacterReferencePolicy.Storyboard board) => new()
    {
        Role = "user", Content = Fields, MessageId = Guid.NewGuid().ToString("N"),
        CharacterReferenceAction = ChatCharacterReferencePolicy.StoryInsert,
        CharacterReferenceOwnerId = chat.Id, CharacterReferenceDigest = Digest,
        CharacterStoryScopeId = start.MessageId, CharacterStoryLifecycleParentId = start.MessageId,
        CharacterStorySceneId = board.Scenes[1].Id,
        CharacterStoryInsertion = new StorySceneInsertionReceipt(2, board.Scenes[1].RevisionId)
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
