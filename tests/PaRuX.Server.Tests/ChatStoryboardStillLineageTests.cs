using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardStillLineageTests
{
    private const int Limit = 16_384;
    private static readonly byte[] ImageBytes = [137, 80, 78, 71, 13, 10, 26, 10, 3];
    private static readonly byte[] ClipBytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, 1];
    private static readonly string ImageDigest = Convert.ToHexString(SHA256.HashData(ImageBytes));

    [Fact]
    public async Task Reopened_motion_edit_reuses_the_exact_receipt_without_copying_and_checks_actual_input_bytes()
    {
        using var root = new Fixture();
        var story = new Story(root);
        var original = story.AddStill();
        story.ChangeMotion("Dolly left");
        story.ChangeMotion("Tilt up");
        var chat = Reopen(story.Chat);
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var scene = Assert.Single(board.Scenes);
        ChatAttachment selected = Assert.IsType<ChatAttachment>(
            ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(chat, Limit, scene.RevisionId, board.ScopeId).Still);
        Assert.Equal(original.Id, selected.Id);
        Assert.Equal(original.LocalPath, selected.LocalPath);
        Assert.Equal(original.MediaJobId, selected.MediaJobId);
        Assert.Equal(2, scene.StillLineage!.Split(',').Length);
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Video, ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        Assert.Equal(Convert.ToBase64String(ImageBytes),
            await ChatCharacterReferencePolicy.ReadSourceAsync(selected, ImageDigest, Limit, default));
        Assert.All(chat.Messages.Where(message => message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryEdit),
            message => Assert.Empty(message.Attachments));

        byte[] changed = ImageBytes.ToArray();
        changed[^1]++;
        File.WriteAllBytes(selected.LocalPath, changed);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(selected, ImageDigest, Limit, default));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("wrong-scope")]
    [InlineData("stale-pin")]
    [InlineData("wrong-pin-attachment")]
    public void Latest_attempt_in_lineage_refuses_instead_of_falling_back(string failure)
    {
        using var root = new Fixture();
        var story = new Story(root);
        _ = story.AddStill();
        story.ChangeMotion("First revision");
        var attempted = story.Revision;
        if (failure == "missing")
            story.Append("user", ChatCharacterReferencePolicy.Edit, "Dawn", attempted, story.Scope, ImageDigest, story.Pin);
        else
        {
            _ = story.AddStill(failure is "failed" or "cancelled" ? failure : ChatMediaJobReconciler.Completed);
            if (failure == "wrong-scope")
                story.Chat.Messages[^1].CharacterStoryScopeId = Guid.NewGuid().ToString("N");
            if (failure == "stale-pin")
                story.Chat.Messages[^2].CharacterReferenceDigest = new string('b', 64);
            if (failure == "wrong-pin-attachment")
                story.Chat.Messages[^2].Attachments = [root.Image()];
        }
        story.ChangeMotion("Second revision");
        var chat = Reopen(story.Chat);
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(chat, Limit, story.Revision, story.Scope).Still);
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, board.Scenes[0], Limit));
    }

    [Fact]
    public void Lineage_admits_the_newest_valid_still_and_never_resurrects_one_after_a_still_change()
    {
        using var root = new Fixture();
        var story = new Story(root);
        _ = story.AddStill();
        story.ChangeMotion("First revision");
        var newer = story.AddStill();
        story.ChangeMotion("Second revision");
        Assert.Equal(newer.Id, ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(
            story.Chat, Limit, story.Revision, story.Scope).Still?.Id);

        story.ChangeStill("Dusk");
        story.ChangeStill("Dawn"); // Same text is not lineage.
        story.ChangeMotion("Third revision");
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(story.Chat, Limit, story.Revision, story.Scope).Still);
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(
            ConversationBranching.Duplicate(story.Chat), Limit, story.Revision, story.Scope).Still);
    }

    [Fact]
    public async Task Batch_and_export_use_the_inherited_still_but_require_current_clip_and_narration_revision()
    {
        using var root = new Fixture();
        var story = new Story(root);
        ChatAttachment oldStill = story.AddStill();
        story.AddClip(oldStill);
        var oldTarget = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        var audio = story.Append("assistant", ChatCharacterReferencePolicy.StoryNarration, "Old narration", story.Revision, story.Scope);
        audio.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), new string('a', 64), 46, 1, 24_000, 1);
        Assert.Same(audio, ChatCharacterReferencePolicy.ActiveNarration(story.Chat, oldTarget));
        story.ChangeMotion("New motion");
        var current = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(story.Chat, current));
        var oldClip = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(story.Chat, Limit, root.Root, default));
        Assert.Equal("missing", oldClip.Code);

        story.AddClip(oldStill);
        var chat = Reopen(story.Chat);
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var scene = Assert.Single(board.Scenes);
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Verify, ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, Limit, root.Root, default);
        Assert.Equal(story.Revision, Assert.Single(manifest.Clips).RevisionId);
        Assert.Equal(ImageDigest, manifest.Clips[0].StartImageSha256);
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryExportSelection(chat, board, manifest, Limit));
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(chat, Limit, scene.RevisionId, Guid.NewGuid().ToString("N")).Still);
        story.Append("user", ChatCharacterReferencePolicy.Pin, "Repin", digest: ImageDigest, attachment: story.Pin);
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(story.Chat, Limit, scene.RevisionId, story.Scope).Still);
    }

    [Fact]
    public void Deleting_the_saved_receipt_or_rebinding_its_path_never_selects_another_old_still()
    {
        using var root = new Fixture();
        var story = new Story(root);
        _ = story.AddStill();
        ChatAttachment latest = story.AddStill();
        story.ChangeMotion("Dolly left");
        Assert.Equal(latest.Id, ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(
            story.Chat, Limit, story.Revision, story.Scope).Still?.Id);

        string old = latest.LocalPath;
        latest.LocalPath = root.Image().LocalPath; // Same synthetic bytes, not the same selected file.
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(story.Chat, Limit, story.Revision, story.Scope).Still);
        latest.LocalPath = old;
        story.Chat.Messages.RemoveAll(message => message.Attachments.Any(a => a.Id == latest.Id));
        Assert.Null(ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(story.Chat, Limit, story.Revision, story.Scope).Still);
    }

    private static Conversation Reopen(Conversation chat) => JsonSerializer.Deserialize<Conversation>(
        JsonSerializer.Serialize(chat))!;

    private sealed class Story
    {
        private readonly Fixture _root;
        private readonly string _sceneId;
        private string _still = "Dawn";
        private string _motion = "Walk";
        internal Conversation Chat { get; } = new();
        internal string Scope { get; }
        internal string Revision { get; private set; }
        internal ChatAttachment Pin { get; }

        internal Story(Fixture root)
        {
            _root = root;
            Pin = root.Image();
            Append("user", ChatCharacterReferencePolicy.Pin, "Pin", digest: ImageDigest, attachment: Pin);
            Scope = Append("user", ChatCharacterReferencePolicy.StoryStart, "Local story").MessageId!;
            _sceneId = Revision = Append("user", ChatCharacterReferencePolicy.StoryScene, Fields(), scope: Scope).MessageId!;
        }

        private string Fields() => $"Pier | {_still} | {_motion}";

        internal void ChangeMotion(string value)
        {
            var (still, digest) = ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(Chat, Limit, Revision, Scope);
            _motion = value;
            var edit = Append("user", ChatCharacterReferencePolicy.StoryEdit, Fields(), _sceneId, Scope, ImageDigest);
            edit.CharacterStoryStillParentRevisionId = Revision;
            edit.CharacterStoryStillReuseReceipt = ChatCharacterReferencePolicy.MakeStillReuseReceipt(still, digest);
            Revision = edit.MessageId!;
        }

        internal void ChangeStill(string value)
        {
            _still = value;
            Revision = Append("user", ChatCharacterReferencePolicy.StoryEdit, Fields(), _sceneId, Scope).MessageId!;
        }

        internal ChatAttachment AddStill(string state = ChatMediaJobReconciler.Completed)
        {
            Append("user", ChatCharacterReferencePolicy.Edit, _still, Revision, Scope, ImageDigest, Pin);
            var image = _root.Image();
            var reply = Append("assistant", ChatCharacterReferencePolicy.Render, "Render", Revision, Scope, ImageDigest, image);
            image.MediaJobId = reply.MediaJobId = Guid.NewGuid().ToString("N");
            reply.MediaJobKind = "edit";
            reply.MediaJobState = state;
            return image;
        }

        internal void AddClip(ChatAttachment image)
        {
            Append("user", ChatCharacterReferencePolicy.Video, _motion, Revision, Scope, ImageDigest, image);
            var clip = _root.Asset(".mp4", "video/mp4", ClipBytes);
            var reply = Append("assistant", ChatCharacterReferencePolicy.VideoRender, "Video", Revision, Scope,
                Convert.ToHexString(SHA256.HashData(ClipBytes)), clip);
            clip.MediaJobId = reply.MediaJobId = Guid.NewGuid().ToString("N");
            reply.MediaJobKind = "video";
            reply.MediaJobState = ChatMediaJobReconciler.Completed;
        }

        internal ChatMessage Append(string role, string action, string content, string? revision = null, string? scope = null,
            string? digest = null, ChatAttachment? attachment = null)
        {
            var message = new ChatMessage { Role = role, CharacterReferenceAction = action, Content = content,
                MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = Chat.Id,
                CharacterReferenceDigest = digest, CharacterStorySceneId = revision, CharacterStoryScopeId = scope };
            if (attachment != null) message.Attachments.Add(attachment);
            Chat.Messages.Add(message);
            return message;
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("parux-lineage-fixture-").FullName;
        internal ChatAttachment Image() => Asset(".png", "image/png", ImageBytes);
        internal ChatAttachment Asset(string extension, string mediaType, byte[] bytes)
        {
            string path = Path.Combine(Root, Guid.NewGuid().ToString("N") + extension);
            File.WriteAllBytes(path, bytes);
            return new() { LocalPath = path, FileName = Path.GetFileName(path), MediaType = mediaType, SizeBytes = bytes.Length };
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
