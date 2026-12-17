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

    [Theory]
    [InlineData("Preview storyboard clip 2.", 2)]
    [InlineData("Mostra l’anteprima della clip dello storyboard 1", 1)]
    [InlineData("Mostra l’anteprima della clip 2 dello storyboard", 2)]
    [InlineData("Could you preview storyboard clip 2", null)]
    [InlineData("Preview storyboard clip 2 and publish it", null)]
    public void Only_the_exact_contextual_command_enters_local_preview(string text, int? number) =>
        Assert.Equal(number, ChatCharacterReferencePolicy.StoryClipPreviewNumber(text));

    [Fact]
    public async Task Ordinary_story_review_reads_just_the_exact_saved_local_mp4_and_never_adopts_substituted_bytes()
    {
        using var root = new Fixture();
        var story = Build(root);
        byte[] source = [0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0,
            0, 0, 0, 8, 102, 114, 101, 101];
        File.WriteAllBytes(story.Clip.LocalPath, source);
        story.Clip.SizeBytes = source.Length;
        story.Chat.Messages[^1].CharacterReferenceDigest = Convert.ToHexString(SHA256.HashData(source));
        var selected = Assert.IsType<ChatCharacterReferencePolicy.StoryClipPreview>(
            ChatCharacterReferencePolicy.CaptureStoryClipPreview(story.Chat, 2, Limit));
        Assert.Same(story.Clip, selected.Attachment);
        Assert.Equal(story.Board.Scenes[1].RevisionId, selected.Receipt.RevisionId);
        Assert.Null(ChatCharacterReferencePolicy.CaptureStoryClipPreview(story.Chat, 1, Limit));
        Assert.Null(ChatCharacterReferencePolicy.CaptureStoryClipPreview(ConversationBranching.Duplicate(story.Chat), 2, Limit));

        await using (var stream = File.OpenRead(story.Clip.LocalPath))
        {
            byte[] prefix = new byte[ChatVideoRangePolicy.Mp4InspectionBytes];
            await stream.ReadExactlyAsync(prefix);
            Assert.True(ChatVideoRangePolicy.HasPlausibleMp4TypeBox(prefix, stream.Length));
            Assert.True(await ChatCharacterReferencePolicy.MatchesOpenStoryClipAsync(stream, selected.Receipt.SizeBytes,
                selected.Receipt.Sha256, () => true));
            stream.Position = prefix.Length;
            int checks = 0;
            Assert.False(await ChatCharacterReferencePolicy.MatchesOpenStoryClipAsync(stream, selected.Receipt.SizeBytes,
                selected.Receipt.Sha256, () => ++checks < 3));
        }
        byte[] changed = source.ToArray();
        changed[^1]++;
        File.WriteAllBytes(story.Clip.LocalPath, changed);
        await using (var substituted = File.OpenRead(story.Clip.LocalPath))
        {
            substituted.Position = ChatVideoRangePolicy.Mp4InspectionBytes;
            Assert.False(await ChatCharacterReferencePolicy.MatchesOpenStoryClipAsync(substituted, selected.Receipt.SizeBytes,
                selected.Receipt.Sha256, () => true));
        }
        story.Chat.Messages[^1].CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.Null(ChatCharacterReferencePolicy.CaptureStoryClipPreview(story.Chat, 2, Limit));
    }

    [Theory]
    [InlineData("Preview the clip for storyboard scene named \"Second\".", "Second", true)]
    [InlineData("Mostra l’anteprima della clip della scena intitolata «Caffe\u0300»!", "Caffe\u0300", true)]
    [InlineData("Mostra l'anteprima della clip della scena intitolata “Il molo”", "Il molo", true)]
    [InlineData("Preview the clip for storyboard scene named \"Second", "", true)]
    [InlineData("Preview the clip for storyboard scene named \"Second\" and publish it", "", true)]
    [InlineData("Could you preview the clip for storyboard scene named \"Second\"?", null, false)]
    [InlineData("Preview the clip for storyboard scene named \"Second\"?", null, false)]
    public void Named_preview_recognizes_exact_local_intent_without_sending_it_to_a_model(
        string text, string? title, bool local)
    {
        Assert.Equal(title, ChatCharacterReferencePolicy.StoryClipPreviewTitle(text));
        var parsed = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(local ? ChatCharacterReferencePolicy.Story : null, parsed.Action);
    }

    [Fact]
    public void Named_preview_matches_exact_current_clip_and_refuses_ambiguous_or_foreign_titles()
    {
        using var root = new Fixture();
        var story = Build(root);
        byte[] source = [0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0,
            0, 0, 0, 8, 102, 114, 101, 101];
        File.WriteAllBytes(story.Clip.LocalPath, source);
        story.Clip.SizeBytes = source.Length;
        story.Chat.Messages[^1].CharacterReferenceDigest = Convert.ToHexString(SHA256.HashData(source));
        var selected = Assert.IsType<ChatCharacterReferencePolicy.StoryClipPreview>(
            ChatCharacterReferencePolicy.CaptureNamedStoryClipPreview(story.Chat, "SECOND", Limit, out var matches));
        Assert.Equal([2], matches);
        Assert.Same(story.Clip, selected.Attachment);
        Assert.Equal(story.Board.Scenes[1].RevisionId, selected.Receipt.RevisionId);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNamedStoryClipPreview(story.Chat, "First", Limit, out matches));
        Assert.Equal([1], matches);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNamedStoryClipPreview(ConversationBranching.Duplicate(story.Chat),
            "Second", Limit, out _));

        Add(story.Chat, ChatCharacterReferencePolicy.StoryScene, "SECOND | Noon | Run", story.Board.ScopeId);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNamedStoryClipPreview(story.Chat, "Second", Limit, out matches));
        Assert.Equal([2, 3], matches);
        // Existing ordinal fallback can still resolve the original exact clip.
        Assert.Equal(selected, ChatCharacterReferencePolicy.CaptureStoryClipPreview(story.Chat, 2, Limit));
    }

    [Fact]
    public void Composer_intercepts_named_preview_before_send_and_rechecks_original_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.xaml.cs"));
        const string hook = "StoryClipPreviewTitle(slash.stripped) is { } previewTitle";
        int start = view.IndexOf(hook, StringComparison.Ordinal);
        int end = view.IndexOf("TryStartStoryNarrationPicker(text)", start < 0 ? 0 : start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string command = view[start..end];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null", command);
        Assert.Contains("PreviewRecordedStoryboardClipAsync(owner, 0, previewTitle)", command);
        Assert.Contains("return;", command);
        Assert.DoesNotContain("SendAsync", command);
        string range = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.VideoRange.cs"));
        Assert.Contains("CaptureNamedStoryClipPreview(owner, title, imageLimit, out matches)", range);
        Assert.Contains("try { return selected == Capture(); }", range);
        Assert.Contains("MatchesOpenStoryClipAsync(checkedSource", range);
    }

    [Theory]
    [InlineData("Preview previous storyboard clip for scene 2.", 2)]
    [InlineData("Mostra l’anteprima della clip precedente della scena 2 dello storyboard", 2)]
    [InlineData("Preview previous storyboard clip for scene 2 and publish it", null)]
    [InlineData("What does preview previous storyboard clip for scene 2 mean?", null)]
    public void Previous_preview_is_an_exact_generalist_chat_command(string text, int? number)
    {
        Assert.Equal(number, ChatCharacterReferencePolicy.StoryPreviousClipPreviewNumber(text));
        Assert.Equal(number.HasValue ? ChatCharacterReferencePolicy.Story : null,
            ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Previous_preview_uses_the_pre_edit_receipt_and_never_adopts_a_late_old_reply()
    {
        using var root = new Fixture();
        var story = Build(root);
        var scene = story.Board.Scenes[1];
        var request = story.Chat.Messages[^2];
        var render = story.Chat.Messages[^1];
        PreparePreviewMp4(story.Clip, render);
        var edit = Add(story.Chat, ChatCharacterReferencePolicy.StoryEdit, "Second | Dusk | Stand",
            story.Board.ScopeId, scene.Id, ImageDigest);

        var captured = Assert.IsType<ChatCharacterReferencePolicy.StoryClipPreview>(
            ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
        Assert.Same(story.Clip, captured.Attachment);
        Assert.Equal(scene.RevisionId, captured.Receipt.RevisionId);
        Assert.Equal(edit.MessageId, captured.PreviousEdit);
        Assert.Null(ChatCharacterReferencePolicy.CaptureStoryClipPreview(story.Chat, 2, Limit));
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 1, Limit));
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(
            ConversationBranching.Duplicate(story.Chat), 2, Limit));

        var lateRequest = Add(story.Chat, ChatCharacterReferencePolicy.Video, request.Content,
            story.Board.ScopeId, scene.RevisionId, ImageDigest, request.Attachments[0]);
        var lateRender = Add(story.Chat, ChatCharacterReferencePolicy.VideoRender, "Late", story.Board.ScopeId,
            scene.RevisionId, render.CharacterReferenceDigest, story.Clip, "assistant");
        lateRender.MediaJobId = story.Clip.MediaJobId;
        lateRender.MediaJobKind = "video";
        lateRender.MediaJobState = ChatMediaJobReconciler.Completed;
        Assert.Equal(captured, ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));

        Assert.True(story.Chat.Messages.Remove(render));
        Assert.True(story.Chat.Messages.Remove(request));
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
        Assert.Contains(lateRequest, story.Chat.Messages);
    }

    [Fact]
    public void Previous_preview_refuses_unconfirmed_receipts_ambiguous_edits_and_incognito()
    {
        using var root = new Fixture();
        var story = Build(root);
        var scene = story.Board.Scenes[1];
        var request = story.Chat.Messages[^2];
        var render = story.Chat.Messages[^1];
        PreparePreviewMp4(story.Clip, render);
        var edit = Add(story.Chat, ChatCharacterReferencePolicy.StoryEdit, "Second | Dusk | Stand",
            story.Board.ScopeId, scene.Id, ImageDigest);
        Assert.NotNull(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
        request.Content = "Another motion";
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
        request.Content = "Sit";
        var duplicate = Add(story.Chat, ChatCharacterReferencePolicy.StoryEdit, edit.Content,
            story.Board.ScopeId, scene.Id, ImageDigest);
        duplicate.MessageId = edit.MessageId;
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
        Assert.True(story.Chat.Messages.Remove(duplicate));
        story.Chat.IsIncognito = true;
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
    }

    [Fact]
    public void Previous_preview_does_not_accept_media_moved_before_its_revision()
    {
        using var root = new Fixture();
        var story = Build(root);
        var scene = story.Board.Scenes[1];
        var render = story.Chat.Messages[^1];
        PreparePreviewMp4(story.Clip, render);
        var edit = Add(story.Chat, ChatCharacterReferencePolicy.StoryEdit, "Second | Dusk | Stand",
            story.Board.ScopeId, scene.Id, ImageDigest);
        Assert.NotNull(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
        var origin = Assert.Single(story.Chat.Messages.Where(row => row.MessageId == scene.RevisionId));
        Assert.True(story.Chat.Messages.Remove(origin));
        story.Chat.Messages.Insert(story.Chat.Messages.IndexOf(edit), origin);
        Assert.Null(ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(story.Chat, 2, Limit));
    }

    [Theory]
    [InlineData("pending-request", true)]
    [InlineData("orphan-reply", true)]
    [InlineData("malformed-pair", true)]
    [InlineData("wrong-scope", false)]
    [InlineData("wrong-revision", false)]
    [InlineData("unrelated-action", false)]
    public void Current_preview_never_backtracks_over_newer_exact_scoped_clip_events(string kind, bool refuses)
    {
        var story = Build("recorded-fixture", writeClip: false);
        var chat = story.Chat;
        var scene = story.Board.Scenes[1];
        story.Clip.SizeBytes = 24;
        Assert.NotNull(ChatCharacterReferencePolicy.CaptureStoryClipPreview(chat, 2, Limit));
        Add(chat, kind == "orphan-reply" ? ChatCharacterReferencePolicy.VideoRender
            : kind == "unrelated-action" ? ChatCharacterReferencePolicy.Render : ChatCharacterReferencePolicy.Video,
            "Sit", kind == "wrong-scope" ? Guid.NewGuid().ToString("N") : story.Board.ScopeId,
            kind == "wrong-revision" ? story.Board.Scenes[0].RevisionId : scene.RevisionId,
            role: kind == "orphan-reply" ? "assistant" : "user");
        if (kind == "malformed-pair")
            Add(chat, ChatCharacterReferencePolicy.VideoRender, "Malformed", story.Board.ScopeId, scene.RevisionId, role: "user");
        Check(chat);
        var reopened = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(chat))!;
        Check(reopened);

        void Check(Conversation owner)
        {
            Assert.Equal(refuses, ChatCharacterReferencePolicy.CaptureStoryClipPreview(owner, 2, Limit) is null);
            Assert.Equal(refuses, ChatCharacterReferencePolicy.CaptureNamedStoryClipPreview(owner, "Second", Limit, out var found) is null);
            Assert.Equal([2], found);
        }
    }

    [Fact]
    public void Current_preview_refusal_does_not_remove_the_explicit_previous_revision()
    {
        var story = Build("recorded-fixture", writeClip: false);
        var chat = story.Chat;
        story.Clip.SizeBytes = 24;
        var scene = story.Board.Scenes[1];
        var edit = Add(chat, ChatCharacterReferencePolicy.StoryEdit, "Second | Dusk | Stand",
            story.Board.ScopeId, scene.Id, ImageDigest);
        Add(chat, ChatCharacterReferencePolicy.Video, "Stand", story.Board.ScopeId, edit.MessageId);
        Assert.Null(ChatCharacterReferencePolicy.CaptureStoryClipPreview(chat, 2, Limit));
        Assert.Same(story.Clip, ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(chat, 2, Limit)?.Attachment);
    }

    [Fact]
    public void Current_preview_reflects_a_new_exact_completed_pair()
    {
        var story = Build("recorded-fixture", writeClip: false);
        var chat = story.Chat;
        var scene = story.Board.Scenes[1];
        story.Clip.SizeBytes = 24;
        var still = Assert.Single(chat.Messages[^2].Attachments);
        Add(chat, ChatCharacterReferencePolicy.Video, "Sit", story.Board.ScopeId, scene.RevisionId, ImageDigest, still);
        var replacement = new ChatAttachment { MediaType = "video/mp4", SizeBytes = 24,
            MediaJobId = Guid.NewGuid().ToString("N"), LocalPath = Guid.NewGuid().ToString("N") + ".mp4" };
        var completed = Add(chat, ChatCharacterReferencePolicy.VideoRender, "Clip", story.Board.ScopeId, scene.RevisionId,
            new string('B', 64), replacement, "assistant");
        completed.MediaJobId = replacement.MediaJobId;
        completed.MediaJobKind = "video";
        completed.MediaJobState = ChatMediaJobReconciler.Completed;
        Assert.Same(replacement, ChatCharacterReferencePolicy.CaptureStoryClipPreview(chat, 2, Limit)?.Attachment);
    }

    private static void PreparePreviewMp4(ChatAttachment clip, ChatMessage render)
    {
        byte[] source = [0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0,
            0, 0, 0, 8, 102, 114, 101, 101];
        File.WriteAllBytes(clip.LocalPath, source);
        clip.SizeBytes = source.Length;
        render.CharacterReferenceDigest = Convert.ToHexString(SHA256.HashData(source));
    }

    private static (Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board, ChatAttachment Clip) Build(Fixture root) =>
        Build(root.Root, writeClip: true);

    private static (Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board, ChatAttachment Clip) Build(
        string root, bool writeClip)
    {
        var chat = new Conversation();
        var pin = new ChatAttachment { LocalPath = Path.Combine(root, "pin.png"), SizeBytes = 10 };
        Add(chat, ChatCharacterReferencePolicy.Pin, "Pin", digest: ImageDigest, asset: pin);
        string scope = Add(chat, ChatCharacterReferencePolicy.StoryStart, "Story").MessageId!;
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Walk", scope);
        string scene = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Dusk | Sit", scope).MessageId!;
        var still = new ChatAttachment { LocalPath = Path.Combine(root, "still.png"), SizeBytes = 10, MediaJobId = "image-job" };
        Add(chat, ChatCharacterReferencePolicy.Edit, "Dusk", scope, scene, ImageDigest, pin);
        ChatMessage image = Add(chat, ChatCharacterReferencePolicy.Render, "Still", scope, scene, ImageDigest, still, "assistant");
        image.MediaJobId = still.MediaJobId;
        image.MediaJobKind = "edit";
        image.MediaJobState = ChatMediaJobReconciler.Completed;
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".mp4");
        if (writeClip) File.WriteAllBytes(path, ClipBytes);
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
