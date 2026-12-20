using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelSplitTests
{
    private static readonly ComicPanelSplit.Edit Edit = new(2, "Footprints appear", "The keeper follows", "Close-up of the trail.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bilingual_explicit_composer_revises_current_draft_locally(bool italian)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(Edit.Command(italian)));
        Assert.True(command.Valid);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.Discuss);
        Assert.Equal(Edit, command.SplitPanel);
        Assert.Null(ComicStoryChat.Parse("Can we discuss how to split a story?"));
    }

    [Theory]
    [InlineData("Split comic panel 2: First | Second")]
    [InlineData("Split comic panel 2: First | FIRST | New image")]
    [InlineData("Split comic panel 2: First | Second | New | image")]
    [InlineData("Split comic panel 13: First | Second | New image")]
    [InlineData("Split comic panel 2: First | Second | New image\n")]
    [InlineData("Dividi la vignetta 2 del fumetto: Primo | Secondo | Nuova\u2028immagine")]
    public void Malformed_explicit_request_does_not_fall_through(string input)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.False(command.Valid);
        Assert.NotNull(command.SplitPanel);
    }

    [Fact]
    public void First_visual_and_other_beats_are_preserved_with_exact_new_captions()
    {
        var draft = Draft();
        var result = Assert.IsType<ComicStoryDraft>(ComicPanelSplit.Prepare(draft, Edit));
        Assert.Equal(draft.Title, result.Title);
        Assert.Equal(draft.Narrative, result.Narrative);
        Assert.Equal(draft.Continuity, result.Continuity);
        Assert.Equal(draft.Panels[0], result.Panels[0]);
        Assert.Equal(new ComicStoryPanel(2, Edit.FirstCaption, draft.Panels[1].ImagePrompt), result.Panels[1]);
        Assert.Equal(new ComicStoryPanel(3, Edit.SecondCaption, Edit.NewImagePrompt), result.Panels[2]);
        Assert.Equal(draft.Panels[2] with { Number = 4 }, result.Panels[3]);
        Assert.Equal(3, draft.Panels.Length);
        Assert.False(ComicDraftRevisionShape.Matches(draft, result));
        Assert.Null(ComicPanelSplit.Prepare(draft, Edit with { NewImagePrompt = draft.Panels[1].ImagePrompt }));
        Assert.Null(ComicPanelSplit.Prepare(draft, Edit with { FirstCaption = new string('A', 281) }));
        Assert.Null(ComicPanelSplit.Prepare(draft with { Panels = Enumerable.Range(1, 12)
            .Select(i => new ComicStoryPanel(i, "Caption " + i, "Prompt " + i)).ToArray() }, Edit));
    }

    [Fact]
    public void Reopened_revision_has_exact_predecessor_and_explicit_restore_suffix()
    {
        var source = Saved();
        var candidate = Clone(source);
        var (request, split) = Stage(candidate, Edit.Command(false), ComicPanelSplit.FromSaved(source, source.Messages[0].MessageId!, Edit)!);
        Assert.True(ComicPanelSplit.MatchesSuffix(candidate, source, source.Messages[0].MessageId!, Edit,
            request.MessageId!, split.MessageId!));
        var reopened = Clone(candidate);
        var predecessor = ComicPreviousDraft.ResolveMarker(reopened, reopened.Messages[^1], requireUnchangedPinEvent: true);
        Assert.Same(reopened.Messages[0], predecessor);
        var restored = Clone(reopened);
        var (undo, revision) = Stage(restored, "Restore previous comic draft text.", predecessor!.ComicStory!);
        Assert.True(ComicPanelSplit.MatchesRestoreSuffix(restored, reopened, split.MessageId!, undo.MessageId!, revision.MessageId!));
        Assert.Equal(source.Messages[0].ComicStory!.Panels, Clone(restored).Messages[^1].ComicStory!.Panels);
    }

    [Theory]
    [InlineData("different chat")]
    [InlineData("source interrupted")]
    [InlineData("source attached")]
    [InlineData("revision attached")]
    [InlineData("tampered text")]
    [InlineData("hidden extra edit")]
    [InlineData("pin changed")]
    [InlineData("duplicate ordinal identity")]
    public void Unproven_split_never_qualifies_for_exact_restore(string problem)
    {
        var source = Saved();
        var candidate = Clone(source);
        var (request, revision) = Stage(candidate, Edit.Command(false), ComicPanelSplit.FromSaved(source, source.Messages[0].MessageId!, Edit)!);
        switch (problem)
        {
            case "different chat": candidate.Id = Guid.NewGuid().ToString("N"); break;
            case "source interrupted": candidate.Messages[0].IsStreaming = true; break;
            case "source attached": candidate.Messages[0].Attachments.Add(new()); break;
            case "revision attached": revision.Attachments.Add(new()); break;
            case "tampered text": request.Content = Edit.Command(false).Replace(Edit.SecondCaption, "Another caption"); break;
            case "hidden extra edit": revision.ComicStory = revision.ComicStory! with { Narrative = "A totally different story." }; break;
            case "pin changed": candidate.Messages.Insert(1, new() { Role = "user", CharacterReferenceAction = ChatCharacterReferencePolicy.Clear, CharacterReferenceOwnerId = candidate.Id }); break;
            case "duplicate ordinal identity": candidate.Messages.Insert(1, new() { Role = "user", MessageId = candidate.Messages[0].MessageId!.ToUpperInvariant() }); break;
        }
        Assert.Null(ComicPreviousDraft.ResolveMarker(candidate, revision, requireUnchangedPinEvent: false));
    }

    private static ComicStoryDraft Draft() => new("Island", "The keeper returns. The lantern is lit.", "Same keeper and island.",
        [new(1, "The lantern shines", "A yellow lantern."), new(2, "Footprints", "Footprints on the sand."),
        new(3, "The keeper goes home", "A wooden cottage.")]);

    private static Conversation Saved()
    {
        var owner = new Conversation { Title = "Island" };
        owner.Messages.Add(new() { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
            CharacterReferenceOwnerId = owner.Id, ComicStory = Draft() });
        return owner;
    }

    private static (ChatMessage Request, ChatMessage Revision) Stage(Conversation owner, string command, ComicStoryDraft update)
    {
        var prior = owner.Messages[^1];
        var request = new ChatMessage { Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = command,
            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion, CharacterReferenceOwnerId = owner.Id };
        var revision = new ChatMessage { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), ComicStory = update,
            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft, CharacterReferenceOwnerId = owner.Id,
            CharacterStoryPromptEditId = prior.MessageId };
        owner.Messages.AddRange([request, revision]);
        return (request, revision);
    }

    private static Conversation Clone(Conversation source) =>
        JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(source))!;
}
