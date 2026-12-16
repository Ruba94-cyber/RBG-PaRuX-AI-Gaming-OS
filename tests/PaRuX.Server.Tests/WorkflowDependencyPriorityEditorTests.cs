using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDependencyPriorityEditorTests
{
    [Fact]
    public void Prioritizing_a_predecessor_preserves_every_other_order_and_exact_step()
    {
        var repeatedLabels = new[] { Step(), Step(0), Step(0), Step(1, 0, 2), Step(1, 3) };
        var identity = repeatedLabels.ToArray();
        Assert.True(WorkflowStepEditor.TryPrioritizeDependency(repeatedLabels, 3, 2, repeatedLabels[3], repeatedLabels[2]));
        Assert.Equal(identity, repeatedLabels);
        Assert.Equal(new[] { 2, 1, 0 }, repeatedLabels[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 1, 3 }, repeatedLabels[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, repeatedLabels[1].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, repeatedLabels[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 1, 0 }, WorkflowStepEditor.Copy(repeatedLabels)[3].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("already-first")]
    [InlineData("replaced-source")]
    [InlineData("replaced-target")]
    [InlineData("removed-edge")]
    [InlineData("duplicate-edge")]
    [InlineData("forward-edge")]
    public void Invalid_or_retired_selection_does_not_change_any_draft_edge(string defect)
    {
        WorkflowStepTemplate source = Step();
        WorkflowStepTemplate target = Step(0, 1);
        WorkflowStepTemplate[] draft = [Step(), source, target, Step(2)];
        int predecessor = 1;
        switch (defect)
        {
            case "already-first": predecessor = 0; source = draft[0]; break;
            case "replaced-source": draft[1] = Step(); break;
            case "replaced-target": draft[2] = Step(0, 1); break;
            case "removed-edge": target.DependsOnStepIndexes.Remove(1); break;
            case "duplicate-edge": target.DependsOnStepIndexes.Add(1); break;
            case "forward-edge": draft[^1].DependsOnStepIndexes.Add(3); break;
        }
        var original = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(WorkflowStepEditor.TryPrioritizeDependency(draft, 2, predecessor, target, source));
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Dependency_control_changes_only_the_current_local_draft()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("prioritize.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("check.Checked", start, StringComparison.Ordinal)];
        Assert.Contains("!OwnsEdgeEditor()", handler);
        Assert.Contains("steps, index, dependency, 0, step, predecessor)", handler);
        Assert.Contains("UpdatePriorityActions();", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
        Assert.Contains("Input priority (first to last): ", view);
    }

    [Fact]
    public void Adjacent_input_order_commands_edit_only_the_local_review()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("void MoveInputPriority(int direction)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("check.Checked", start, StringComparison.Ordinal)];
        Assert.Contains("!OwnsEdgeEditor()", handler);
        Assert.Contains("steps, index, dependency, direction, step, predecessor)", handler);
        Assert.Contains("UpdatePriorityActions();", handler);
        Assert.Contains("MoveInputPriority(-1)", handler);
        Assert.Contains("MoveInputPriority(1)", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
    }

    [Theory]
    [InlineData(-1, 0, 2, 1, 3)]
    [InlineData(1, 2, 1, 0, 3)]
    public void Adjacent_input_order_swaps_only_the_requested_neighbor(int direction, int a, int b, int c, int d)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(0), Step(1), Step(2, 0, 1, 3), Step(3, 0, 4)];
        var exact = draft.ToArray();
        Assert.True(WorkflowStepEditor.TryMoveDependency(draft, 4, 0, direction, draft[4], draft[0]));
        Assert.Equal(exact, draft);
        Assert.Equal(new[] { a, b, c, d }, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 0, 4 }, draft[5].DependsOnStepIndexes);
        Assert.Equal(new[] { a, b, c, d }, WorkflowStepEditor.Copy(draft)[4].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("first", -1)]
    [InlineData("last", 1)]
    [InlineData("direction", 0)]
    [InlineData("missing", 1)]
    [InlineData("source", -1)]
    [InlineData("consumer", -1)]
    [InlineData("graph", -1)]
    public void Invalid_adjacent_input_motion_leaves_the_whole_draft_unchanged(string caseName, int direction)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(1, 0), Step(0, 2)];
        int predecessor = caseName == "first" ? 1 : 0;
        var source = draft[predecessor];
        var consumer = draft[2];
        if (caseName == "missing") draft[2].DependsOnStepIndexes.Remove(predecessor);
        if (caseName == "source") draft[predecessor] = Step();
        if (caseName == "consumer") draft[2] = Step(1, 0);
        if (caseName == "graph") draft[3].DependsOnStepIndexes.Add(3);
        var original = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();

        Assert.False(WorkflowStepEditor.TryMoveDependency(draft, 2, predecessor, direction, consumer, source));
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i], draft[i].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData(0, 3, 1, 0)]
    [InlineData(1, 2, 3, 0)]
    [InlineData(2, 2, 1, 3)]
    public void Replacing_an_input_preserves_its_ordinal_and_every_other_card(int ordinal, int a, int b, int c)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(0), Step(0), Step(2, 1, 0), Step(3, 4)];
        var reviewed = draft[4].DependsOnStepIndexes.ToArray();
        var identities = draft.ToArray();
        Assert.True(WorkflowStepEditor.TryReplaceDependency(draft, 4, reviewed[ordinal], 3, draft[4],
            draft[reviewed[ordinal]], draft[3], reviewed));
        Assert.Equal(identities, draft);
        Assert.Equal(new[] { a, b, c }, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 4 }, draft[5].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, draft[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 1, 0 }, reviewed);
    }

    [Fact]
    public void Replacement_never_modifies_a_shared_imported_edge_list()
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(0), Step(0)];
        draft[3].DependsOnStepIndexes = draft[2].DependsOnStepIndexes;
        Assert.True(WorkflowStepEditor.TryReplaceDependency(draft, 2, 0, 1, draft[2], draft[0], draft[1], [0]));
        Assert.Equal(new[] { 1 }, draft[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, draft[3].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("changed-order")]
    [InlineData("changed-edges")]
    [InlineData("replaced-old")]
    [InlineData("replaced-new")]
    [InlineData("replaced-consumer")]
    [InlineData("already-depends")]
    [InlineData("self-alias")]
    [InlineData("forward")]
    [InlineData("unknown-old")]
    [InlineData("invalid-graph")]
    public void Retired_or_invalid_replacement_does_not_change_any_draft_edges(string condition)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(), Step(), Step(2, 0), Step(0, 4)];
        var consumer = draft[4];
        int old = 2, replacement = 1;
        switch (condition)
        {
            case "already-depends": replacement = 0; break;
            case "self-alias": replacement = 2; break;
            case "forward": replacement = 5; break;
            case "unknown-old": old = 1; replacement = 3; break;
        }
        var originalInput = draft[old];
        var newInput = draft[replacement];
        var reviewed = consumer.DependsOnStepIndexes.ToArray();
        switch (condition)
        {
            case "changed-order": consumer.DependsOnStepIndexes.Reverse(); break;
            case "changed-edges": consumer.DependsOnStepIndexes.Remove(0); break;
            case "replaced-old": draft[old] = Step(); break;
            case "replaced-new": draft[replacement] = Step(); break;
            case "replaced-consumer": draft[4] = Step(2, 0); break;
            case "invalid-graph": draft[5].DependsOnStepIndexes.Add(4); break;
        }
        var witness = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(WorkflowStepEditor.TryReplaceDependency(draft, 4, old, replacement, consumer,
            originalInput, newInput, reviewed));
        for (int i = 0; i < witness.Length; i++)
            Assert.Equal(witness[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Replacement_control_edits_only_the_current_local_review_and_refocuses_the_new_input()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("replaceInput.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("dependencies.Children.Add(replacement);", start, StringComparison.Ordinal)];
        Assert.Contains("rendered != editorRender", handler);
        Assert.Contains("step, oldInput.Item2, newInput.Item2, reviewedInputs)", handler);
        Assert.Contains("RenderSteps(index, focusDependency: newInput.Item1)", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
    }

    [Theory]
    [InlineData(0, 0, 2, 1)]
    [InlineData(-1, 2, 0, 1)]
    public void Undo_restores_exact_priority_without_reverting_labels_or_other_cards(int direction, int a, int b, int c)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(), Step(2, 1, 0), Step(2, 1, 0)];
        draft[4].DependsOnStepIndexes = draft[3].DependsOnStepIndexes;
        var originalList = draft[3].DependsOnStepIndexes;
        var ticket = WorkflowStepEditor.ChangeDependencyPriorityWithUndo(draft, 3, 0, direction, draft[3], draft[0]);
        Assert.NotNull(ticket);
        Assert.Equal(new[] { a, b, c }, draft[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 1, 0 }, draft[4].DependsOnStepIndexes);
        Assert.Same(originalList, draft[4].DependsOnStepIndexes);
        draft[3].Name = "Updated name";
        draft[2].Goal = "Updated goal";
        Assert.True(ticket.TryUndo(draft));
        Assert.False(ticket.TryUndo(draft));
        Assert.Equal(new[] { 2, 1, 0 }, draft[3].DependsOnStepIndexes);
        Assert.Equal("Updated name", draft[3].Name);
        Assert.Equal("Updated goal", draft[2].Goal);
    }

    [Theory]
    [InlineData("replace-card")]
    [InlineData("other-edges")]
    [InlineData("reorder-target")]
    public void Undo_refuses_changed_graph_without_touching_any_input(string condition)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(), Step(1, 0), Step(1, 3)];
        var ticket = WorkflowStepEditor.ChangeDependencyPriorityWithUndo(draft, 3, 0, 0, draft[3], draft[0]);
        Assert.NotNull(ticket);
        switch (condition)
        {
            case "replace-card": draft[2] = Step(); break;
            case "other-edges": draft[4].DependsOnStepIndexes.Reverse(); break;
            case "reorder-target": draft[3].DependsOnStepIndexes.Reverse(); break;
        }
        var expected = draft.Select(card => card.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(ticket.Matches(draft));
        Assert.False(ticket.TryUndo(draft));
        for (int i = 0; i < draft.Length; i++)
            Assert.Equal(expected[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Undo_control_is_local_and_restores_focus_to_the_input()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("undoPriorityChange.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("undoReplacement.Click", start, StringComparison.Ordinal)];
        Assert.Contains("lastPriorityChange = null", handler);
        Assert.Contains("ticket.TryUndo(steps)", handler);
        Assert.Contains("RenderSteps(ticket.Consumer, focusDependency: ticket.Predecessor)", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
    }

    [Theory]
    [InlineData(2, 1, 0)]
    [InlineData(1, 2, 0)]
    [InlineData(0, 2, 1)]
    public void Undo_input_removal_preserves_its_exact_priority_and_other_unsaved_edits(
        int removed, int firstRemaining, int secondRemaining)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(), Step(2, 1, 0), Step(0, 3)];
        Assert.True(WorkflowStepEditor.TryRemoveDependency(draft, 3, removed, draft[3], draft[removed], out var ticket));
        Assert.NotNull(ticket);
        Assert.Equal(new[] { firstRemaining, secondRemaining }, draft[3].DependsOnStepIndexes);
        draft[4].DependsOnStepIndexes = [2, 3];
        draft[3].Goal = "Keep this unsaved edit.";
        Assert.True(ticket.CanUndo(draft));
        Assert.True(ticket.TryUndo(draft));
        Assert.False(ticket.TryUndo(draft));
        Assert.Equal(new[] { 2, 1, 0 }, draft[3].DependsOnStepIndexes);
        Assert.Equal("Keep this unsaved edit.", draft[3].Goal);
        Assert.Equal(new[] { 2, 3 }, draft[4].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("changed-order")]
    [InlineData("same-value-replacement")]
    [InlineData("replaced-card")]
    [InlineData("reordered-cards")]
    public void Input_removal_undo_refuses_a_replaced_selection_or_changed_consumer(string change)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(), Step(2, 1, 0)];
        Assert.True(WorkflowStepEditor.TryRemoveDependency(draft, 3, 1, draft[3], draft[1], out var ticket));
        Assert.NotNull(ticket);
        switch (change)
        {
            case "changed-order": draft[3].DependsOnStepIndexes.Reverse(); break;
            case "same-value-replacement": draft[3].DependsOnStepIndexes = [2, 0]; break;
            case "replaced-card": draft[1] = Step(); break;
            case "reordered-cards": (draft[1], draft[2]) = (draft[2], draft[1]); break;
        }
        var expected = draft[3].DependsOnStepIndexes.ToArray();
        Assert.False(ticket.CanUndo(draft));
        Assert.False(ticket.TryUndo(draft));
        Assert.Equal(expected, draft[3].DependsOnStepIndexes);
    }

    [Fact]
    public void Input_removal_can_repair_legacy_duplicates_but_cannot_restore_them()
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(1, 0, 1)];
        Assert.False(WorkflowStepEditor.TryRemoveDependency(draft, 2, 1, draft[2], Step(), out var stale));
        Assert.Null(stale);
        Assert.Equal(new[] { 1, 0, 1 }, draft[2].DependsOnStepIndexes);
        Assert.True(WorkflowStepEditor.TryRemoveDependency(draft, 2, 1, draft[2], draft[1], out var undo));
        Assert.Null(undo);
        Assert.Equal(new[] { 0 }, draft[2].DependsOnStepIndexes);
    }

    [Fact]
    public void Input_removal_offers_local_undo_in_the_exact_consumer_editor()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int undo = view.IndexOf("undoInputRemoval.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(undo >= 0);
        string handler = view[undo..view.IndexOf("var replacement = new StackPanel", undo, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent() || !OwnsRenderedStep() || !dependencyEditor.IsExpanded", handler);
        Assert.Contains("!ReferenceEquals(currentAction, undoInputRemoval)", handler);
        Assert.Contains("ticket.Consumer != index", handler);
        Assert.Contains("ticket.TryUndo(steps)", handler);
        Assert.Contains("RenderSteps(index, focusDependency: ticket.Predecessor)", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);

        int removal = view.IndexOf("check.Unchecked += (_, _) =>", StringComparison.Ordinal);
        Assert.True(removal >= 0);
        string remove = view[removal..view.IndexOf("splice.Click", removal, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent() || !OwnsEdgeEditor()", remove);
        Assert.Contains("TryRemoveDependency(steps, index, dependency, step, predecessor, out var removed)", remove);
        Assert.Contains("lastInputRemoval = removed", remove);
        Assert.Contains("UpdatePriorityActions();", remove);
    }

    private static WorkflowStepTemplate Step(params int[] edges) => new()
    {
        Name = "Same label", Goal = "Do not execute the fixture.", Role = "review", DependsOnStepIndexes = new(edges)
    };
}
