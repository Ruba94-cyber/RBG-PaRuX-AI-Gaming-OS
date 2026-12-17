using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class CharacterReferenceSwitchSelectionTests
{
    internal static readonly string First = new('a', 64);
    internal static readonly string Second = new('b', 64);

    internal static (Conversation Owner, ChatMessage Marker) Fixture(string? lifecycle = null)
    {
        var owner = new Conversation();
        var marker = new ChatMessage
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = Pin,
            CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = First,
            CharacterReferenceDigests = [First, Second], CharacterReferenceIndex = 1,
            Attachments =
            [
                new() { LocalPath = "front.png", FileName = "front.png", MediaType = "image/png", SizeBytes = 80 },
                new() { LocalPath = "side.png", FileName = "side.png", MediaType = "image/png", SizeBytes = 80 }
            ]
        };
        owner.Messages.Add(marker);
        if (lifecycle is "active" or "closed")
        {
            string scope = Guid.NewGuid().ToString("N");
            owner.Messages.Add(new() { Role = "user", CharacterReferenceAction = StoryStart,
                CharacterReferenceOwnerId = owner.Id, MessageId = scope, Content = "Lighthouse" });
            owner.Messages.Add(new() { Role = "user", CharacterReferenceAction = StoryScene,
                CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = scope, MessageId = Guid.NewGuid().ToString("N"),
                Content = "Porch | Dawn | Pan" });
            if (lifecycle == "closed")
                owner.Messages.Add(new() { Role = "user", CharacterReferenceAction = StoryClose,
                    CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = scope, MessageId = Guid.NewGuid().ToString("N"),
                    Content = "close" });
        }
        return (owner, marker);
    }

    [Fact]
    public void Alternate_reference_does_not_invalidate_an_exact_closed_board_that_can_be_reopened()
    {
        var (owner, marker) = Fixture("closed");
        Assert.Null(ReadStoryboard(owner));
        var closed = PrepareStoryboardReopen(owner);
        Assert.NotNull(closed);
        Assert.Same(marker, CurrentReferenceSet(owner));
        Assert.False(MaySwitchReferenceSet(owner, marker));
        Assert.NotNull(PrepareStoryboardReopen(owner));
    }

    [Fact]
    public void Before_storyboard_a_genuinely_distinct_saved_reference_remains_selectable()
    {
        var (owner, marker) = Fixture();
        Assert.True(MaySwitchReferenceSet(owner, marker));
        var alternate = SelectStoredReference(marker, "2", 1024);
        var current = SelectStoredReference(marker, "1", 1024);
        Assert.Equal((marker.Attachments[1].Id, Second, 2), (alternate.Image?.Id, alternate.Digest, alternate.Index));
        Assert.Equal((marker.Attachments[0].Id, First, 1), (current.Image?.Id, current.Digest, current.Index));
    }
    [Theory]
    [InlineData("order")]
    [InlineData("same metadata replacement")]
    [InlineData("digest")]
    [InlineData("invalid duplicate")]
    [InlineData("another active reference")]
    public void Reviewed_target_rejects_changed_order_identity_digest_or_selection(string change)
    {
        var (owner, marker) = Fixture();
        var review = Assert.IsType<StoredReferenceSwitch>(CaptureStoredReferenceSwitch(owner, marker, 2, 1024));
        Assert.Equal(marker.Attachments[1].Id, review.Selected.Id);
        Assert.True(review.Matches(owner));
        switch (change)
        {
            case "order":
                marker.Attachments.Reverse();
                marker.CharacterReferenceDigests!.Reverse();
                marker.CharacterReferenceIndex = 2;
                break;
            case "same metadata replacement":
                marker.Attachments[1] = review.Selected.CopyAttachment();
                break;
            case "digest":
                marker.CharacterReferenceDigests![1] = new string('c', 64);
                break;
            case "invalid duplicate":
                marker.Attachments[0].Id = marker.Attachments[1].Id;
                break;
            default:
                marker.CharacterReferenceIndex = 2;
                marker.CharacterReferenceDigest = Second;
                break;
        }
        Assert.False(review.Matches(owner));
    }

    [Fact]
    public void Closed_or_active_story_and_noop_never_admit_a_new_reference_marker()
    {
        foreach (string lifecycle in new[] { "closed", "active" })
        {
            var (owner, marker) = Fixture(lifecycle);
            Assert.Null(CaptureStoredReferenceSwitch(owner, marker, 2, 1024));
        }
        var (chat, current) = Fixture();
        Assert.Null(CaptureStoredReferenceSwitch(chat, current, 1, 1024));
    }

    [Fact]
    public void Existing_command_answers_noops_before_reading_and_switches_only_after_a_held_lease_checkpoint()
    {
        string source = Read("ChatSession.cs");
        int begin = source.IndexOf("private async Task SendCharacterReferenceSetTurnAsync", StringComparison.Ordinal);
        int noOp = source.IndexOf("source is not null && index == marker.CharacterReferenceIndex", begin, StringComparison.Ordinal);
        int guard = source.IndexOf("!ChatCharacterReferencePolicy.MaySwitchReferenceSet(owner, marker)", noOp, StringComparison.Ordinal);
        int checkpoint = source.IndexOf("await TrySaveStoredCharacterReferenceSwitchAsync(owner, marker, index, revision)", guard, StringComparison.Ordinal);
        int notice = source.IndexOf("void ReportUnchanged", checkpoint, StringComparison.Ordinal);
        int end = source.IndexOf("private void ReviewCharacterReferences", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && noOp > begin && guard > noOp && checkpoint > guard && notice > checkpoint && end > notice);
        Assert.Contains("The active reference did not change", source[checkpoint..notice]);
        Assert.Contains("PublishWholeSceneEditRow(new(owner, ownerId, revision, message, null))", source[notice..end]);
        Assert.DoesNotContain("Persist(", source[notice..end]);
        Assert.DoesNotContain("HistoryStore.Save", source[notice..end]);

        string file = Read("ChatSession.CharacterViewerPin.cs");
        string method = file.Split("TrySaveStoredCharacterReferenceSwitchAsync", StringSplitOptions.None)[1]
            .Split("TryPinCharacterImageAsync", StringSplitOptions.None)[0];
        Assert.Contains("ConversationRevision == visit", method);
        Assert.Contains("ConversationChanged += Retire", method);
        Assert.Contains("gaming.StateChanged += RetireForGaming", method);
        Assert.Contains("review.Matches(owner)", method);
        Assert.Contains("using FileStream sourceLease = ChatCharacterReferencePolicy.OpenViewerPinSource", method);
        Assert.Contains("CaptureViewerPinDigestAsync(", method);
        Assert.Contains("string.Equals(digest, review.Selected.Digest", method);
        Assert.Contains("owner.Messages.Remove(notice); owner.Messages.Remove(pin);", method);
        Assert.True(method.IndexOf("saved = HistoryStore.Save(owner, localCheckpoint);", StringComparison.Ordinal)
            < method.IndexOf("MessageAdded?.Invoke(pin);", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("unselected tail", true)]
    [InlineData("reordered", false)]
    [InlineData("removed", false)]
    [InlineData("same metadata replacement", false)]
    [InlineData("modified size", false)]
    [InlineData("modified path", false)]
    [InlineData("duplicate id", false)]
    public void Initial_set_review_owns_only_its_exact_ordered_original_inputs(string change, bool expected)
    {
        var (_, marker) = Fixture();
        var input = marker.Attachments;
        var review = Assert.IsType<IncomingReferenceSet>(CaptureIncomingReferenceSet("2,1", input, 1024));
        Assert.Equal("side.png", review.Entries[0].Snapshot.FileName);
        Assert.Equal("front.png", review.Entries[1].Snapshot.FileName);
        switch (change)
        {
            case "unselected tail": input.Add(new()); break;
            case "reordered": input.Reverse(); break;
            case "removed": input.RemoveAt(0); break;
            case "same metadata replacement": input[1] = review.Entries[0].Snapshot; break;
            case "modified size": input[1].SizeBytes++; break;
            case "modified path": input[1].LocalPath = "another.png"; break;
            case "duplicate id": input[0].Id = input[1].Id; break;
        }
        Assert.Equal(expected, review.Matches("2,1", input, 1024));
        if (change == "duplicate id")
            Assert.Null(CaptureIncomingReferenceSet("2,1", input, 1024));
    }

    [Fact]
    public void Initial_set_confirmation_follows_save_and_failed_save_rolls_back_only_its_candidate()
    {
        string router = Read("ChatSession.cs");
        Assert.Contains("await PinAttachedCharacterSetAsync(owner, prompt, input);", router);
        const string signature = "private async Task PinAttachedCharacterSetAsync";
        string intake = Read("ChatSession.CharacterAttachmentPin.cs");
        int begin = intake.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string method = intake[begin..];
        Assert.DoesNotContain("RecordCharacterReferenceSet(", router);
        Assert.Contains("ConversationRevision == visit", method);
        Assert.Contains("!owner.IsIncognito", method);
        Assert.Contains("!HasPin(owner) && ReferenceEquals(observed, ReferenceEvent())", method);
        Assert.Contains("ConversationChanged += Retire", method);
        Assert.Contains("gaming.StateChanged += RetireForGaming", method);
        Assert.Contains("review.Matches(prompt, input, limit)", method);
        int addLease = method.IndexOf("leases.Add(lease);", StringComparison.Ordinal);
        int guardedRead = method.IndexOf("await CaptureViewerPinDigestAsync(lease, source, limit, lifetime.Token)", StringComparison.Ordinal);
        int write = method.IndexOf("saved = HistoryStore.Save(owner, localCheckpoint);", StringComparison.Ordinal);
        int emit = method.IndexOf("MessageAdded?.Invoke(pin);", StringComparison.Ordinal);
        int release = method.IndexOf("foreach (FileStream lease in leases) lease.Dispose();", StringComparison.Ordinal);
        Assert.True(addLease >= 0 && guardedRead > addLease && write > guardedRead && emit > write && release > emit);
        string acceptance = method[write..emit];
        Assert.Contains("owner.Messages.Remove(notice);", acceptance);
        Assert.Contains("owner.Messages.Remove(pin);", acceptance);
        Assert.Contains("owner.Title = previousTitle;", acceptance);
        Assert.Contains("owner.ProjectId = previousProject;", acceptance);
        Assert.Contains("No reference was changed.", acceptance);
        Assert.DoesNotContain("Persist();", method);
    }

    private static string Read(string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Services", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
