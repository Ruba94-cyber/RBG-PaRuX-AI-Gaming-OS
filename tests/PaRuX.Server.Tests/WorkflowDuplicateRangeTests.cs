using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDuplicateRangeTests
{
    private static List<WorkflowStepTemplate> Draft() =>
    [
        new() { Name = "Collect" },
        new() { Name = "Outline", Goal = "Use {{input}}.", Role = "planner", DependsOnStepIndexes = [0] },
        new() { Name = "Draft", Goal = "Keep the exact order.\nKeep this line.", DependsOnStepIndexes = [1, 0] },
        new() { Name = "Check", DependsOnStepIndexes = [1, 0, 2] }
    ];

    [Fact]
    public void Appends_copies_with_same_order_and_internal_edges_without_rewriting_originals()
    {
        var draft = Draft();
        var original = draft.ToArray();
        var originalEdges = draft.Select(x => x.DependsOnStepIndexes).ToArray();
        var ticket = Assert.IsType<WorkflowStepEditor.DuplicatedDraftRange>(
            WorkflowStepEditor.DuplicateRangeAtEndWithUndo(draft, 1, 3));
        Assert.Equal(4, ticket.FirstCopy);
        Assert.Equal(7, draft.Count);
        for (int i = 0; i < original.Length; i++)
        {
            Assert.Same(original[i], draft[i]);
            Assert.Same(originalEdges[i], draft[i].DependsOnStepIndexes);
        }
        Assert.Equal("planner", draft[4].Role);
        Assert.Equal("Use {{input}}.", draft[4].Goal);
        Assert.Equal("Keep the exact order.\nKeep this line.", draft[5].Goal);
        Assert.Equal(new[] { 0 }, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 4, 0 }, draft[5].DependsOnStepIndexes);
        Assert.Equal(new[] { 4, 0, 5 }, draft[6].DependsOnStepIndexes);
        Assert.NotSame(original[1], draft[4]);
        Assert.NotSame(originalEdges[1], draft[4].DependsOnStepIndexes);
        draft[1].Goal = "New original goal";
        draft[2].DependsOnStepIndexes = [0, 1];
        Assert.True(ticket.TryUndo(draft));
        Assert.Equal(original, draft);
        Assert.Equal("New original goal", draft[1].Goal);
        Assert.Equal(new[] { 0, 1 }, draft[2].DependsOnStepIndexes);
        Assert.False(ticket.TryUndo(draft));
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("reordered")]
    [InlineData("new_consumer")]
    public void Undo_never_discards_changed_copies_or_retargets_new_consumers(string change)
    {
        var draft = Draft();
        var ticket = Assert.IsType<WorkflowStepEditor.DuplicatedDraftRange>(
            WorkflowStepEditor.DuplicateRangeAtEndWithUndo(draft, 1, 2));
        if (change == "edited") draft[4].Goal = "Changed copy";
        if (change == "reordered") draft[5].DependsOnStepIndexes.Reverse();
        if (change == "new_consumer") draft.Add(new() { DependsOnStepIndexes = [4] });
        var before = draft.ToArray();
        Assert.False(ticket.CanUndo(draft));
        Assert.False(ticket.TryUndo(draft));
        Assert.Equal(before, draft);
    }

    [Fact]
    public void Invalid_ranges_capacity_and_graphs_refuse_before_any_mutation()
    {
        var draft = Draft();
        var before = draft.ToArray();
        Assert.Null(WorkflowStepEditor.DuplicateRangeAtEndWithUndo(draft, -1, 2));
        Assert.Null(WorkflowStepEditor.DuplicateRangeAtEndWithUndo(draft, 1, 1));
        Assert.Null(WorkflowStepEditor.DuplicateRangeAtEndWithUndo(draft, 3, 4));
        Assert.Equal(before, draft);
        draft[2].DependsOnStepIndexes.Add(0);
        Assert.Null(WorkflowStepEditor.DuplicateRangeAtEndWithUndo(draft, 0, 1));
        Assert.Equal(new[] { 1, 0, 0 }, draft[2].DependsOnStepIndexes);
        var full = Enumerable.Range(0, 63).Select(_ => new WorkflowStepTemplate()).ToList();
        Assert.Null(WorkflowStepEditor.DuplicateRangeAtEndWithUndo(full, 0, 1));
        Assert.Equal(63, full.Count);
        full.RemoveAt(62);
        Assert.NotNull(WorkflowStepEditor.DuplicateRangeAtEndWithUndo(full, 0, 1));
        Assert.Equal(64, full.Count);
    }

    [Fact]
    public void Desktop_range_action_remains_local_to_the_visible_draft()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("copyRange.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("rangeActions.Children.Add", start, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent() || rendered != editorRender", handler);
        Assert.Contains("DuplicateRangeAtEndWithUndo(steps, from - 1, to - 1)", handler);
        Assert.Contains("RenderSteps(rangeTicket.FirstCopy, focusGoal: true)", handler);
        Assert.DoesNotContain("await ", handler);
        Assert.DoesNotContain("Async(", handler);
        Assert.Contains("panel.Children.Add(undoRangeCopy)", view);
        Assert.Contains("RangeVisitCurrent() => !saving && !rangeVisitRetired && ReconnectVisitCurrent()", view);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireEditorVisit();", view);
        int retire = view.IndexOf("void RetireEditorVisit()", StringComparison.Ordinal);
        Assert.True(retire >= 0);
        string retireBody = view[retire..view.IndexOf("void OnRangeUnloaded", retire, StringComparison.Ordinal)];
        Assert.Contains("RetireRangeVisit();", retireBody);
        Assert.Contains("saveVisit.Cancel();", retireBody);
    }
}
