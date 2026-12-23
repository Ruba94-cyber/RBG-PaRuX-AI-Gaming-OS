using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Server.Tests.ChatWavNarrationHandoffTests;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardPcmEditTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("legacy-id")]
    [InlineData("restored")]
    [InlineData("duplicate-id")]
    [InlineData("foreign-owner")]
    [InlineData("ambiguous-prior-scope")]
    [InlineData("retired")]
    [InlineData("fork")]
    [InlineData("private")]
    public void The_exact_current_ordinary_narration_is_required_before_any_PCM_edit(string mode)
    {
        var (owner, _, _) = Fixture();
        var target = ChatWavNarrationHandoff.CaptureTarget(owner, 1)!;
        var marker = Marker(owner, target, StoryNarrationWav.Parse(Tone(700)).Receipt(Id()));
        owner.Messages.Add(marker);
        if (mode == "legacy-id") marker.MessageId = null;
        if (mode == "restored") owner.Messages.Add(Marker(owner, target, marker.CharacterStoryNarration!));
        if (mode == "duplicate-id") owner.Messages.Add(new ChatMessage { MessageId = marker.MessageId, Role = "user" });
        if (mode == "foreign-owner") marker.CharacterReferenceOwnerId = Id();
        if (mode == "ambiguous-prior-scope")
        {
            var bad = Marker(owner,target,StoryNarrationWav.Parse(Tone(360)).Receipt(Id()));
            bad.CharacterStoryScopeId = Id();
            owner.Messages.Insert(owner.Messages.IndexOf(marker),bad);
        }
        if (mode == "retired")
            owner.Messages.Add(new ChatMessage { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = StoryClose, Content = "close", CharacterStoryScopeId = target.Scene.ScopeId });
        if (mode == "fork") owner.ParentConversationId = Id();
        if (mode == "private") owner.IsIncognito = true;
        var edit = CaptureNarrationEditIdentity(owner, target.Scene);
        Assert.Equal(mode is "ordinary" or "legacy-id" or "restored", edit is not null);
        if (edit is not null) Assert.Equal(marker.CharacterStoryNarration, edit.Receipt);
    }

    [Fact]
    public void Existing_PCM_edit_dispatch_exits_before_legacy_storage_and_progress_errors_are_transient()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string name) => File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "Services", name + ".cs"));
        string session = Read("ChatSession.StoryNarration");
        string save = session.Split("private async Task SaveStoryNarrationAsync")[1].Split("internal Task<StoryNarrationWav.Audio> ReadStorySpeechValidationSampleAsync")[0];
        int capture = save.IndexOf("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", StringComparison.Ordinal);
        int intake = save.IndexOf("await intake(cts.Token)", StringComparison.Ordinal);
        int guarded = save.IndexOf("await CommitExactStoryboardPcmEditAsync", StringComparison.Ordinal);
        int legacy = save.IndexOf("await StoryNarrationWav.SaveAsync", StringComparison.Ordinal);
        Assert.True(capture >= 0 && intake > capture && guarded > intake && legacy > guarded);
        Assert.Contains("return;", save[guarded..legacy]);
        Assert.Contains("persist: !generated && !editExistingPcm", save);
        int method = save.IndexOf("private async Task<bool> CommitExactStoryboardPcmEditAsync", StringComparison.Ordinal);
        Assert.True(method > legacy);
        string commit = save[method..];
        int held = commit.IndexOf("HoldVerifiedEditSourceAsync", StringComparison.Ordinal);
        int stage = commit.IndexOf("CommitReviewedWaveCopyAsync", StringComparison.Ordinal);
        int recheck = commit.IndexOf("VerifyHeldEditSource", StringComparison.Ordinal);
        int cas = commit.IndexOf("SaveExactStoryboardPcmEdit", StringComparison.Ordinal);
        int publish = commit.IndexOf("owner.Messages.Add(marker)", StringComparison.Ordinal);
        Assert.True(held >= 0 && stage > held && recheck > stage && cas > recheck && publish > cas);
        Assert.DoesNotContain("File.Delete", commit);
        Assert.Contains("HistoryStore.MatchesDeferredStoryboardExport(snapshot)", commit);
        Assert.Contains("PushAsync(snapshot, MaySync)", commit);
        string sync = Read("ConversationSyncClient");
        Assert.Contains("PushAsync(Conversation conversation) => PushAsync(conversation, isCurrent: null)", sync);
        int start = sync.IndexOf("internal async Task PushAsync", StringComparison.Ordinal);
        int captureAttachment = sync.IndexOf(".CaptureConversationAttachmentsAsync", start, StringComparison.Ordinal);
        int send = sync.IndexOf("await Http.SendAsync(req)", captureAttachment, StringComparison.Ordinal);
        const string guard = "isCurrent?.Invoke() == false";
        Assert.Contains(guard, sync[start..captureAttachment]);
        Assert.Contains(guard, sync[captureAttachment..send]);
        Assert.Contains(guard, sync[(sync.LastIndexOf("req.Headers.Add", send, StringComparison.Ordinal))..send]);
    }
}
