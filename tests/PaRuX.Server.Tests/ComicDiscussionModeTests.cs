using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicDiscussionModeTests
{
    [Theory]
    [InlineData("Parliamo del fumetto", "Fine discussione fumetto")]
    [InlineData("Discuss the comic story", "End comic discussion")]
    public void Exact_bare_control_phrases_are_not_one_off_or_ordinary_turns(string enter, string exit)
    {
        Assert.Equal(ComicDiscussionControl.Enter, ComicStoryChat.DiscussionControl(enter));
        Assert.Equal(ComicDiscussionControl.Exit, ComicStoryChat.DiscussionControl(exit));
        Assert.Equal(ComicDiscussionControl.None, ComicStoryChat.DiscussionControl(enter + ": a question"));
        Assert.Equal(ComicDiscussionControl.None, ComicStoryChat.DiscussionControl("A comic follow-up?"));
    }

    [Fact]
    public void A_different_view_conversation_draft_reference_or_owner_is_not_admitted()
    {
        var owner = new Conversation();
        var draft = Draft();
        var pin = Message(owner, draft);
        var message = Message(owner, draft);
        message.CharacterStoryLifecycleParentId = "pin id";
        message.CharacterReferenceDigest = "fixture digest";
        var scope = new ComicDiscussionMode(owner, message, draft, pin, "pin id", "fixture digest");
        Assert.True(scope.Matches(owner, message, pin, "pin id", "fixture digest"));
        Assert.False(scope.Matches(new Conversation { Id = owner.Id }, message, pin, "pin id", "fixture digest"));
        Assert.False(scope.Matches(owner, Message(owner, draft), pin, "pin id", "fixture digest"));
        Assert.False(scope.Matches(owner, message, null, "pin id", "fixture digest"));
        Assert.False(scope.Matches(owner, message, pin, "pin id", "changed"));
        message.ComicStory = Draft();
        Assert.False(scope.Matches(owner, message, pin, "pin id", "fixture digest"));
        message.ComicStory = draft;
        owner.IsIncognito = true;
        Assert.False(scope.Matches(owner, message, pin, "pin id", "fixture digest"));
    }

    [Fact]
    public void Only_the_last_three_accepted_pairs_are_carried_and_a_fresh_mode_has_none()
    {
        var owner = new Conversation();
        var draft = Draft();
        var message = Message(owner, draft);
        var mode = new ComicDiscussionMode(owner, message, draft, null, null, null);
        for (int i = 1; i <= 4; i++) mode.Remember($"Question {i}", $"Reply {i}");
        mode.Remember("invalid\nquestion", "Reply");
        Assert.Equal(new[] { "Question 2", "Question 3", "Question 4" }, mode.Recent().Select(x => x.Question));
        Assert.Empty(new ComicDiscussionMode(owner, message, draft, null, null, null).Recent());
        var ordinary = new ComicStoryRequest(Guid.NewGuid().ToString("N"), "Question", 1, draft);
        Assert.DoesNotContain("RecentDiscussion", JsonSerializer.Serialize(ordinary));
        Assert.True((ordinary with { RecentDiscussion = mode.Recent() }).HasValidRecentDiscussion());
        Assert.False((ordinary with { RecentDiscussion = mode.Recent(), ReviseEnding = true }).HasValidRecentDiscussion());
        Assert.False((ordinary with { RecentDiscussion = mode.Recent(), DiscussDraft = null }).HasValidRecentDiscussion());
        Assert.False((ordinary with { RecentDiscussion = [.. mode.Recent(), new("One more", "Reply")] }).HasValidRecentDiscussion());
    }

    private static ComicStoryDraft Draft() => new("Lighthouse", "The sea rises. The light returns.", "A yellow lamp.",
        [new(1, "Morning light", "A dawn lighthouse.")]);

    private static ChatMessage Message(Conversation owner, ComicStoryDraft draft) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        CharacterReferenceOwnerId = owner.Id,
        ComicStory = draft
    };
}
