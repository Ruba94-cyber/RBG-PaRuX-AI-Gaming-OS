using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftPrerequisiteTests
{
    [Fact]
    public void Reports_direct_inputs_in_literal_consumption_order_and_indirect_in_draft_order()
    {
        WorkflowStepTemplate[] draft = [Row(), Row(), Row(0), Row(1, 0), Row(3, 0, 2), Row(4)];
        var reviewed = WorkflowStepEditor.InspectDraftPrerequisites(draft, 4, draft[4])!;
        Assert.Equal(new[] { 3, 0, 2 }, reviewed.Direct);
        Assert.Equal(new[] { 1 }, reviewed.IndirectOnly);
        Assert.Equal(new[] { 3, 0, 2 }, draft[4].DependsOnStepIndexes);
        draft[4].DependsOnStepIndexes = [2, 0];
        Assert.Equal(new[] { 3, 0, 2 }, reviewed.Direct);
        var refreshed = WorkflowStepEditor.InspectDraftPrerequisites(draft, 4, draft[4])!;
        Assert.Equal(new[] { 2, 0 }, refreshed.Direct);
        Assert.Empty(refreshed.IndirectOnly);
    }

    [Fact]
    public void A_root_has_no_prerequisites_even_when_later_cards_depend_on_it()
    {
        WorkflowStepTemplate[] draft = [Row(), Row(0)];
        var reviewed = WorkflowStepEditor.InspectDraftPrerequisites(draft, 0, draft[0])!;
        Assert.Empty(reviewed.Direct);
        Assert.Empty(reviewed.IndirectOnly);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("forward")]
    [InlineData("alias")]
    [InlineData("different-card")]
    public void Unproven_draft_graph_never_gives_a_partial_answer(string problem)
    {
        WorkflowStepTemplate[] draft = [Row(), Row(0), Row(1)];
        WorkflowStepTemplate expected = draft[1];
        switch (problem)
        {
            case "duplicate": draft[2].DependsOnStepIndexes = [0, 0]; break;
            case "forward": draft[1].DependsOnStepIndexes = [2]; break;
            case "alias": draft[2] = draft[0]; break;
            case "different-card": draft[1] = Row(0); break;
        }
        Assert.Null(WorkflowStepEditor.InspectDraftPrerequisites(draft, 1, expected));
    }

    [Fact]
    public void Native_view_reuses_the_existing_read_only_inspection_and_refresh()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("var inspectImpact = new Button", StringComparison.Ordinal);
        int end = view.IndexOf("var remove = new Button", Math.Max(0, start), StringComparison.Ordinal);
        string review = view[start..end];
        // 1490a16ef: the view captures one connection review, which is built on the same prerequisite inspection.
        Assert.Contains("WorkflowStepEditor.CaptureDraftConnections(steps, index, step)", review);
        Assert.Contains("if (connectionReview is not { } review)", review);
        Assert.Contains("review.Prerequisites.Direct", review);
        Assert.Contains("review.Prerequisites.IndirectOnly", review);
        Assert.Contains("InspectDraftPrerequisites(steps, index, expected) is not { } prerequisites) return null;",
            File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/WorkflowStepEditor.cs")));
        Assert.Contains("refreshDependencyImpact = RefreshImpact;", review);
        Assert.DoesNotContain("SaveAsync", review);
        Assert.DoesNotContain("RunAsync", review);
    }

    private static WorkflowStepTemplate Row(params int[] edges) => new() { DependsOnStepIndexes = [.. edges] };
}
