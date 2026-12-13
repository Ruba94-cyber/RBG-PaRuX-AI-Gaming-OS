using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicProseRevisionTests
{
    [Theory]
    [InlineData("Rielabora il racconto del fumetto: Rendilo più ironico.", "Rendilo più ironico.")]
    [InlineData("Riscrivi il racconto del fumetto: Da un altro punto di vista.", "Da un altro punto di vista.")]
    [InlineData("Rewrite the comic story text: Make it more playful.", "Make it more playful.")]
    public void Explicit_rewrite_is_text_revision_not_a_discussion_or_new_story(string input, string guidance)
    {
        Assert.Equal(new ComicStoryCommand(guidance, 0, Discuss: false, Valid: true, ReviseNarrative: true),
            ComicStoryChat.Parse(input));
        Assert.False(ComicStoryChat.Parse("Rielabora il racconto del fumetto")!.Valid);
        Assert.False(ComicStoryChat.Parse("Rewrite the comic story text:")!.Valid);
    }

    [Fact]
    public void A_whole_revision_preserves_title_continuity_order_panels_and_previous_story()
    {
        var original = Fixture();
        string previous = original.Narrative;
        var draft = Assert.IsType<ComicStoryDraft>(original.RewriteNarrative("The cat flipped the switch. The moon called to complain."));
        Assert.Equal("The cat flipped the switch. The moon called to complain.", draft.Narrative);
        Assert.Equal(previous, original.Narrative);
        Assert.Equal((original.Title, original.Continuity), (draft.Title, draft.Continuity));
        Assert.Equal(original.Panels, draft.Panels);
        Assert.NotSame(original.Panels, draft.Panels);
        Assert.Same(original.Panels[1], draft.Panels[1]);
    }

    [Fact]
    public void Bad_or_identical_prose_cannot_become_a_revised_draft()
    {
        var draft = Fixture();
        foreach (string text in new[] { "", "?!", " Only white margins.", "A paragraph\nAnother.", draft.Narrative,
            new string('A', ComicStoryDraft.MaximumNarrativeLength + 1) })
            Assert.Null(draft.RewriteNarrative(text));
        Assert.NotNull(draft.RewriteNarrative(new('A', ComicStoryDraft.MaximumNarrativeLength)));
    }

    [Fact]
    public void Ending_only_prompt_excludes_titles_panel_fields_and_discussion_history()
    {
        ComicStoryDraft draft = Fixture();
        using var rendered = JsonDocument.Parse(ComicStoryDraftEndpoints.BuildProseRevisionPrompt("Make it funny.", draft));
        Assert.Equal(new[] { "guidance", "narrative", "continuity" },
            rendered.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal("Make it funny.", rendered.RootElement.GetProperty("guidance").GetString());
        Assert.Equal(draft.Narrative, rendered.RootElement.GetProperty("narrative").GetString());
        Assert.Equal(draft.Continuity, rendered.RootElement.GetProperty("continuity").GetString());
    }

    [Fact]
    public void Whole_narrative_rewrite_sees_ordered_scene_captions_but_no_image_descriptions()
    {
        ComicStoryDraft draft = Fixture();
        string prompt = ComicStoryDraftEndpoints.BuildProseRevisionPrompt("Keep what happened.", draft, includeOrderedCaptions: true);
        using var rendered = JsonDocument.Parse(prompt);
        Assert.Equal(new[] { "guidance", "narrative", "continuity", "captions" },
            rendered.RootElement.EnumerateObject().Select(property => property.Name));
        var captions = rendered.RootElement.GetProperty("captions").EnumerateArray().ToArray();
        Assert.Equal(draft.Panels.Select(panel => (panel.Number, panel.Caption)),
            captions.Select(p => (p.GetProperty("number").GetInt32(), p.GetProperty("caption").GetString()!)));
        Assert.All(captions, p => Assert.Equal(2, p.EnumerateObject().Count()));
        Assert.All(draft.Panels, p => Assert.DoesNotContain(p.ImagePrompt, prompt));
        Assert.DoesNotContain(draft.Title, prompt);
    }

    [Fact]
    public void Narrative_rewrite_retains_the_exact_text_limits_and_no_tools_contract()
    {
        using var request = JsonDocument.Parse(JsonSerializer.Serialize(GoalResearchLocalStage.BuildBody(
            GoalResearchStage.RewriteComicNarrative, "model", "Rewrite prose.", "local context")));
        Assert.Equal(2560, request.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(ComicStoryDraft.MaximumNarrativeLength, request.RootElement
            .GetProperty("response_format").GetProperty("json_schema").GetProperty("schema")
            .GetProperty("properties").GetProperty("reply").GetProperty("maxLength").GetInt32());
        Assert.False(request.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public void Earlier_wire_shape_is_kept_and_prose_revision_cannot_take_discussion_context()
    {
        var plain = new ComicStoryRequest(Guid.NewGuid().ToString("N"), "Make it funny", 2, Fixture());
        Assert.DoesNotContain("ReviseNarrative", JsonSerializer.Serialize(plain));
        var whole = plain with { ReviseNarrative = true };
        Assert.Contains("\"ReviseNarrative\":true", JsonSerializer.Serialize(whole));
        Assert.False((whole with { RecentDiscussion = [new("Question", "Reply")] }).HasValidRecentDiscussion());
        Assert.DoesNotContain("NarrativeRevision", JsonSerializer.Serialize(new ComicStoryResponse(plain.RequestId, null, "Discussion")));
        Assert.Contains("\"NarrativeRevision\":true", JsonSerializer.Serialize(new ComicStoryResponse(plain.RequestId, null, "A new story.", NarrativeRevision: true)));
    }

    [Fact]
    public void Desktop_requires_correlated_reply_and_keeps_exact_active_parent_before_publish()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("exact?.RequestId != input.RequestId", source);
        Assert.Contains("exact.NarrativeRevision != input.ReviseNarrative", source);
        Assert.Contains("exact.Draft is null && input.DiscussDraft?.RewriteNarrative(exact.Reply)", source);
        Assert.Contains("ReferenceEquals(draft, previous.ComicStory)", source);
        Assert.Contains("ReferenceEquals(previous, LatestComicDraft(owner))", source);
        Assert.Contains("currentImage?.LocalPath == pinnedImage?.LocalPath", source);
        Assert.Contains("currentDigest == digest", source);
        Assert.Contains("CharacterStoryPromptEditId = revisesText ? parentId : null", source);
        Assert.Contains("They may no longer fit the revised story.", source);
        Assert.DoesNotContain("GenerateMedia", source);
    }

    private static ComicStoryDraft Fixture() => new("Night shift", "The lamp failed. The ship returned anyway.", "Same green lantern.",
        [new(1, "The lantern goes dark.", "A dark harbor."), new(2, "The ship returns.", "A small ship at dawn.")]);
}
