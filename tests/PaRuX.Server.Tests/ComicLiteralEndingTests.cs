using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicLiteralEndingTests
{
    [Theory]
    [InlineData("Replace the comic ending: The keeper returns.", true)]
    [InlineData("Sostituisci il finale del fumetto: Il custode torna.", true)]
    [InlineData("Replace the comic ending", false)]
    [InlineData("Replace the comic ending: ", false)]
    [InlineData("Sostituisci il finale del fumetto: Torna. Riparte.", false)]
    [InlineData("Replace the comic ending: The keeper\u2028returns.", false)]
    public void Literal_command_does_not_admit_a_model_request(string text, bool valid)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.Equal(valid, command.Valid);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.RevisesText);
        Assert.False(command.Discuss);
    }

    private const string Ending = "The keeper returns.";
    private const string Opening = "The tide falls.  ";
    private static ComicStoryDraft Draft() => new("Lighthouse", Opening + "The harbor falls quiet.", "The same lighthouse.",
        [new(1, "Low tide", "A tide line."), new(2, "All quiet", "Still boats.")]);

    [Fact]
    public void Replaces_only_the_final_sentence_and_only_with_a_different_sentence()
    {
        var draft = Draft();
        var updated = Assert.IsType<ComicStoryDraft>(ComicEndingReplacement.Prepare(draft, Ending));
        Assert.Equal(Opening + Ending, updated.Narrative);
        Assert.Equal("The tide falls.  The harbor falls quiet.", draft.Narrative);
        Assert.Equal(draft.Title, updated.Title);
        Assert.Equal(draft.Continuity, updated.Continuity);
        Assert.Equal(draft.Panels, updated.Panels);
        Assert.NotSame(draft.Panels, updated.Panels);
        Assert.Null(ComicEndingReplacement.Prepare(draft, "The harbor falls quiet."));
        Assert.Null(ComicEndingReplacement.Prepare(draft with { Narrative = "The harbor falls quiet." }, Ending));
        Assert.Null(ComicEndingReplacement.Prepare(draft with { Narrative = "The keeper calls Dr. Reed." }, Ending));
        Assert.Null(ComicEndingReplacement.Prepare(draft, "The" + new string('x', 480) + "."));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("wrong request", false)]
    [InlineData("changed panel", false)]
    [InlineData("extra media", false)]
    [InlineData("different reference", false)]
    [InlineData("same id alias", false)]
    [InlineData("newer predecessor", false)]
    [InlineData("other chat", false)]
    [InlineData("private predecessor", false)]
    public void Saved_suffix_accepts_only_the_exact_story_text_edit(string variation, bool accepted)
    {
        string priorId = new('a', 32), requestId = new('b', 32), revisionId = new('c', 32);
        var prior = new Conversation();
        prior.Messages.Add(new ChatMessage {Role = "assistant", MessageId = priorId, CharacterReferenceOwnerId = prior.Id,
            CharacterReferenceAction = StoryComicDraft, ComicStory = Draft(), Attachments = [new() {FileName = "earlier.png"}]});
        var candidate = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(prior))!;
        var request = new ChatMessage {Role = "user", MessageId = requestId, CharacterReferenceOwnerId = candidate.Id,
            CharacterReferenceAction = StoryComicDiscussion, Content = "Replace the comic ending: " + Ending};
        var revision = new ChatMessage {Role = "assistant", MessageId = revisionId, CharacterReferenceOwnerId = candidate.Id,
            CharacterReferenceAction = StoryComicDraft, CharacterStoryPromptEditId = priorId,
            ComicStory = Draft().RewriteEnding(Ending)};
        candidate.Messages.Add(request);
        candidate.Messages.Add(revision);
        switch (variation)
        {
            case "wrong request": request.Content = "Replace the comic ending: The lamp glows."; break;
            case "changed panel": revision.ComicStory!.Panels[1] = revision.ComicStory.Panels[1] with { Caption = "Changed" }; break;
            case "extra media": revision.Attachments.Add(new() { FileName = "new.png" }); break;
            case "different reference": revision.CharacterStoryLifecycleParentId = Guid.NewGuid().ToString("N"); break;
            case "same id alias": prior.Messages.Add(new ChatMessage { Role = "user", MessageId = priorId.ToUpperInvariant() }); break;
            case "newer predecessor": prior.Messages.Add(new ChatMessage { Role = "assistant", ComicStory = Draft(), MessageId = new string('d', 32),
                CharacterReferenceOwnerId = prior.Id, CharacterReferenceAction = StoryComicDraft }); break;
            case "other chat": prior.Id = Guid.NewGuid().ToString("N"); break;
            case "private predecessor": prior.IsIncognito = true; break;
        }
        Assert.Equal(accepted, ComicEndingReplacement.MatchesSuffix(candidate, prior, priorId, Ending, requestId, revisionId));
        Assert.Single(prior.Messages[0].Attachments);
        Assert.Equal(Draft().Narrative, prior.Messages[0].ComicStory!.Narrative);
    }
}
