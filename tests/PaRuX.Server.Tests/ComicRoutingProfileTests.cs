using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicRoutingProfileTests
{
    [Theory]
    [InlineData("draft", "responsive")]
    [InlineData("discuss", "balanced")]
    [InlineData("rewrite", "max_intelligence")]
    [InlineData("rewrite", "custom")]
    public void Automatic_comic_uses_the_subject_and_profile_without_changing_the_text_role(
        string operation, string profile)
    {
        GoalResearchStage stage = operation switch
        {
            "draft" => GoalResearchStage.DraftComicStory,
            "discuss" => GoalResearchStage.DiscussComicStory,
            _ => GoalResearchStage.RewriteComicNarrative
        };
        const string request = "Compare two contrasting endings, with detailed image descriptions.";
        RouteRequest route = GoalResearchLocalStage.BuildRoute(stage, request, profile);
        Assert.Equal(RouteMode.Auto, route.Mode);
        Assert.Equal("reasoning", route.TaskType);
        Assert.Equal(request, route.PromptText);
        Assert.Equal(profile, route.AutoProfile);
        Assert.Null(route.Role);
        Assert.Null(route.ExactManagedModelFileName);
    }

    [Theory]
    [InlineData("responsive")]
    [InlineData("balanced")]
    [InlineData("max_intelligence")]
    public void One_panel_uses_a_bounded_standard_route_without_overriding_the_profile(string profile)
    {
        Assert.True(Enum.TryParse<GoalResearchStage>("DiscussComicPanel", out var panel));
        const string question = "What does this panel show?";
        RouteRequest route = GoalResearchLocalStage.BuildRoute(panel, question, profile);
        Assert.Equal(RouteMode.Auto, route.Mode);
        Assert.Equal("standard", route.TaskType);
        Assert.Equal(question, route.PromptText);
        Assert.Equal(profile, route.AutoProfile);
        Assert.Null(route.Role);
        Assert.Null(route.ExactManagedModelFileName);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(
            GoalResearchLocalStage.BuildBody(panel, "model", "Discuss one panel.", question));
        Assert.Equal(1536, body.GetProperty("max_tokens").GetInt32());
        Assert.False(body.GetProperty("stream").GetBoolean());
        var whole = System.Text.Json.JsonSerializer.SerializeToElement(
            GoalResearchLocalStage.BuildBody(GoalResearchStage.DiscussComicStory, "model", "Discuss the story.", question));
        Assert.Equal(2560, whole.GetProperty("max_tokens").GetInt32());
        Assert.Equal(whole.GetProperty("response_format").GetRawText(), body.GetProperty("response_format").GetRawText());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(12)]
    public void Comic_draft_grammar_uses_exact_admitted_panel_count(int count)
    {
        var body = System.Text.Json.JsonSerializer.SerializeToElement(
            GoalResearchLocalStage.BuildBody(GoalResearchStage.DraftComicStory, "model", "Draft a comic.",
                "A lighthouse with a crew of twelve", draftPanelCount: count));
        var panels = body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema")
            .GetProperty("properties").GetProperty("panels");
        Assert.Equal(count, panels.GetProperty("minItems").GetInt32());
        Assert.Equal(count, panels.GetProperty("maxItems").GetInt32());
        var ordinal = panels.GetProperty("items").GetProperty("properties").GetProperty("number");
        Assert.Equal(1, ordinal.GetProperty("minimum").GetInt32());
        Assert.Equal(count, ordinal.GetProperty("maximum").GetInt32());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(13)]
    public void Comic_draft_grammar_rejects_an_unadmitted_panel_count(int? count)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GoalResearchLocalStage.BuildBody(
            GoalResearchStage.DraftComicStory, "model", "Draft a comic.", "A lighthouse",
            draftPanelCount: count));
    }

    [Fact]
    public void Independent_workflow_stages_keep_their_previous_default()
    {
        RouteRequest route = GoalResearchLocalStage.BuildRoute(GoalResearchStage.SynthesizeDraft, "Summarize notes.");
        Assert.Equal(AutoIntelligenceProfile.MaxIntelligence, route.AutoProfile);
    }

    [Theory]
    [InlineData(null, false, "Standard")]
    [InlineData("STANDARD", false, "Standard")]
    [InlineData(" standard\r\n", true, "Standard")]
    [InlineData("UNCENSORED", false, "Alternate")]
    [InlineData(" uncensored\n", true, "Alternate")]
    [InlineData("future lane", false, "Unavailable")]
    [InlineData("", false, "Unavailable")]
    [InlineData("STANDARD\nUNCENSORED", false, "Unavailable")]
    public void Only_absent_or_exact_standard_text_lane_can_use_comic_reasoning(
        string? value, bool includeBom, string expected)
    {
        string directory = Directory.CreateTempSubdirectory("parux-comic-lane").FullName;
        try
        {
            string path = Path.Combine(directory, "text-profile.txt");
            if (value is not null) File.WriteAllText(path, value, new UTF8Encoding(includeBom));
            Assert.Equal(expected, TextProfileWriteFence.ReadTextLane(path).ToString());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(true, "alternate_lane", "alternate_lane")]
    [InlineData(true, "manual_selection", "manual_selection")]
    [InlineData(true, "lane_unavailable", "lane_unavailable")]
    [InlineData(true, "profile_unavailable", "profile_unavailable")]
    [InlineData(true, "routing_changed", "routing_changed")]
    [InlineData(true, "future_reason", null)]
    [InlineData(true, "ALTERNATE_LANE", null)]
    [InlineData(false, "alternate_lane", null)]
    public void Routing_refusal_exposes_only_known_codes_for_the_same_request(bool sameRequest, string reason, string? expected)
    {
        string id = Guid.NewGuid().ToString("N");
        var refusal = new ComicRoutingRefusal(sameRequest ? id : Guid.NewGuid().ToString("N"), reason);
        Assert.Equal(expected, refusal.GetExactReason(id));
    }

    [Fact]
    public void Invalid_utf8_or_an_oversized_saved_lane_does_not_restore_default()
    {
        string directory = Directory.CreateTempSubdirectory("parux-comic-lane").FullName;
        try
        {
            string path = Path.Combine(directory, "text-profile.txt");
            File.WriteAllBytes(path, [0xC0, 0xAF]);
            Assert.Equal(TextProfileWriteFence.TextLane.Unavailable, TextProfileWriteFence.ReadTextLane(path));
            File.WriteAllText(path, "STANDARD" + new string(' ', 128));
            Assert.Equal(TextProfileWriteFence.TextLane.Unavailable, TextProfileWriteFence.ReadTextLane(path));
            File.Delete(path);
            Directory.CreateDirectory(path);
            Assert.Equal(TextProfileWriteFence.TextLane.Unavailable, TextProfileWriteFence.ReadTextLane(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class LinuxLaneMarkerTheoryAttribute : TheoryAttribute
    {
        public LinuxLaneMarkerTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires Linux symlink fixtures; Windows NTFS acceptance is separate.";
        }
    }

    [LinuxLaneMarkerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Linked_lane_marker_is_not_an_owner_selection_or_a_fresh_default(bool targetExists)
    {
        string directory = Directory.CreateTempSubdirectory("parux-comic-lane-link").FullName;
        try
        {
            string marker = Path.Combine(directory, "text-profile.txt");
            string target = Path.Combine(directory, "separate-profile.txt");
            if (targetExists) File.WriteAllText(target, "STANDARD");
            File.CreateSymbolicLink(marker, target);
            Assert.Equal(TextProfileWriteFence.TextLane.Unavailable, TextProfileWriteFence.ReadTextLane(marker));
            if (targetExists) Assert.Equal("STANDARD", File.ReadAllText(target));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Chat_submits_caption_rewrites_to_the_owner_endpoint_without_a_manual_mode_override()
    {
        const string appPath = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, appPath))) root = root.Parent;
        Assert.NotNull(root);
        string app = File.ReadAllText(Path.Combine(root.FullName, appPath));
        Assert.Contains("RequestComicStoryAsync(request, work.Token)", app);
        Assert.Contains("HasForcedNextChatRoute", app);
        Assert.DoesNotContain("GetChatPreferenceAsync", app);
        Assert.DoesNotContain("SetChatPreferenceAsync", app);
        Assert.Contains("request.PanelRevision?.Field == ComicPanelField.Caption ? \"standard\" : \"reasoning\"", app);
        Assert.Contains("ComicRoutingRefusal.ReviewedCaptionUnavailable => T(", app);
        Assert.Contains("ComicRoutingRefusal.ReviewedDescriptionUnavailable => T(", app);
        Assert.Contains("ComicRoutingRefusal.ReviewedPanelDiscussionUnavailable => T(", app);
    }

    [Fact]
    public void Endpoint_binds_the_saved_profile_and_has_no_override_from_the_request()
    {
        const string endpointPath = "src/PaRuX.Server/ComicStoryDraftEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, endpointPath))) root = root.Parent;
        Assert.NotNull(root);
        string endpoint = File.ReadAllText(Path.Combine(root.FullName, endpointPath));
        string worker = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.Server/Workflow/GoalResearchLocalStage.cs"));
        Assert.Contains("ChatRoutingPreferenceStore.GetStrict()", endpoint);
        Assert.Contains("if (refusal != ComicRoutingRefusal.ProfileUnavailable) return null;", endpoint);
        Assert.Contains("choice.Mode == RouteMode.Auto", endpoint);
        Assert.Contains(".RunComicAsync(stage, request.Subject, instruction, prompt, profile!,", endpoint);
        Assert.Contains("ReadStandardAutomaticProfile(out _) == profile && laneWrites.IsCurrent(lane)", endpoint);
        Assert.Contains("AutomaticIsCurrent, context.RequestAborted", endpoint);
        Assert.Contains("if (!AutomaticIsCurrent()) return Refuse(ComicRoutingRefusal.RoutingChanged)", endpoint);
        Assert.Contains("if (!ReviewedIsCurrent()) return Refuse(ComicRoutingRefusal.RoutingChanged)", endpoint);
        Assert.Contains("reviewed is null ? null : LocalAiProcessManager.GetVerifiedTextLaunchBinding()", endpoint);
        Assert.Contains("ReferenceEquals(reviewedLaunch, LocalAiProcessManager.GetVerifiedTextLaunchBinding())", endpoint);
        Assert.Contains("if (reviewedLaunch is not null)", endpoint);
        Assert.Contains("ReferenceEquals(reviewed, ChatRoutingPreferenceStore.ObserveReviewedLocalSelection", endpoint);
        Assert.Contains("CanUseReviewedComicText(stage, refusal)", endpoint);
        Assert.Contains("else if (route is null || !TryAdmit", worker);
        Assert.Contains("int? draftPanelCount = stage == GoalResearchStage.DraftComicStory ? request.PanelCount : null;", endpoint);
        Assert.Contains("ComicStoryDraft.Read(output.Content, request.PanelCount)", endpoint);
        Assert.Contains("BuildBody(stage, alias, systemInstruction, prompt, draftPanelCount)", worker);
        Assert.Contains("BuildRoute(stage, goal, profile)", worker);
        Assert.Contains("profileIsCurrent?.Invoke() != false", worker);
        Assert.Contains("runtime.UsesExternalProvider", worker);
    }
}
