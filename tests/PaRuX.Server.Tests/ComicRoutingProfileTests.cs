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

    [Fact]
    public void Independent_workflow_stages_keep_their_previous_default()
    {
        RouteRequest route = GoalResearchLocalStage.BuildRoute(GoalResearchStage.SynthesizeDraft, "Summarize notes.");
        Assert.Equal(AutoIntelligenceProfile.MaxIntelligence, route.AutoProfile);
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("STANDARD", false, true)]
    [InlineData(" standard\r\n", true, true)]
    [InlineData("UNCENSORED", false, false)]
    [InlineData("future lane", false, false)]
    [InlineData("", false, false)]
    [InlineData("STANDARD\nUNCENSORED", false, false)]
    public void Only_absent_or_exact_standard_text_lane_can_use_comic_reasoning(
        string? value, bool includeBom, bool expected)
    {
        string directory = Directory.CreateTempSubdirectory("parux-comic-lane").FullName;
        try
        {
            string path = Path.Combine(directory, "text-profile.txt");
            if (value is not null) File.WriteAllText(path, value, new UTF8Encoding(includeBom));
            Assert.Equal(expected, ComicStoryDraftEndpoints.IsStandardTextLane(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Invalid_utf8_or_an_oversized_saved_lane_does_not_restore_default()
    {
        string directory = Directory.CreateTempSubdirectory("parux-comic-lane").FullName;
        try
        {
            string path = Path.Combine(directory, "text-profile.txt");
            File.WriteAllBytes(path, [0xC0, 0xAF]);
            Assert.False(ComicStoryDraftEndpoints.IsStandardTextLane(path));
            File.WriteAllText(path, "STANDARD" + new string(' ', 128));
            Assert.False(ComicStoryDraftEndpoints.IsStandardTextLane(path));
            File.Delete(path);
            Directory.CreateDirectory(path);
            Assert.False(ComicStoryDraftEndpoints.IsStandardTextLane(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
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
        Assert.Contains("if (!IsStandardTextLane(LocalAiPaths.TextProfileFile)) return null;", endpoint);
        Assert.Contains("choice.Mode == RouteMode.Auto", endpoint);
        Assert.Contains(".RunComicAsync(stage, request.Subject, instruction, prompt, profile,", endpoint);
        Assert.Contains("() => ReadStandardAutomaticProfile() == profile", endpoint);
        Assert.Contains("if (ReadStandardAutomaticProfile() != profile)", endpoint);
        Assert.Contains("BuildRoute(stage, goal, profile)", worker);
        Assert.Contains("profileIsCurrent?.Invoke() != false", worker);
        Assert.Contains("runtime.UsesExternalProvider", worker);
    }
}
