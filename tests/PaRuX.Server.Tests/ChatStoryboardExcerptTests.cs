using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardExcerptTests
{
    [Theory]
    [InlineData("current", true)]
    [InlineData("private", false)]
    [InlineData("fork", false)]
    [InlineData("historical", false)]
    [InlineData("legacy", false)]
    [InlineData("other-owner", false)]
    [InlineData("bad-digest", false)]
    public void Excerpt_requires_current_ordinary_root_owner_and_exact_retained_clip(string scenario, bool eligible)
    {
        static string Id() => Guid.NewGuid().ToString("N");
        var chat = new Conversation();
        var clip = new ChatAttachment { Id = Id(), MediaType = "video/mp4", SizeBytes = 100 };
        var receipt = new ChatCharacterReferencePolicy.SceneClipReceipt(1, Id(), Id(), Id(), "video/mp4", 100,
            new string('A', 64), new string('B', 64));
        var exact = new ChatCharacterReferencePolicy.StoryClipPreview(chat.Id, Id(), null, receipt, clip, clip.Id,
            "fixture.mp4", "fixture.mp4", RenderRowId: Id());
        switch (scenario)
        {
            case "private": chat.IsIncognito = true; break;
            case "fork": chat.ParentMessageId = Id(); break;
            case "historical": exact = exact with { PreviousEdit = Id() }; break;
            case "legacy": exact = exact with { RenderRowId = null }; break;
            case "other-owner": exact = exact with { OwnerId = Id() }; break;
            case "bad-digest": exact = exact with { Receipt = receipt with { Sha256 = new string('G', 64) } }; break;
        }
        Assert.Equal(eligible, ChatStoryboardExcerpt.Eligible(chat, exact));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 1, true)]
    [InlineData(0, 1, false)]
    [InlineData(1, 0, false)]
    [InlineData(2, 1, false)]
    public void Output_requires_exact_reviewed_dimensions_and_preserves_a_known_single_audio_track_or_silence(
        int sourceTracks, int outputTracks, bool allowed)
    {
        var request = new ChatVideoClipRequest(new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)), false, TimeSpan.FromSeconds(4));
        Assert.Equal(allowed, ChatStoryboardExcerpt.MatchesSource(request, TimeSpan.FromSeconds(4), 640, 352, sourceTracks)
            && ChatStoryboardExcerpt.MatchesOutput(request, TimeSpan.FromSeconds(1), 1024, 640, 352, 640, 352, outputTracks, sourceTracks));
        Assert.False(ChatStoryboardExcerpt.MatchesSource(request with { RemoveAudio = true }, TimeSpan.FromSeconds(4), 640, 352, sourceTracks));
        Assert.False(ChatStoryboardExcerpt.MatchesOutput(request, TimeSpan.FromSeconds(1), 1024, 352, 640, 640, 352, outputTracks, sourceTracks));
    }
}
