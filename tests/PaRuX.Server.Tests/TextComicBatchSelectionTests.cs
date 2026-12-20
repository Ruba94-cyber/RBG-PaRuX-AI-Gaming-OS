using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class TextComicBatchSelectionTests
{
    private static string Id() => Guid.NewGuid().ToString("N");
    private static readonly (string Title, string Motion)[] Inputs = [("Sea", "Move left"), ("Shore", "Hold")];

    private static (Conversation Owner, ChatMessage Root, ChatMessage Latest) Fixture()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Existing|A dark pier|Static"));
        var draft = new ComicStoryDraft("Comic", "It begins. It ends.", "Blue tones",
            [new(1, "One", "Cloudy sky"), new(2, "Two", "Ocean at dawn"), new(3, "Three", "Sunlit rocks")]);
        ChatMessage root = AddDraft(owner, draft);
        ChatMessage latest = AddDraft(owner, draft with { Title = "Revised comic" }, root.MessageId);
        return (owner, root, latest);
    }

    [Fact]
    public void Exact_unpinned_batch_previews_only_selected_contiguous_descriptions_and_motion()
    {
        var (owner, _, latest) = Fixture();
        var proof = Assert.IsType<TextComicBatchSelection>(TextComicBatchSelection.Prepare(owner, new(2, 3), Inputs));
        Assert.Equal(latest.MessageId, proof.ComicRevisionId);
        Assert.Equal(ReadTextStoryboard(owner).Active!.ScopeId, proof.ScopeId);
        Assert.True(proof.MatchesPredecessor(owner));
        Assert.Equal(new[] { "Sea|Ocean at dawn|Move left", "Shore|Sunlit rocks|Hold" }, proof.Review.Entries.Select(x => x.Fields));
        string a = Id(), b = Id();
        var scenes = proof.ExpectedScenes([a, b])!;
        Assert.Equal(ReadTextStoryboard(owner).Active!.Scenes[0], scenes[0]);
        Assert.Equal(new Scene(a,a,"Sea","Ocean at dawn","Move left"), scenes[1]);
        Assert.Equal(new Scene(b,b,"Shore","Sunlit rocks","Hold"), scenes[2]);
        Assert.Null(proof.ExpectedScenes([a, a]));
        Assert.Null(proof.ExpectedScenes([proof.ScopeId, b]));
        Assert.Single(ReadTextStoryboard(owner).Active!.Scenes);
        Assert.Null(ReadStoryboard(owner));
    }

    [Fact]
    public void Unpinned_review_preserves_order_through_independent_reopen()
    {
        var (owner, _, _) = Fixture();
        var selection = ComicStoryboardBridge.AppendPanelsFromComposer("Add comic panels 3, 1 as storyboard scenes")!.Value;
        Assert.Equal(new[] { 3, 1 }, TextComicBatchSelection.PreviewPanels(owner, selection)!.Select(panel => panel.Number));
        var proof = Assert.IsType<TextComicBatchSelection>(TextComicBatchSelection.Prepare(owner, selection, Inputs));
        Assert.Equal(new[] { "Sea|Sunlit rocks|Move left", "Shore|Cloudy sky|Hold" }, proof.Review.Entries.Select(x => x.Fields));
        var saved = System.Text.Json.JsonSerializer.Deserialize<Conversation>(System.Text.Json.JsonSerializer.Serialize(owner))!;
        Assert.True(proof.MatchesPredecessor(saved));
        Assert.Equal(new[] { "Sunlit rocks", "Cloudy sky" }, proof.ExpectedScenes([Id(), Id()])!.Skip(1).Select(scene => scene.Still));
    }

    [Fact]
    public void Matches_independent_saved_value_and_exact_reopened_activation()
    {
        var (owner, _, _) = Fixture();
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        var proof = Assert.IsType<TextComicBatchSelection>(TextComicBatchSelection.Prepare(owner, new(2,3), Inputs));
        var saved = System.Text.Json.JsonSerializer.Deserialize<Conversation>(System.Text.Json.JsonSerializer.Serialize(owner))!;
        Assert.NotNull(proof.ActivationId);
        Assert.True(proof.MatchesPredecessor(saved));
        saved.Messages.Add(new ChatMessage { Role = "assistant", MessageId = Id(), Content = "Later result" });
        Assert.False(proof.MatchesPredecessor(saved));
    }

    [Theory]
    [InlineData("pinned-parent")]
    [InlineData("ambiguous-parent")]
    [InlineData("cycle")]
    [InlineData("foreign-parent")]
    [InlineData("missing-parent")]
    [InlineData("pin-added")]
    [InlineData("alien-scope")]
    [InlineData("ambiguous-board")]
    public void Refuses_incompatible_or_ambiguous_history_without_falling_back(string change)
    {
        var (owner, root, latest) = Fixture();
        switch (change)
        {
            case "pinned-parent": root.CharacterReferenceDigest = new string('a', 64); break;
            case "ambiguous-parent": AddDraft(owner, root.ComicStory!, root.MessageId).MessageId = root.MessageId; break;
            case "cycle": root.CharacterStoryPromptEditId = latest.MessageId; break;
            case "foreign-parent": root.CharacterReferenceOwnerId = Id(); break;
            case "missing-parent": latest.CharacterStoryPromptEditId = Id(); break;
            case "pin-added": owner.Messages.Add(new ChatMessage { MessageId = Id(), Role = "user",
                CharacterReferenceAction = Pin, CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = new string('a', 64) }); break;
            case "alien-scope": root.CharacterStoryScopeId = Id(); break;
            case "ambiguous-board": owner.Messages.Add(new ChatMessage { MessageId = ReadTextStoryboard(owner).Active!.ScopeId }); break;
        }
        Assert.Null(TextComicBatchSelection.Prepare(owner, new(2, 3), Inputs));
    }

    [Theory]
    [InlineData("new-revision")]
    [InlineData("in-place-revision")]
    [InlineData("ancestor-edited")]
    [InlineData("scene-edited")]
    [InlineData("close-reopen")]
    [InlineData("pin-added")]
    public void Later_mutation_retires_frozen_preview(string change)
    {
        var (owner, root, latest) = Fixture();
        var proof = Assert.IsType<TextComicBatchSelection>(TextComicBatchSelection.Prepare(owner, new(2, 3), Inputs));
        switch (change)
        {
            case "new-revision": AddDraft(owner, latest.ComicStory!, latest.MessageId); break;
            case "in-place-revision": latest.ComicStory!.Panels[1] = new(2, "Two", "Replacement"); break;
            case "ancestor-edited": root.ComicStory = root.ComicStory! with { Title = "Different ancestor" }; break;
            case "scene-edited": Apply(owner, new("edit", "Existing|A new pier|Static",1)); break;
            case "close-reopen": Apply(owner,new("plan-close","")); Apply(owner,new("plan-reopen","")); break;
            case "pin-added": owner.Messages.Add(new ChatMessage { MessageId = Id(), Role = "user",
                CharacterReferenceAction = Pin, CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = new string('a',64) }); break;
        }
        Assert.False(proof.MatchesPredecessor(owner));
        Assert.Equal("Ocean at dawn", proof.Review.Entries[0].Panel.ImagePrompt);
    }

    [Fact]
    public void Refuses_to_guess_motion_truncate_description_or_accept_unbounded_range()
    {
        var (owner, _, latest) = Fixture();
        Assert.Null(TextComicBatchSelection.Prepare(owner, new(2, 3), [("Sea", "Move left"), ("Shore", "")]));
        Assert.Null(TextComicBatchSelection.Prepare(owner, new(3, 2), Inputs));
        latest.ComicStory!.Panels[1] = new(2, "Two", "Ocean | at dawn");
        Assert.Null(TextComicBatchSelection.Prepare(owner, new(2, 3), Inputs));
    }

    private static ChatMessage AddDraft(Conversation owner, ComicStoryDraft draft, string? parent = null)
    {
        var message = new ChatMessage { MessageId = Id(), Role = "assistant", CharacterReferenceAction = StoryComicDraft,
            CharacterReferenceOwnerId = owner.Id, CharacterStoryPromptEditId = parent, ComicStory = draft };
        owner.Messages.Add(message);
        return message;
    }

    private static void Apply(Conversation owner, StoryCommand command)
    {
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, command, Id()));
        owner.Messages.Add(review.Marker);
    }
}
