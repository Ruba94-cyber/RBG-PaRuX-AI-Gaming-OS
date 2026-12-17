using System.Reflection;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardUnverifiedRecoveryTests
{
    private const string Detail = "Saved clip cannot be verified. No result was attached or restarted.";
    private const string Unconfirmed = "storyboard-video-unconfirmed";

    [Theory]
    [InlineData("reply-both")]
    [InlineData("reply-scene")]
    [InlineData("reply-incomplete-scope")]
    [InlineData("request-scene")]
    [InlineData("request-incomplete-scope")]
    public void Reopened_story_video_never_reattaches_or_offers_generic_retry(string binding)
    {
        var (chat, request, reply) = Pair();
        switch (binding)
        {
            case "reply-both": reply.CharacterStoryScopeId = "scope"; reply.CharacterStorySceneId = "scene"; break;
            case "reply-scene": reply.CharacterStorySceneId = "scene"; break;
            case "reply-incomplete-scope": reply.CharacterStoryScopeId = ""; break;
            case "request-scene": request.CharacterStorySceneId = "scene"; break;
            case "request-incomplete-scope": request.CharacterStoryScopeId = ""; break;
        }
        // An existing artifact with the same ID is not an output SHA receipt.
        reply.Attachments.Add(new ChatAttachment { Id = "staged", MediaJobId = reply.MediaJobId, MediaType = "video/mp4" });
        reply.Attachments.Add(new ChatAttachment { Id = "prior", MediaJobId = "independent", MediaType = "image/png" });
        reply.MediaProgressPercent = 73;
        reply.MediaEtaSeconds = 45;
        var snapshot = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var reopened = snapshot.Messages.Last();
        var staged = reopened.Attachments[0];
        Assert.False(AllowsGenericReattach(snapshot, reopened));
        Assert.True(MarkUnconfirmed(snapshot, reopened));
        Assert.False(MarkUnconfirmed(snapshot, reopened)); // repeated reopen cannot re-settle
        Assert.Equal(Unconfirmed, reopened.MediaJobState);
        Assert.Equal("exact-existing-job", reopened.MediaJobId);
        Assert.Equal("video", reopened.MediaJobKind);
        Assert.Equal(73, reopened.MediaProgressPercent);
        Assert.Null(reopened.MediaEtaSeconds);
        Assert.Equal("Saved storyboard run.", reopened.Content);
        Assert.Same(staged, reopened.Attachments[0]);
        Assert.Equal(new[] { "staged", "prior" }, reopened.Attachments.Select(a => a.Id));

        reopened.MediaChainVideoPending = true; // an unrelated stale flag must not re-enable generic Retry
        var ui = ChatMediaJobReconciler.Present(reopened);
        Assert.False(ui.ShowProgress);
        Assert.False(ui.ShowRetry);
        Assert.Equal(Detail, ui.CancelledText);
        Assert.Null(ChatMediaRetryPlanner.Plan(snapshot.Messages, reopened));
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(snapshot, reopened, 64 * 1024).Plan);
        Assert.Equal(ChatMediaReconcileAction.None, ChatMediaJobReconciler.Reconcile(reopened,
            new MediaJobStatus { Id = reopened.MediaJobId!, Type = "video", Status = "completed", Asset = new() { MediaType = "video/mp4" } }, true));
        Assert.Equal(Unconfirmed, reopened.MediaJobState);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("unscoped-character")]
    [InlineData("different-owner-request")]
    [InlineData("nonadjacent-request")]
    [InlineData("wrong-request-action")]
    public void Generic_video_does_not_inherit_scope_from_a_different_row(string binding)
    {
        var (chat, request, reply) = Pair();
        switch (binding)
        {
            case "ordinary": request.CharacterStoryScopeId = "scope"; reply.CharacterReferenceAction = null; break;
            case "different-owner-request": request.CharacterStoryScopeId = "scope"; request.CharacterReferenceOwnerId = "other"; break;
            case "nonadjacent-request":
                request.CharacterStoryScopeId = "scope";
                chat.Messages.Insert(1, new ChatMessage { Role = "assistant" });
                break;
            case "wrong-request-action": request.CharacterStoryScopeId = "scope"; request.CharacterReferenceAction = "notice"; break;
        }
        Assert.False(MarkUnconfirmed(chat, reply));
        Assert.True(AllowsGenericReattach(chat, reply));
        Assert.Equal(ChatMediaReconcileAction.AttachAsset, ChatMediaJobReconciler.Reconcile(reply,
            new MediaJobStatus { Id = reply.MediaJobId!, Type = "video", Status = "completed", Asset = new() { MediaType = "video/mp4" } }, true));
        Assert.Equal("exact-existing-job", reply.MediaJobId);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void Genuine_scoped_settled_failure_or_cancellation_keeps_existing_retry_behavior(string state)
    {
        var (chat, request, reply) = Pair();
        request.CharacterStoryScopeId = reply.CharacterStoryScopeId = "scope";
        reply.MediaJobState = state;
        reply.MediaJobError = "Existing result";
        Assert.False(MarkUnconfirmed(chat, reply));
        Assert.True(ChatCharacterReferencePolicy.CanRecoverMedia(chat, reply));
        Assert.True(ChatMediaJobReconciler.Present(reply).ShowRetry);
        Assert.Equal("Existing result", reply.MediaJobError);
        Assert.Equal(state, reply.MediaJobState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Foreign_or_incognito_receipt_is_never_mutated_or_reattached(bool incognito)
    {
        var (chat, request, reply) = Pair();
        request.CharacterStoryScopeId = reply.CharacterStoryScopeId = "scope";
        if (incognito) chat.IsIncognito = true;
        else reply.CharacterReferenceOwnerId = "foreign";
        Assert.False(MarkUnconfirmed(chat, reply));
        Assert.False(AllowsGenericReattach(chat, reply));
        Assert.Equal(ChatMediaJobReconciler.Running, reply.MediaJobState);
    }

    [Fact]
    public void Admission_and_async_dispatch_fence_precede_generic_ports()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.MediaRecovery.cs"));
        int reconcile = source.IndexOf("public void ReconcileMediaJobs", StringComparison.Ordinal);
        int mark = source.IndexOf("TryMarkUnconfirmedStoryboardVideo(owner, m", reconcile, StringComparison.Ordinal);
        int worker = source.IndexOf("Task.Run(() => ReattachAsync", reconcile, StringComparison.Ordinal);
        Assert.True(0 <= reconcile && reconcile < mark && mark < worker);
        Assert.Contains("NotifyMediaChanged(m);\n                    continue;", source[mark..worker]);
        Assert.Contains("PersistConversation(owner, localCheckpoint: false)", source[worker..]);
        string ports = source[source.IndexOf("private async Task ReattachAsync(", worker, StringComparison.Ordinal)..];
        foreach (string operation in new[] { "await PaRuXServerController.Current.EnsureRunningAsync", "await MediaJobClient.Current.TryGetStatusAsync",
            "await MediaJobClient.Current.AttachAsync", "FinishAttachedAsset(m, asset)", "FinishAttachedAsset(m, job!.Asset!)" })
        {
            int start = ports.IndexOf(operation, StringComparison.Ordinal);
            Assert.True(start > 0);
            Assert.Contains("MayReattach()", ports[..start][^Math.Min(start, 260)..]);
        }
    }

    // Reflection lets the same fixture establish the exact pre-change behavior.
    private static bool AllowsGenericReattach(Conversation chat, ChatMessage reply) =>
        Invoke("CanReattachPersistedMedia", [chat, reply]) ?? ChatCharacterReferencePolicy.CanRecoverMedia(chat, reply);
    private static bool MarkUnconfirmed(Conversation chat, ChatMessage reply) =>
        Invoke("TryMarkUnconfirmedStoryboardVideo", [chat, reply, Detail]) ?? false;
    private static bool? Invoke(string method, object[] args) =>
        (bool?)typeof(ChatCharacterReferencePolicy).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, args);

    private static (Conversation Chat, ChatMessage Request, ChatMessage Reply) Pair()
    {
        var chat = new Conversation();
        var request = new ChatMessage { Role = "user", Content = "Animate the still", CharacterReferenceAction = ChatCharacterReferencePolicy.Video,
            CharacterReferenceOwnerId = chat.Id };
        var reply = new ChatMessage { Role = "assistant", Content = "Saved storyboard run.", CharacterReferenceAction = ChatCharacterReferencePolicy.VideoRender,
            CharacterReferenceOwnerId = chat.Id, MediaJobState = ChatMediaJobReconciler.Running, MediaJobKind = "video", MediaJobId = "exact-existing-job" };
        chat.Messages.Add(request);
        chat.Messages.Add(reply);
        return (chat, request, reply);
    }
}
