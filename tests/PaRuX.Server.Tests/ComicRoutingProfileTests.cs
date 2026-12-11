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

    [Fact]
    public void Independent_workflow_stages_keep_their_previous_default()
    {
        RouteRequest route = GoalResearchLocalStage.BuildRoute(GoalResearchStage.SynthesizeDraft, "Summarize notes.");
        Assert.Equal(AutoIntelligenceProfile.MaxIntelligence, route.AutoProfile);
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
        Assert.Contains("choice.Mode == RouteMode.Auto", endpoint);
        Assert.Contains(".RunComicAsync(stage, request.Subject, instruction, prompt, profile,", endpoint);
        Assert.Contains("() => ReadAutomaticProfile() == profile", endpoint);
        Assert.Contains("if (ReadAutomaticProfile() != profile)", endpoint);
        Assert.Contains("BuildRoute(stage, goal, profile)", worker);
        Assert.Contains("profileIsCurrent?.Invoke() != false", worker);
        Assert.Contains("runtime.UsesExternalProvider", worker);
    }
}
