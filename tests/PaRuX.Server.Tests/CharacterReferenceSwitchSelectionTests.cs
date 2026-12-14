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
    [Fact]
    public void Existing_command_answers_noops_before_reading_and_keeps_ordinary_switch_path()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("private async Task SendCharacterReferenceSetTurnAsync", StringComparison.Ordinal);
        int noOp = source.IndexOf("source is not null && index == marker.CharacterReferenceIndex", begin, StringComparison.Ordinal);
        int read = source.IndexOf("await CaptureCharacterImageAsync(source)", begin, StringComparison.Ordinal);
        int commit = source.IndexOf("RecordCharacterReferenceSet(marker.Attachments, marker.CharacterReferenceDigests!, index);", begin, StringComparison.Ordinal);
        int notice = source.IndexOf("void ReportUnchanged", begin, StringComparison.Ordinal);
        int end = source.IndexOf("private void ReviewCharacterReferences", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && noOp > begin && read > noOp && commit > read && notice > commit && end > notice);
        Assert.Contains("PublishWholeSceneEditRow(new(owner, ownerId, revision, message, null))", source[notice..end]);
        Assert.DoesNotContain("Persist(", source[notice..end]);
        Assert.DoesNotContain("HistoryStore.Save", source[notice..end]);
    }
}
