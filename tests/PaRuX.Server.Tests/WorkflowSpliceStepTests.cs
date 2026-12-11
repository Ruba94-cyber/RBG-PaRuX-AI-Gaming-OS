using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSpliceStepTests
{
    [Fact]
    public void Splices_one_edge_at_the_same_input_ordinal_without_changing_other_cards()
    {
        WorkflowStepTemplate seed = new() { Name = "Seed" };
        WorkflowStepTemplate earlier = new() { Name = "Earlier", DependsOnStepIndexes = [0] };
        WorkflowStepTemplate selector = new() { Name = "Repeat", DependsOnStepIndexes = [0] };
        WorkflowStepTemplate review = new() { Name = "Repeat", Goal = "Review {{input}}", Role = "review", DependsOnStepIndexes = [2, 0, 1] };
        WorkflowStepTemplate writer = new() { Name = "Write", DependsOnStepIndexes = [3, 0] };
        List<WorkflowStepTemplate> draft = [seed, earlier, selector, review, writer];

        Assert.True(WorkflowStepEditor.TryInsertBetween(draft, 3, 0, review, seed));
        Assert.Same(review, draft[4]);
        Assert.Same(writer, draft[5]);
        Assert.Equal(new[] { 0 }, draft[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 3, 1 }, review.DependsOnStepIndexes);
        Assert.Equal(new[] { 4, 0 }, writer.DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, earlier.DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, selector.DependsOnStepIndexes);
        Assert.Empty(draft[3].Goal);
        Assert.Equal("Review {{input}}", review.Goal);
        Assert.Equal("review", review.Role);
    }

    [Theory]
    [InlineData("removed-edge")]
    [InlineData("replaced-consumer")]
    [InlineData("replaced-source")]
    [InlineData("duplicate-edge")]
    [InlineData("bad-unrelated-edge")]
    [InlineData("at-limit")]
    public void Refusal_preserves_the_exact_draft(string issue)
    {
        WorkflowStepTemplate source = new() { Name = "Same" };
        WorkflowStepTemplate target = new() { Name = "Same", DependsOnStepIndexes = [0] };
        List<WorkflowStepTemplate> draft = [source, target, new()];
        switch (issue)
        {
            case "removed-edge": target.DependsOnStepIndexes.Clear(); break;
            case "replaced-consumer": draft[1] = WorkflowStepEditor.Copy([target])[0]; break;
            case "replaced-source": draft[0] = WorkflowStepEditor.Copy([source])[0]; break;
            case "duplicate-edge": target.DependsOnStepIndexes.Add(0); break;
            case "bad-unrelated-edge": draft[^1].DependsOnStepIndexes.Add(2); break;
            case "at-limit": while (draft.Count < WorkflowStepEditor.MaximumSteps) draft.Add(new()); break;
        }
        var original = draft.ToArray();
        var edges = original.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();

        Assert.False(WorkflowStepEditor.TryInsertBetween(draft, 1, 0, target, source));
        Assert.Equal(original, draft);
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(edges[i], original[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Dragging_or_saving_is_not_required_and_stale_edge_callbacks_cannot_request_a_splice()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        const string anchor = "splice.Click += (_, _) =>";
        int start = view.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("dependencies.Children.Add(check);", start, StringComparison.Ordinal)];
        Assert.Contains("if (!OwnsEdgeEditor() || check.IsChecked != true", handler);
        Assert.Contains("WorkflowStepEditor.TryInsertBetween", handler);
        Assert.Contains("RenderSteps(index, focusGoal: true);", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.Contains("rendered == editorRender", view);
    }
}
