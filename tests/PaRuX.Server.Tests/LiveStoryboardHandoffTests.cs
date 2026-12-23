using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class LiveStoryboardHandoffTests
{
    private const int Limit = 1024;
    private static readonly string PinDigest = new('A', 64), StillDigest = new('B', 64), ClipDigest = new('C', 64);

    [Theory]
    [InlineData("another scope")]
    [InlineData("different attachment")]
    [InlineData("changed pin path")]
    [InlineData("different prompt")]
    [InlineData("later competing attempt")]
    public void Live_still_does_not_authorize_motion_with_a_different_scene_or_reference(string issue)
    {
        var (chat, _, board, scene, still) = Fixture();
        var request = chat.Messages[^2];
        var render = chat.Messages[^1];
        switch (issue)
        {
            case "another scope":
                request.CharacterStoryScopeId = render.CharacterStoryScopeId = Id();
                break;
            case "different attachment":
                request.Attachments[0] = Image("other-pin.png");
                break;
            case "changed pin path":
                request.Attachments[0] = Clone(request.Attachments[0]);
                request.Attachments[0].LocalPath = "different-pin.png";
                break;
            case "different prompt":
                request.Content = "Not the saved still prompt";
                break;
            case "later competing attempt":
                chat.Messages.Add(Row(chat, "user", Edit, scene.Still, scope: Id(), revision: scene.RevisionId));
                break;
        }
        Assert.Null(ChooseActiveStoryboardStill(chat, Limit, scene.RevisionId, board.ScopeId).Still);
        Assert.False(MatchesCurrentStoryboardStill(chat, Limit, scene.RevisionId, board.ScopeId, still, StillDigest));
        Assert.Equal(SceneRenderStage.Ambiguous, NextSceneRenderStage(chat, board, scene, Limit));
    }

    [Theory]
    [InlineData("wrong scope")]
    [InlineData("foreign attempt after completed clip")]
    [InlineData("changed motion")]
    [InlineData("different start path")]
    public void Live_clip_does_not_authorize_retry_or_completion_from_inexact_history(string issue)
    {
        var (chat, _, board, scene, still) = Fixture();
        var (request, render) = AddClip(chat, board, scene, still);
        switch (issue)
        {
            case "wrong scope":
                request.CharacterStoryScopeId = render.CharacterStoryScopeId = Id();
                break;
            case "foreign attempt after completed clip":
                chat.Messages.Add(Row(chat, "user", Video, scene.Motion, Id(), scene.RevisionId));
                break;
            case "changed motion":
                request.Content = "Not the saved motion prompt";
                break;
            case "different start path":
                request.Attachments[0] = Clone(still);
                request.Attachments[0].LocalPath = "different-still.png";
                break;
        }
        Assert.Equal(SceneRenderStage.Ambiguous, NextSceneRenderStage(chat, board, scene, Limit));
    }

    [Fact]
    public void Exact_scoped_still_and_clip_can_be_retained_after_reopening_the_same_saved_resume()
    {
        var (chat, pin, board, scene, still) = Fixture();
        Assert.Equal(still.Id, ChooseActiveStoryboardStill(chat, Limit, scene.RevisionId, board.ScopeId).Still?.Id);
        Assert.Equal(SceneRenderStage.Video, NextSceneRenderStage(chat, board, scene, Limit));
        var ticket = Assert.IsType<StoryRenderResumeTicket>(SelectFocusedStoryRenderResume(chat, board, pin, PinDigest, scene.RevisionId, Limit));
        AddClip(chat, board, scene, still);
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var current = ReadStoryboard(reopened)!;
        Assert.True(TryGetStoryRenderResumeFocus(reopened, current, pin, PinDigest, ticket, out var focus));
        Assert.Equal(scene.RevisionId, focus);
        Assert.Equal(SceneRenderStage.Verify, NextSceneRenderStage(reopened, current, current.Scenes[0], Limit));
        reopened.Messages[^2].Content = "Changed motion";
        Assert.Equal(SceneRenderStage.Ambiguous, NextSceneRenderStage(reopened, current, current.Scenes[0], Limit));
    }

    [Fact]
    public async Task Live_manifest_rejects_nonmatching_motion_before_admitting_its_output()
    {
        var (chat, _, board, scene, still) = Fixture();
        var (request, _) = AddClip(chat, board, scene, still);
        request.Content = "Unreviewed motion";
        var verifier = typeof(ChatCharacterReferencePolicy).GetMethod("BuildClipManifestAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(verifier);
        // 794ec0d76 appended the ordered-export parameters after it.
        Assert.Equal("exactLiveHandoff", verifier.GetParameters()[^3].Name);
        var failure = await Assert.ThrowsAsync<StoryClipCheckException>(async () =>
            await (Task<StoryClipManifest>)verifier.Invoke(null, [chat, (long)Limit, Path.GetTempPath(),
                CancellationToken.None, scene.RevisionId, null, true, null, null])!);
        Assert.Equal("missing", failure.Code);
        Assert.Equal(1, failure.Order);
    }

    [Fact]
    public void An_observed_clip_without_its_still_does_not_trigger_a_replacement_still()
    {
        var (chat, _, board, scene, still) = Fixture();
        chat.Messages.RemoveRange(chat.Messages.Count - 2, 2);
        AddClip(chat, board, scene, still);
        Assert.Equal(SceneRenderStage.Ambiguous, NextSceneRenderStage(chat, board, scene, Limit));
    }

    [Fact]
    public void Batch_render_rechecks_the_strict_live_manifest_before_Core()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string session = File.ReadAllText(Path.Combine(root.FullName, relative));
        int exact = session.IndexOf("AppPaths.GeneratedVideosDir, ct, scene.RevisionId, exactLiveHandoff: true)", StringComparison.Ordinal);
        Assert.True(exact >= 0);
        int scope = session.IndexOf("CheckScope();", exact, StringComparison.Ordinal);
        int core = session.IndexOf("StoryMediaClient.VerifyCoreClipAsync(board.ScopeId!", exact, StringComparison.Ordinal);
        Assert.True(exact < scope && scope < core);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("different job", false)]
    [InlineData("changed motion", false)]
    [InlineData("duplicate reply identity", false)]
    [InlineData("new trailing turn", false)]
    public void Tracked_completion_requires_the_same_running_board_tail(string scenario, bool accepted)
    {
        var (chat, _, board, scene, still) = Fixture();
        var (request, reply) = AddClip(chat, board, scene, still);
        reply.Attachments.Clear();
        reply.CharacterReferenceDigest = null;
        reply.MediaJobState = ChatMediaJobReconciler.Running;
        reply.IsStreaming = true;
        string job = reply.MediaJobId!;
        switch (scenario)
        {
            case "different job": job = Id(); break;
            case "changed motion": request.Content = "Different movement"; break;
            case "duplicate reply identity": chat.Messages[0].MessageId = reply.MessageId; break;
            case "new trailing turn": chat.Messages.Add(new() { Content = "New question" }); break;
        }
        var gate = typeof(ChatCharacterReferencePolicy).GetMethod("IsRunningOwnedStoryboardClipTail",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(gate);
        Assert.Equal(accepted, (bool)gate.Invoke(null, [chat, board, request.MessageId!, reply.MessageId!, job, (long)Limit])!);
    }

    [Theory]
    [InlineData("latest after discussion", true)]
    [InlineData("latest older than scan", false)]
    [InlineData("private", false)]
    [InlineData("later stopped attempt", false)]
    [InlineData("later bare request", false)]
    [InlineData("foreign later attempt", false)]
    [InlineData("duplicate job", false)]
    [InlineData("duplicate message", false)]
    [InlineData("changed digest", false)]
    [InlineData("changed motion", false)]
    [InlineData("removed adjacency", false)]
    public void Previously_accepted_clip_is_recoverable_after_ordinary_followups_only_with_exact_evidence(
        string scenario, bool accepted)
    {
        var (chat, _, board, scene, still) = Fixture();
        var (request, reply) = AddClip(chat, board, scene, still);
        reply.Attachments.Clear();
        reply.CharacterReferenceDigest = null;
        reply.MediaJobState = ChatMediaJobReconciler.StoryboardUnconfirmed;
        reply.ModelId = "original-model";
        string job = reply.MediaJobId!;
        var later = new ChatMessage { MessageId = Id(), Role = "user", Content = "Can we discuss the story?" };
        chat.Messages.Add(later);
        switch (scenario)
        {
            case "latest older than scan":
                chat.Messages.AddRange(Enumerable.Range(0, 512).Select(_ => new ChatMessage { MessageId = Id(), Role = "user" }));
                break;
            case "private": chat.IsIncognito = true; break;
            case "later stopped attempt":
                AddClip(chat, board, scene, still).Item2.MediaJobState = ChatMediaJobReconciler.Cancelled;
                break;
            case "later bare request": chat.Messages.Add(Row(chat, "user", Video, scene.Motion, board.ScopeId, scene.RevisionId)); break;
            case "foreign later attempt":
                var foreign = Row(chat, "assistant", VideoRender, "Other attempt", board.ScopeId, scene.RevisionId);
                foreign.CharacterReferenceOwnerId = Id();
                chat.Messages.Add(foreign);
                break;
            case "duplicate job": later.MediaJobId = job; break;
            case "duplicate message": later.MessageId = reply.MessageId; break;
            case "changed digest": request.CharacterReferenceDigest = ClipDigest; break;
            case "changed motion": request.Content = "Another motion"; break;
            case "removed adjacency": chat.Messages.Insert(chat.Messages.IndexOf(reply), new() { Role = "assistant" }); break;
        }

        Assert.False(IsRunningOwnedStoryboardClipTail(chat, board, request.MessageId!, reply.MessageId!, job, Limit));
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var recovered = CaptureInterruptedStoryboardClip(reopened, board, 1, Limit);
        if (!accepted) { Assert.Null(recovered); return; }
        Assert.NotNull(recovered);
        Assert.Equal(job, recovered.Reply.MediaJobId);
        Assert.Equal(reply.MessageId, recovered.ReplyId);
        Assert.Equal(request.MessageId, recovered.RequestId);
        Assert.Equal("original-model", recovered.Reply.ModelId);
        Assert.Equal(scene.Motion, recovered.Motion);
        Assert.Equal(still.Id, recovered.Source.Id);
        Assert.Equal("Can we discuss the story?", reopened.Messages[^1].Content);
    }

    [Fact]
    public void Scoped_tail_publishes_completion_only_after_the_guarded_history_commit()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int handled = session.IndexOf("scopedStoryboardTailHandled = true", StringComparison.Ordinal);
        int lockGate = session.IndexOf("lock (_persistGate)", handled, StringComparison.Ordinal);
        int commit = session.IndexOf("HistoryStore.SaveTrackedStoryboardClip(", lockGate, StringComparison.Ordinal);
        int visible = session.IndexOf("ChatMediaJobReconciler.ApplyCompleted(reply, committed.Reply.Attachments.Single()", commit, StringComparison.Ordinal);
        int loose = session.IndexOf("if (!scopedStoryboardTailHandled && !numberedPinnedVideo) PersistConversation(", visible, StringComparison.Ordinal);
        Assert.True(0 <= handled && handled < lockGate && lockGate < commit && commit < visible && visible < loose);
        Assert.Contains("TryMarkUnconfirmedStoryboardVideo(turnConversation, reply", session[commit..visible]);
    }

    [Theory]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, false, false)]
    public void Exact_scene_tracking_is_required_regardless_of_batch_or_manual_admission(
        bool scope, bool revision, bool pinned, bool batch, bool expected)
    {
        var request = new ChatMessage { CharacterReferenceAction = Video,
            CharacterStoryScopeId = scope ? Id() : null, CharacterStorySceneId = revision ? Id() : null,
            CharacterStoryLifecycleParentId = pinned ? Id() : null };
        Assert.Equal(expected, RequiresTrackedStoryboardClipTail(request, batch));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("other board scope", false)]
    [InlineData("other revision", false)]
    [InlineData("new trailing row", false)]
    [InlineData("wrong motion", false)]
    [InlineData("duplicate identity", false)]
    [InlineData("pinned-only video", false)]
    [InlineData("wrong source", false)]
    [InlineData("private", false)]
    public void First_scene_dispatch_compares_the_exact_board_motion_and_input_tail(string scenario, bool allowed)
    {
        var (chat, _, board, scene, still) = Fixture();
        var (request, reply) = AddClip(chat, board, scene, still);
        reply.Attachments.Clear();
        reply.CharacterReferenceDigest = null;
        switch (scenario)
        {
            case "other board scope": request.CharacterStoryScopeId = Id(); break;
            case "other revision": reply.CharacterStorySceneId = Id(); break;
            case "new trailing row": chat.Messages.Add(new() { Role = "user" }); break;
            case "wrong motion": request.Content = "Do something else"; break;
            case "duplicate identity": chat.Messages[0].MessageId = reply.MessageId; break;
            case "pinned-only video": request.CharacterStoryLifecycleParentId = chat.Messages[0].MessageId; break;
            case "wrong source": request.Attachments[0] = Image("other.png"); break;
            case "private": chat.IsIncognito = true; break;
        }
        var result = CaptureStoryboardVideoDispatch(chat, board, request, reply, Limit);
        Assert.Equal(allowed, result is not null);
        if (!allowed) return;
        Assert.Equal(scene.Motion, result!.Motion);
        Assert.Equal(new PaRuX.Contracts.StoryClipBinding(board.ScopeId!, scene.RevisionId), result.Binding);
        Assert.Equal(StillDigest, result.Source.Digest);
        Assert.Equal(still.MediaJobId, result.Source.CopyStill().MediaJobId);
        Assert.Same(request, result.Request);
        Assert.Same(reply, result.Reply);
    }

    [Fact]
    public void Coordinated_in_memory_changes_cannot_renew_the_original_source_receipt()
    {
        var (chat, _, board, scene, still) = Fixture();
        var (request, reply) = AddClip(chat, board, scene, still);
        var original = Assert.IsType<StoryboardVideoDispatch>(CaptureStoryboardVideoDispatch(chat, board, request, reply, Limit));
        still.LocalPath = "different-still.png"; // This same object is also the request attachment.
        var changed = Assert.IsType<StoryboardVideoDispatch>(CaptureStoryboardVideoDispatch(chat, board, request, reply, Limit));
        Assert.NotEqual(original, changed);
        Assert.Equal("still.png", original.Source.CopyStill().LocalPath);
    }

    [Fact]
    public void Scoped_single_or_batch_video_is_bound_before_create_and_uses_the_guarded_save()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string services = Path.Combine(root.FullName, "src", "PaRuX.App", "Services");
        string session = File.ReadAllText(Path.Combine(services, "ChatSession.cs"));
        const string choice = "bool requiresStoryboardTail = route == RouteKind.Video && (storyboardVideoOrigin is not null";
        int opt = session.IndexOf(choice, StringComparison.Ordinal);
        Assert.True(opt >= 0);
        string tail = session[opt..];
        Assert.Contains("RequiresTrackedStoryboardClipTail(turnUser, storyCancellation.CanBeCanceled)", tail);
        int guard = tail.IndexOf("if (storyboardVideoDispatch is null || storyboardVideoOrigin is null", StringComparison.Ordinal);
        int checkInitial = tail.IndexOf("RequireTrackedStoryboardDispatch();", tail.IndexOf("RequireCurrentPinnedVideo();", StringComparison.Ordinal), StringComparison.Ordinal);
        int coreStart = tail.IndexOf("requireSavedStoryDispatch?.Invoke();\n                await PaRuXServerController.Current.EnsureRunningAsync(progress, cts.Token)", StringComparison.Ordinal);
        int call = tail.IndexOf("if (requiresStoryboardTail) RequireTrackedStoryboardDispatch();", StringComparison.Ordinal);
        int start = tail.IndexOf("await RunTrackedMediaJobAsync", call, StringComparison.Ordinal);
        int effectCheck = tail.IndexOf("requiresStoryboardTail ? RequireTrackedStoryboardDispatch : null", start, StringComparison.Ordinal);
        int finish = tail.IndexOf("else if (requiresStoryboardTail)", StringComparison.Ordinal);
        int ordinary = tail.IndexOf("byte[] bytes = Convert.FromBase64String(video.Base64Data);", finish, StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < checkInitial && checkInitial < coreStart && coreStart < call
            && call < start && start < effectCheck && effectCheck < finish && finish < ordinary);
        Assert.Contains("verifyBeforeTracking: requiresStoryboardTail ? RequireTrackedStoryboardDispatch : null", tail[start..finish]);
        Assert.Contains("storyboardVideoDispatch?.Motion ?? request.Content", tail[start..finish]);
        Assert.Contains("RequireTrackedStoryboardDispatch();", tail[finish..ordinary]);
        Assert.Contains("storyboardVideoDispatch.Source != storyboardVideoOrigin.Source", tail[guard..checkInitial]);
        Assert.Contains("storyboardVideoOrigin: storyboardVideoOrigin", session);
        string jobClient = File.ReadAllText(Path.Combine(services, "MediaJobClient.cs"));
        // b15575754: the create request may go out on a retained transport; the guard still precedes it.
        int guardCall = jobClient.IndexOf("verifyBeforeCreate?.Invoke();", StringComparison.Ordinal);
        int createSend = jobClient.IndexOf("await transport.SendAsync(create, completion, createToken)", StringComparison.Ordinal);
        Assert.True(guardCall >= 0 && guardCall < createSend);
    }

    private static (Conversation, ChatAttachment, Storyboard, Scene, ChatAttachment) Fixture()
    {
        Conversation chat = new();
        var pin = Image("pin.png");
        chat.Messages.Add(Row(chat, "user", Pin, "Pinned", digest: PinDigest, asset: pin));
        var start = Row(chat, "user", StoryStart, "Story");
        chat.Messages.Add(start);
        var marker = Row(chat, "user", StoryScene, "Pier|The quiet pier|Pan left", start.MessageId);
        chat.Messages.Add(marker);
        var board = Assert.IsType<Storyboard>(ReadStoryboard(chat));
        var scene = Assert.Single(board.Scenes);
        var still = Image("still.png");
        still.MediaJobId = Id();
        var render = Row(chat, "assistant", Render, "Rendered", board.ScopeId, scene.RevisionId, StillDigest, still);
        render.MediaJobId = still.MediaJobId;
        render.MediaJobKind = "edit";
        render.MediaJobState = ChatMediaJobReconciler.Completed;
        chat.Messages.AddRange([Row(chat, "user", Edit, scene.Still, board.ScopeId, scene.RevisionId, PinDigest, pin), render]);
        return (chat, pin, board, scene, still);
    }

    private static (ChatMessage, ChatMessage) AddClip(Conversation chat, Storyboard board, Scene scene, ChatAttachment still)
    {
        var clip = new ChatAttachment { Id = Id(), FileName = "clip.mp4", LocalPath = "clip.mp4", SizeBytes = 100, MediaType = "video/mp4", MediaJobId = Id() };
        var request = Row(chat, "user", Video, scene.Motion, board.ScopeId, scene.RevisionId, StillDigest, still);
        var render = Row(chat, "assistant", VideoRender, "Clip", board.ScopeId, scene.RevisionId, ClipDigest, clip);
        render.MediaJobId = clip.MediaJobId;
        render.MediaJobKind = "video";
        render.MediaJobState = ChatMediaJobReconciler.Completed;
        chat.Messages.AddRange([request, render]);
        return (request, render);
    }

    private static ChatMessage Row(Conversation chat, string role, string action, string text, string? scope = null,
        string? revision = null, string? digest = null, ChatAttachment? asset = null) => new()
        {
            Role = role, MessageId = Id(), Content = text, CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = revision,
            CharacterReferenceDigest = digest, Attachments = asset is null ? [] : [asset]
        };
    private static ChatAttachment Image(string name) => new()
    {
        Id = Id(), FileName = name, LocalPath = name, SizeBytes = 100, MediaType = "image/png"
    };
    private static ChatAttachment Clone(ChatAttachment image) => JsonSerializer.Deserialize<ChatAttachment>(JsonSerializer.Serialize(image))!;
    private static string Id() => Guid.NewGuid().ToString("N");
}
