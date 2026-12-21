using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDownstreamImpactTests
{
    [Fact]
    public void Direct_and_indirect_only_are_disjoint_and_ordered()
    {
        WorkflowStepTemplate[] steps = [Row(), Row(0), Row(0, 1), Row(2, 1), Row(), Row(4), Row(5, 3)];
        int[][] original = steps.Select(row => row.DependsOnStepIndexes.ToArray()).ToArray();

        var review = WorkflowStepEditor.InspectDownstreamImpact(steps, 0, steps[0]);

        Assert.NotNull(review);
        Assert.Equal(new[] { 1, 2 }, review.Direct);
        Assert.Equal(new[] { 3, 6 }, review.IndirectOnly);
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i], steps[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Current_unsaved_edits_can_remove_one_path_without_hiding_another()
    {
        WorkflowStepTemplate[] steps = [Row(), Row(0), Row(0), Row(1, 2)];
        steps[1].DependsOnStepIndexes.Clear();

        var review = WorkflowStepEditor.InspectDownstreamImpact(steps, 0, steps[0]);

        Assert.NotNull(review);
        Assert.Equal(new[] { 2 }, review.Direct);
        Assert.Equal(new[] { 3 }, review.IndirectOnly);
        steps[2].DependsOnStepIndexes.Clear();
        var refreshed = WorkflowStepEditor.InspectDownstreamImpact(steps, 0, steps[0]);
        Assert.NotNull(refreshed);
        Assert.Empty(refreshed.Direct);
        Assert.Empty(refreshed.IndirectOnly);
    }

    [Fact]
    public void Chain_reaches_the_last_valid_card_without_reading_unrelated_input()
    {
        WorkflowStepTemplate[] steps = Enumerable.Range(0, 64)
            .Select(index => index == 0 ? Row() : Row(index - 1)).ToArray();

        var review = WorkflowStepEditor.InspectDownstreamImpact(steps, 0, steps[0]);

        Assert.NotNull(review);
        Assert.Equal(new[] { 1 }, review.Direct);
        Assert.Equal(Enumerable.Range(2, 62), review.IndirectOnly);
        var leaf = WorkflowStepEditor.InspectDownstreamImpact(steps, 63, steps[63]);
        Assert.NotNull(leaf);
        Assert.Empty(leaf.Direct);
        Assert.Empty(leaf.IndirectOnly);
        Assert.Null(WorkflowStepEditor.InspectDownstreamImpact([.. steps, Row(63)], 0, steps[0]));
    }

    [Fact]
    public void Refuses_stale_card_duplicate_edges_and_forward_edges()
    {
        WorkflowStepTemplate[] steps = [Row(), Row(0), Row(1)];
        Assert.Null(WorkflowStepEditor.InspectDownstreamImpact(steps, 0, Row()));
        Assert.Null(WorkflowStepEditor.InspectDownstreamImpact(steps, -1, steps[0]));
        Assert.Null(WorkflowStepEditor.InspectDownstreamImpact([steps[0], steps[0]], 0, steps[0]));
        steps[2].DependsOnStepIndexes = [1, 1];
        Assert.Null(WorkflowStepEditor.InspectDownstreamImpact(steps, 0, steps[0]));
        steps[2].DependsOnStepIndexes = [2];
        Assert.Null(WorkflowStepEditor.InspectDownstreamImpact(steps, 0, steps[0]));
    }

    [Fact]
    public void Desktop_inspection_is_scoped_read_only_and_refreshed_after_edge_edits()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("var inspectImpact = new Button", StringComparison.Ordinal);
        int end = view.IndexOf("var remove = new Button", Math.Max(0, start), StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string section = view[start..end];
        Assert.Contains("RangeVisitCurrent() && OwnsRenderedStep() && inspectImpact.IsLoaded", section);
        Assert.Contains("bool OwnsRenderedStep() => rendered == editorRender", view);
        Assert.Contains("CaptureDraftConnections(steps, index, step)", section);
        Assert.Contains("review.Consumers.Direct", section);
        Assert.Contains("review.Consumers.IndirectOnly", section);
        Assert.Contains("connectionReview?.CanNavigate(steps, choice) != true", section);
        Assert.Contains("ReferenceEquals(target.Step, choice.Step)", section);
        Assert.Contains("target.NameBox.Focus(FocusState.Programmatic)", section);
        Assert.DoesNotContain("SaveAsync", section);
        Assert.DoesNotContain("RunAsync", section);
        Assert.DoesNotContain("WorkflowClient", section);
        Assert.Contains("refreshDependencyImpact = RefreshImpact;", section);
        int priority = view.IndexOf("void UpdatePriorityActions()", StringComparison.Ordinal);
        int endPriority = view.IndexOf("for (int j = 0; j < index; j++)", priority, StringComparison.Ordinal);
        Assert.Contains("refreshDependencyImpact?.Invoke();", view[priority..endPriority]);
        Assert.Equal(1, view.Split("refreshDependencyImpact?.Invoke();", StringSplitOptions.None).Length - 1);
    }

    private static WorkflowStepTemplate Row(params int[] edges) => new() { DependsOnStepIndexes = [.. edges] };
}
