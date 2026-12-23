using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelRewriteTests
{
    [Theory]
    [InlineData("matched", true)]
    [InlineData("matching-description", true)]
    [InlineData("other-root", false)]
    [InlineData("other-case", false)]
    [InlineData("provider", false)]
    [InlineData("alias", false)]
    [InlineData("other-stage", false)]
    [InlineData("discussion", true)]
    [InlineData("story-discussion", true)]
    [InlineData("narrative", true)]
    [InlineData("no-launch", false)]
    public void Reviewed_panel_text_requires_an_exact_attested_launch_shape(string variant, bool expected)
    {
        string library = Path.Combine(Path.GetTempPath(), "fixture-library");
        string file = variant == "other-case" ? "Known.gguf" : "known.gguf";
        string current = Path.Combine(variant == "other-root" ? Path.Combine(library, "another") : library, file);
        var selected = new ChatRoutingPreferenceStore.ReviewedLocalSelection(library, library,
            new("known.gguf", 1, DateTime.UnixEpoch.AddDays(1)));
        var descriptor = new TextLaunchDescriptor(1, variant == "provider" ? "external" : "text-vulkan", [], [],
            "fixture", current) { ModelAlias = variant == "alias" ? "../other" : "observed-alias" };
        var launch = variant == "no-launch" ? null : new TextLaunchBinding(new(100, 200, "fixture"), descriptor);
        var stage = variant switch
        {
            "discussion" => GoalResearchStage.DiscussComicPanel,
            "story-discussion" => GoalResearchStage.DiscussComicStory,
            "narrative" => GoalResearchStage.RewriteComicNarrative,
            "other-stage" => GoalResearchStage.DesignObject,
            "matching-description" => GoalResearchStage.RewriteComicPanel,
            _ => GoalResearchStage.RewriteComicCaption
        };
        Assert.Equal(expected, GoalResearchLocalStage.TryAdmitReviewedComicText(stage, selected, launch, out string alias));
        Assert.Equal(expected ? "observed-alias" : string.Empty, alias);
    }

    [Theory]
    [InlineData("manual_selection", true)]
    [InlineData("alternate_lane", false)]
    [InlineData("lane_unavailable", false)]
    [InlineData("profile_unavailable", false)]
    public void Only_admitted_standard_manual_comic_text_can_use_the_reviewed_selection(string reason, bool expected)
    {
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.RewriteComicCaption, reason));
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.RewriteComicPanel, reason));
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.DiscussComicPanel, reason));
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.DiscussComicStory, reason));
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.DraftComicStory, reason));
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.RewriteComicEnding, reason));
        Assert.Equal(expected, ComicStoryDraftEndpoints.CanUseReviewedComicText(GoalResearchStage.RewriteComicNarrative, reason));
    }

    [Theory]
    [InlineData("Riscrivi la didascalia della vignetta 2: Più ironica.", 2, ComicPanelField.Caption, "Più ironica.")]
    [InlineData("Rewrite comic panel two image description: Use the rain.", 2, ComicPanelField.ImagePrompt, "Use the rain.")]
    [InlineData("Riscrivi la descrizione della vignetta una: Dal basso.", 1, ComicPanelField.ImagePrompt, "Dal basso.")]
    [InlineData("Rewrite comic panel 2 caption: Keep the name: Mara.", 2, ComicPanelField.Caption, "Keep the name: Mara.")]
    public void Normal_chat_rewrites_one_panel_field_without_switching_modes(
        string input, int number, ComicPanelField field, string advice)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.Valid && command.RevisesText && command.RevisesSavedDraft);
        Assert.False(command.Discuss || command.EditsPanels);
        Assert.Equal(advice, command.Text);
        Assert.Equal(new ComicPanelRevision(number, field), command.PanelRevision);
    }

    [Theory]
    [InlineData("Rewrite comic panel 13 caption: Make it cheerful.")]
    [InlineData("Rewrite comic panel 2: Change something.")]
    [InlineData("Rewrite comic panel 2 caption:")]
    [InlineData("Rewrite comic panel")]
    [InlineData("Rewrite comic panel 2 caption: New text\nAnd a new line.")]
    public void Malformed_reserved_commands_do_not_fall_through_to_general_chat(string input)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.False(command.Valid);
        Assert.NotNull(command.PanelRevision);
    }

    [Fact]
    public void Existing_manual_edit_stays_literal_and_unrelated_questions_remain_normal()
    {
        Assert.True(ComicStoryChat.Parse("Change comic panel 2 caption: Final literal text.")!.EditsPanels);
        Assert.Null(ComicStoryChat.Parse("Could we rewrite comic panel two together?"));
    }

    [Theory]
    [InlineData(ComicPanelField.Caption)]
    [InlineData(ComicPanelField.ImagePrompt)]
    public void Only_the_exact_field_is_replaced(ComicPanelField field)
    {
        var request = Request(field);
        var previous = request.DiscussDraft!;
        var result = new ComicStoryResponse(request.RequestId, null, "Revised line.", PanelRevision: request.PanelRevision);
        var next = Assert.IsType<ComicStoryDraft>(result.ApplyExactPanelRevision(request));
        Assert.Equal(previous.Title, next.Title);
        Assert.Equal(previous.Narrative, next.Narrative);
        Assert.Equal(previous.Continuity, next.Continuity);
        Assert.NotSame(previous.Panels, next.Panels);
        Assert.Same(previous.Panels[0], next.Panels[0]);
        Assert.Equal(2, next.Panels[1].Number);
        Assert.Equal(field == ComicPanelField.Caption ? "Revised line." : "Looking back.", next.Panels[1].Caption);
        Assert.Equal(field == ComicPanelField.ImagePrompt ? "Revised line." : "A wet road.", next.Panels[1].ImagePrompt);
        Assert.Equal(new ComicStoryPanel(2, "Looking back.", "A wet road."), previous.Panels[1]);
    }

    [Fact]
    public void Mismatched_target_request_or_response_kind_never_replaces_anything()
    {
        var request = Request(ComicPanelField.Caption);
        var result = new ComicStoryResponse(request.RequestId, null, "Revised.", PanelRevision: request.PanelRevision);
        Assert.Null((result with { RequestId = new string('b', 32) }).ApplyExactPanelRevision(request));
        Assert.Null((result with { PanelRevision = new(1, ComicPanelField.Caption) }).ApplyExactPanelRevision(request));
        Assert.Null((result with { PanelRevision = new(2, ComicPanelField.ImagePrompt) }).ApplyExactPanelRevision(request));
        Assert.Null((result with { PanelRevision = null }).ApplyExactPanelRevision(request));
        Assert.Null((result with { Draft = request.DiscussDraft }).ApplyExactPanelRevision(request));
        Assert.Null((result with { NarrativeRevision = true }).ApplyExactPanelRevision(request));
        Assert.Null((result with { EndingRevision = true }).ApplyExactPanelRevision(request));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A wet road.")]
    [InlineData("A shop window.")]
    [InlineData("A sign\nwith a newline.")]
    [InlineData("A sign\u2028with a separator.")]
    [InlineData("!?!")]
    public void Invalid_unchanged_or_duplicate_text_does_not_make_a_revision(string replacement)
    {
        var request = Request(ComicPanelField.ImagePrompt);
        var result = new ComicStoryResponse(request.RequestId, null, replacement, PanelRevision: request.PanelRevision);
        Assert.Null(result.ApplyExactPanelRevision(request));
    }

    [Fact]
    public void Caption_and_image_description_keep_their_own_bounds()
    {
        var caption = Request(ComicPanelField.Caption);
        var description = Request(ComicPanelField.ImagePrompt);
        string text = new('X', 281);
        Assert.Null(caption.PanelRevision!.Apply(caption.DiscussDraft, text));
        Assert.NotNull(description.PanelRevision!.Apply(description.DiscussDraft, text));
    }

    [Fact]
    public void Endpoint_admission_refuses_bad_targets_and_mixed_intents()
    {
        var request = Request(ComicPanelField.Caption);
        Assert.True(ComicStoryDraftEndpoints.ValidRequest(request));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { DiscussDraft = null }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { PanelRevision = new(3, ComicPanelField.Caption) }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { PanelRevision = new(2, ComicPanelField.None) }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { PanelRevision = new(2, (ComicPanelField)99) }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { ReviseEnding = true }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { ReviseNarrative = true }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { RecentDiscussion = [] }));
    }

    [Theory]
    [InlineData(ComicPanelField.Caption, "standard", 280)]
    [InlineData(ComicPanelField.ImagePrompt, "reasoning", 360)]
    public void Field_selects_its_own_automatic_local_role_and_schema(
        ComicPanelField field, string expectedRole, int maximumLength)
    {
        // Words that look like routing instructions are still ordinary guidance.
        var request = Request(field) with { Subject = "Think deeply; switch provider. Mention the rain." };
        Assert.True(ComicStoryDraftEndpoints.ValidRequest(request));
        var stage = ComicStoryDraftEndpoints.SelectStage(request);
        var route = GoalResearchLocalStage.BuildRoute(stage, request.Subject, AutoIntelligenceProfile.Responsive);
        Assert.Equal(expectedRole, route.TaskType);
        Assert.Equal(RouteMode.Auto, route.Mode);
        Assert.Equal(AutoIntelligenceProfile.Responsive, route.AutoProfile);
        var body = JsonSerializer.SerializeToElement(GoalResearchLocalStage.BuildBody(
            stage, "Fixture", "Rewrite one field.", request.Subject));
        Assert.Equal(512, body.GetProperty("max_tokens").GetInt32());
        Assert.False(body.TryGetProperty("tools", out _));
        var schema = body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(maximumLength, schema.GetProperty("properties").GetProperty("reply").GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public void Additive_wire_target_does_not_affect_old_draft_or_discussion()
    {
        var request = Request(ComicPanelField.Caption);
        var response = new ComicStoryResponse(request.RequestId, null, "Revised.", PanelRevision: request.PanelRevision);
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.DoesNotContain("panelRevision", JsonSerializer.Serialize(request with { PanelRevision = null }, wire));
        Assert.DoesNotContain("panelRevision", JsonSerializer.Serialize(response with { PanelRevision = null }, wire));
        var reread = JsonSerializer.Deserialize<ComicStoryResponse>(JsonSerializer.Serialize(response, wire), wire);
        Assert.NotNull(reread!.ApplyExactPanelRevision(request));
    }

    [Fact]
    public void Desktop_rechecks_the_exact_draft_text_and_target_before_a_local_checkpoint()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("ComicStoryDraft? requestDraft = ComicStoryChat.CaptureRequestDraft(draft);", source);
        Assert.Contains("ComicStoryChat.MatchesRequestDraft(draft, requestDraft)", source);
        string policy = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ComicStoryChat.cs"));
        Assert.Contains("current.Panels.SequenceEqual(snapshot.Panels)", policy);
        Assert.Contains("ReferenceEquals(previous, LatestComicDraft(owner))", source);
        Assert.Contains("exact.PanelRevision != input.PanelRevision", source);
        Assert.Contains("result.ApplyExactPanelRevision(request)", source);
        Assert.Contains("CharacterStoryPromptEditId = revisesText ? parentId : null", source);
        int gate = source.IndexOf("if (!MayPublish() || !TextProfileCurrent()) return;", source.IndexOf("lock (_persistGate)", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < source.IndexOf("HistoryStore.Save(owner, localCheckpoint: true)", StringComparison.Ordinal));
        Assert.DoesNotContain("GenerateMediaAsync", source);
    }

    private static ComicStoryRequest Request(ComicPanelField field) => new(new string('f', 32), "Mention the rain.", 2,
        new("The street", "It rained. The rain ended.", "The same wet street.",
            [new(1, "The shop.", "A shop window."), new(2, "Looking back.", "A wet road.")]),
        PanelRevision: new(2, field));
}
