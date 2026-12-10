using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStorySingleClipCheckTests
{
    private const int Limit = 1024;
    private static readonly string ImageDigest = new('A', 64);
    private static readonly byte[] ClipBytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, 1];

    [Theory]
    [InlineData("Check storyboard scene 2.", "check-scene", 2)]
    [InlineData("Controlla la scena 1 dello storyboard", "check-scene", 1)]
    [InlineData("Check storyboard scene 13.", "invalid", 0)]
    public void Exact_normal_chat_command_routes_only_to_a_local_numbered_check(string text, string operation, int number)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, number), (command.Operation, command.Number));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can you " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public async Task One_scene_can_verify_while_another_scene_is_incomplete()
    {
        using var root = new Fixture();
        var story = Build(root);
        var scene = story.Board.Scenes[1];
        var whole = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(story.Chat, Limit, root.Root, default));
        Assert.Equal(("missing", 1), (whole.Code, whole.Order));

        var single = await ChatCharacterReferencePolicy.BuildClipManifestAsync(story.Chat, Limit, root.Root, default,
            scene.RevisionId);
        var receipt = Assert.Single(single.Clips);
        Assert.Equal((2, scene.RevisionId, ImageDigest), (receipt.Order, receipt.RevisionId, receipt.StartImageSha256));
        Assert.DoesNotContain(root.Root, System.Text.Json.JsonSerializer.Serialize(single));
        Assert.True(ChatCharacterReferencePolicy.MatchesSingleStoryClipSelection(story.Chat, story.Board, 2, single, Limit));
        Assert.False(ChatCharacterReferencePolicy.MatchesSingleStoryClipSelection(story.Chat, story.Board, 1, single, Limit));
        Assert.False(ChatCharacterReferencePolicy.MatchesSingleStoryClipSelection(
            ConversationBranching.Duplicate(story.Chat), story.Board, 2, single, Limit));
    }

    [Fact]
    public async Task Stale_selection_and_changed_local_bytes_are_refused()
    {
        using var root = new Fixture();
        var story = Build(root);
        var scene = story.Board.Scenes[1];
        var single = await ChatCharacterReferencePolicy.BuildClipManifestAsync(story.Chat, Limit, root.Root, default,
            scene.RevisionId);
        byte[] changed = ClipBytes.ToArray();
        changed[^1]++;
        File.WriteAllBytes(story.Clip.LocalPath, changed);
        var bad = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(story.Chat, Limit, root.Root, default, scene.RevisionId));
        Assert.Equal(("changed", 2), (bad.Code, bad.Order));
        File.WriteAllBytes(story.Clip.LocalPath, ClipBytes);
        Add(story.Chat, ChatCharacterReferencePolicy.StoryMove, "1", story.Board.ScopeId, scene.Id);
        Assert.False(ChatCharacterReferencePolicy.MatchesSingleStoryClipSelection(story.Chat, story.Board, 2, single, Limit));
    }

    private static (Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board, ChatAttachment Clip) Build(Fixture root)
    {
        var chat = new Conversation();
        var pin = new ChatAttachment { LocalPath = Path.Combine(root.Root, "pin.png"), SizeBytes = 10 };
        Add(chat, ChatCharacterReferencePolicy.Pin, "Pin", digest: ImageDigest, asset: pin);
        string scope = Add(chat, ChatCharacterReferencePolicy.StoryStart, "Story").MessageId!;
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Walk", scope);
        string scene = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Dusk | Sit", scope).MessageId!;
        var still = new ChatAttachment { LocalPath = Path.Combine(root.Root, "still.png"), SizeBytes = 10, MediaJobId = "image-job" };
        Add(chat, ChatCharacterReferencePolicy.Edit, "Dusk", scope, scene, ImageDigest, pin);
        ChatMessage image = Add(chat, ChatCharacterReferencePolicy.Render, "Still", scope, scene, ImageDigest, still, "assistant");
        image.MediaJobId = still.MediaJobId;
        image.MediaJobKind = "edit";
        image.MediaJobState = ChatMediaJobReconciler.Completed;
        string path = Path.Combine(root.Root, Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(path, ClipBytes);
        var clip = new ChatAttachment { LocalPath = path, SizeBytes = ClipBytes.Length,
            MediaType = "video/mp4", MediaJobId = Guid.NewGuid().ToString("N") };
        Add(chat, ChatCharacterReferencePolicy.Video, "Sit", scope, scene, ImageDigest, still);
        ChatMessage render = Add(chat, ChatCharacterReferencePolicy.VideoRender, "Clip", scope, scene,
            Convert.ToHexString(SHA256.HashData(ClipBytes)), clip, "assistant");
        render.MediaJobId = clip.MediaJobId;
        render.MediaJobKind = "video";
        render.MediaJobState = ChatMediaJobReconciler.Completed;
        return (chat, ChatCharacterReferencePolicy.ReadStoryboard(chat)!, clip);
    }

    private static ChatMessage Add(Conversation chat, string action, string content, string? scope = null,
        string? revision = null, string? digest = null, ChatAttachment? asset = null, string role = "user")
    {
        var message = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = chat.Id,
            Role = role, Content = content, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = revision, CharacterReferenceDigest = digest };
        if (asset != null) message.Attachments.Add(asset);
        chat.Messages.Add(message);
        return message;
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("parux-single-clip-check-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
