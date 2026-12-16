using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowScheduledDraftIdeaWiringTests
{
    private static string ReadView()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
    }

    [Fact]
    public void Opening_and_checked_run_use_separate_collections_for_numbered_draft_ideas()
    {
        string view = ReadView();
        Assert.Contains("var result = target ?? savedAtOpeningPanel;", view);
        Assert.Contains("target is null ? \"SavedAtOpening\" : \"ExactRunResult\"", view);
        Assert.Contains("RenderResultContent(previousCollection, reviewableDraft);", view);
        Assert.Contains("RenderResultContent(collection, result.Draft, resultPanel);", view);
        Assert.Contains("resultPanel.Children.Clear();", view);
    }

    [Fact]
    public void Idea_evidence_stays_with_its_read_only_numbered_card()
    {
        string view = ReadView();
        int start = view.IndexOf("private static void AddDraftResult(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string body = view[start..view.IndexOf("private async Task ManageGoalSchedulePhoneAsync(", start, StringComparison.Ordinal)];
        string cards = body[body.IndexOf("foreach (var idea in ideas)", StringComparison.Ordinal)..];
        Assert.Contains("ordinal++", cards);
        Assert.Contains("Content = details", cards);
        Assert.Contains("IsExpanded = false", cards);
        Assert.Contains("observation + \"_DraftIdea_\" + ordinal", cards);
        Assert.Contains("void AddIdea(string value) => AddSavedResultLine(details, value);", cards);
        Assert.Contains("AddIdea(GoalResearchSavedCollectionPresenter.PresentSavedCitation(draft, collection, id, approvedHosts, italian));", cards);
        Assert.Contains("AddIdea(idea.Idea", cards);
        Assert.Contains("post.Hook", cards);
        Assert.DoesNotContain("WorkflowClient", body);
        Assert.DoesNotContain(".Click +=", body);
    }
}
