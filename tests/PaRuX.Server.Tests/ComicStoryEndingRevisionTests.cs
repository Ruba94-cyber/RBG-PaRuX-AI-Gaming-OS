using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryEndingRevisionTests
{
    [Theory]
    [InlineData("Riscrivi il finale del fumetto: Fallo tornare a casa.", "Fallo tornare a casa.")]
    [InlineData("Rewrite the comic ending: Keep the lantern alight.", "Keep the lantern alight.")]
    public void Explicit_bilingual_turn_sets_revision_not_discussion(string input, string guidance)
    {
        Assert.Equal(new ComicStoryCommand(guidance, 0, Discuss: false, Valid: true, ReviseEnding: true), ComicStoryChat.Parse(input));
        Assert.False(ComicStoryChat.Parse("Riscrivi il finale del fumetto: ")!.Valid);
        Assert.Null(ComicStoryChat.Parse("Can we rewrite the comic ending together?"));
    }

    [Fact]
    public void Rewrites_only_the_final_sentence_and_retains_exact_previous_panels()
    {
        const string opening = "Una ragazza torna sull’isola.  Il faro è spento da anni. ";
        var previous = Draft(opening + "Il portone si chiude.");
        var revision = Assert.IsType<ComicStoryDraft>(previous.RewriteEnding("La ragazza riaccende il faro."));
        Assert.Equal(opening + "La ragazza riaccende il faro.", revision.Narrative);
        Assert.Equal(opening + "Il portone si chiude.", previous.Narrative);
        Assert.Equal(previous.Title, revision.Title);
        Assert.Equal(previous.Continuity, revision.Continuity);
        Assert.Equal(previous.Panels, revision.Panels);
        Assert.NotSame(previous.Panels, revision.Panels);
        Assert.Same(previous.Panels[0], revision.Panels[0]);
    }

    [Theory]
    [InlineData("The keeper waits at the shore.")]
    [InlineData("The keeper calls Dr. Reed.")]
    [InlineData("The lighthouse flashes... Then night falls.")]
    [InlineData("The keeper wakes. «Torno a casa».")]
    public void Ambiguous_or_missing_sentence_boundary_refuses(string narrative)
    {
        Assert.False(Draft(narrative).HasEditableEnding);
        Assert.Null(Draft(narrative).RewriteEnding("The keeper returns."));
    }

    [Fact]
    public void Rejected_output_cannot_replace_prose_or_masquerade_as_a_new_draft()
    {
        var draft = Draft("There was a light. The sea turned calm.");
        foreach (string replacement in new[] { "", "The lighthouse reopens", "She waits. She leaves.", "She waits!She leaves.", "The sea turned calm.",
            new string('X', ComicStoryDraft.MaximumEndingLength) + ".", "a second line\nUnexpected." })
            Assert.Null(draft.RewriteEnding(replacement));
        Assert.DoesNotContain("HasEditableEnding", JsonSerializer.Serialize(draft));
        Assert.NotNull(draft.RewriteEnding("Does the light return?"));
    }

    [Fact]
    public void Additive_revision_wire_flags_do_not_change_old_draft_or_discussion()
    {
        var request = new ComicStoryRequest(new string('f', 32), "Test story", 2);
        var response = new ComicStoryResponse(request.RequestId, null, "reply");
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.DoesNotContain("reviseEnding", JsonSerializer.Serialize(request, wire));
        Assert.DoesNotContain("endingRevision", JsonSerializer.Serialize(response, wire));
        Assert.Contains("reviseEnding", JsonSerializer.Serialize(request with { ReviseEnding = true }, wire));
        Assert.Contains("endingRevision", JsonSerializer.Serialize(response with { EndingRevision = true }, wire));
        Assert.False(Draft("The keeper woke. She looks around without an ending").HasEditableEnding);
    }

    [Fact]
    public void Desktop_binds_revision_to_exact_parent_and_requires_core_ack()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("previous.MessageId == parentId", source);
        Assert.Contains("ReferenceEquals(previous, LatestComicDraft(owner))", source);
        Assert.Contains("ReferenceEquals(draft, previous.ComicStory)", source);
        Assert.Contains("CharacterStoryPromptEditId = revisesText ? parentId : null", source);
        Assert.Contains("exact.EndingRevision != input.ReviseEnding || exact.NarrativeRevision != input.ReviseNarrative", source);
        Assert.Contains("draft!.RewriteEnding(result.Reply)", source);
        Assert.Contains("if (!MayPublish()) return;", source);
        Assert.DoesNotContain("GenerateMediaAsync", source);
    }

    [Fact]
    public void Ending_only_stage_keeps_routing_profile_with_a_distinct_bounded_grammar()
    {
        Assert.True(Enum.TryParse<GoalResearchStage>("RewriteComicEnding", out var ending));
        var route = GoalResearchLocalStage.BuildRoute(ending, "Keep the lantern alight.", AutoIntelligenceProfile.Responsive);
        Assert.Equal("reasoning", route.TaskType);
        Assert.Equal(AutoIntelligenceProfile.Responsive, route.AutoProfile);
        var body = JsonSerializer.SerializeToElement(GoalResearchLocalStage.BuildBody(ending, "fixture", "Ending only.", "Keep the lantern alight."));
        var grammar = body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
        Assert.Equal(ComicStoryDraft.MaximumEndingLength, grammar.GetProperty("properties").GetProperty("reply").GetProperty("maxLength").GetInt32());
        Assert.False(grammar.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(1024, body.GetProperty("max_tokens").GetInt32());
        var discussion = JsonSerializer.SerializeToElement(GoalResearchLocalStage.BuildBody(
            GoalResearchStage.DiscussComicStory, "fixture", "Discussion.", "Why is it dark?"));
        Assert.Equal(1600, discussion.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema")
            .GetProperty("properties").GetProperty("reply").GetProperty("maxLength").GetInt32());
    }

    private static ComicStoryDraft Draft(string prose) => new("Island", prose, "Same lighthouse and keeper.",
        [new(1, "A light", "A yellow lantern."), new(2, "Footprints", "Footprints on the sand.")]);
}
