using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowStepRemovalUndoTests
{
    private static WorkflowStepTemplate Step(string name, params int[] dependencies) =>
        new() { Name = name, Goal = name + " {{input}}", Role = "review", DependsOnStepIndexes = dependencies.ToList() };

    [Fact]
    public void Undo_restores_removed_card_and_preserves_surviving_text_roles_and_edited_edges()
    {
        var a = Step("A");
        var removed = Step("B", 0);
        var c = Step("C", 0);
        var d = Step("D", 2);
        var draft = new List<WorkflowStepTemplate> { a, removed, c, d };
        var ticket = Assert.IsType<WorkflowStepEditor.RemovedStep>(WorkflowStepEditor.RemoveWithUndo(draft, 1));
        Assert.Equal(1, Assert.Single(d.DependsOnStepIndexes));
        c.Goal = "Keep edited goal";
        d.Role = "testing";
        d.DependsOnStepIndexes.Add(0);
        removed.Goal = "Stale card control cannot change frozen copy";
        Assert.True(WorkflowStepEditor.TryUndoRemoval(draft, ticket));
        Assert.Same(a, draft[0]);
        Assert.Same(c, draft[2]);
        Assert.Same(d, draft[3]);
        Assert.Equal("B {{input}}", draft[1].Goal);
        Assert.Equal("B", draft[1].Name);
        Assert.Equal("review", draft[1].Role);
        Assert.Equal(0, Assert.Single(draft[1].DependsOnStepIndexes));
        Assert.Equal("Keep edited goal", c.Goal);
        Assert.Equal("testing", d.Role);
        Assert.Equal(new[] { 2, 0 }, d.DependsOnStepIndexes);
        Assert.False(WorkflowStepEditor.TryUndoRemoval(draft, ticket));
    }

    [Fact]
    public void Unrelated_structure_or_equal_looking_replacement_cannot_use_an_old_ticket()
    {
        var a = Step("A");
        var b = Step("B");
        var c = Step("C");
        var draft = new List<WorkflowStepTemplate> { a, b, c };
        var ticket = WorkflowStepEditor.RemoveWithUndo(draft, 1)!;
        Assert.True(WorkflowStepEditor.TryMoveTo(draft, 1, 0));
        Assert.False(WorkflowStepEditor.TryUndoRemoval(draft, ticket));
        Assert.Equal(new[] { c, a }, draft);
        Assert.False(WorkflowStepEditor.TryUndoRemoval(WorkflowStepEditor.Copy(new[] { a, c }), ticket));
    }

    [Fact]
    public void Dependent_and_malformed_drafts_are_never_partly_changed()
    {
        var a = Step("A");
        var b = Step("B", 0);
        var c = Step("C", 1);
        var draft = new List<WorkflowStepTemplate> { a, b, c };
        Assert.Null(WorkflowStepEditor.RemoveWithUndo(draft, 1));
        Assert.Equal(new[] { a, b, c }, draft);
        Assert.Equal(1, Assert.Single(c.DependsOnStepIndexes));
        var ticket = WorkflowStepEditor.RemoveWithUndo(draft, 2)!;
        b.DependsOnStepIndexes.Add(1);
        Assert.False(WorkflowStepEditor.TryUndoRemoval(draft, ticket));
        Assert.Equal(new[] { a, b }, draft);
        Assert.Equal(new[] { 0, 1 }, b.DependsOnStepIndexes);
    }

    [Fact]
    public void Tail_removal_round_trips_at_the_step_limit()
    {
        var draft = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps)
            .Select(i => i == 0 ? Step("Root") : Step(i.ToString(), i - 1)).ToList();
        var ticket = WorkflowStepEditor.RemoveWithUndo(draft, draft.Count - 1)!;
        Assert.True(WorkflowStepEditor.TryUndoRemoval(draft, ticket));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, draft.Count);
        Assert.Equal(draft.Count - 2, Assert.Single(draft[^1].DependsOnStepIndexes));
        Assert.Null(WorkflowStepEditor.Validate("Fixture", draft, italian: false));
    }

    [Fact]
    public void Removal_and_its_follow_up_controls_recheck_the_current_editor_before_touching_the_draft()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("bool OwnsRemovalRow()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("fields.Children.Add(remove);", start, StringComparison.Ordinal);
        string row = view[start..end];
        Assert.Contains("RangeVisitCurrent() && remove.IsLoaded && rendered == editorRender", row);
        Assert.Contains("index < steps.Count && ReferenceEquals(steps[index], step)", row);
        int callback = row.IndexOf("remove.Click +=", StringComparison.Ordinal);
        int guard = row.IndexOf("if (!OwnsRemovalRow()) return;", callback, StringComparison.Ordinal);
        int mutation = row.IndexOf("WorkflowStepEditor.RemoveWithUndo(steps, index)", callback, StringComparison.Ordinal);
        Assert.True(guard > callback && mutation > guard);
        int edit = row.IndexOf("editDependency.Click +=", StringComparison.Ordinal);
        int focus = row.IndexOf("RenderSteps(consumer, focusDependency: index)", edit, StringComparison.Ordinal);
        Assert.Contains("!OwnsRemovalRow() || !editDependency.IsLoaded", row[edit..focus]);
        Assert.Contains("!dependents.Children.Contains(editDependency)) return;", row[edit..focus]);
        int undo = view.IndexOf("undoRemove.Click +=", StringComparison.Ordinal);
        int undoMutation = view.IndexOf("WorkflowStepEditor.TryUndoRemoval", undo, StringComparison.Ordinal);
        Assert.Contains("!RangeVisitCurrent() || !undoRemove.IsLoaded", view[undo..undoMutation]);
    }

}
