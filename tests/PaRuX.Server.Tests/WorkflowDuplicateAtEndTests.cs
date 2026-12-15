using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDuplicateAtEndTests
{
    [Fact]
    public void Appending_a_middle_step_keeps_numbering_inputs_and_consumers()
    {
        var first = new WorkflowStepTemplate { Goal = "Read notes" };
        var second = new WorkflowStepTemplate { Goal = "Read outline" };
        var original = new WorkflowStepTemplate { Name = "Review", Goal = "Review notes", Role = "review",
            DependsOnStepIndexes = [1, 0] };
        var consumer = new WorkflowStepTemplate { Goal = "Draft outline", DependsOnStepIndexes = [2, 0] };
        var last = new WorkflowStepTemplate { Goal = "Check wording", DependsOnStepIndexes = [3] };
        var draft = new List<WorkflowStepTemplate> { first, second, original, consumer, last };

        var undo = WorkflowStepEditor.DuplicateAtEndWithUndo(draft, 2);
        Assert.NotNull(undo);
        Assert.Equal(5, undo.Position);
        Assert.Equal(new[] { first, second, original, consumer, last }, draft.Take(5));
        Assert.Equal(new[] { 2, 0 }, consumer.DependsOnStepIndexes);
        Assert.Equal(new[] { 3 }, last.DependsOnStepIndexes);
        var copy = draft[5];
        Assert.NotSame(original, copy);
        Assert.NotSame(original.DependsOnStepIndexes, copy.DependsOnStepIndexes);
        Assert.Equal((original.Name, original.Goal, original.Role), (copy.Name, copy.Goal, copy.Role));
        Assert.Equal(new[] { 1, 0 }, copy.DependsOnStepIndexes);

        consumer.Goal = "Keep my revised conclusion";
        Assert.True(undo.TryUndo(draft));
        Assert.Equal(5, draft.Count);
        Assert.Equal("Keep my revised conclusion", draft[3].Goal);
        Assert.Equal(new[] { 2, 0 }, consumer.DependsOnStepIndexes);
    }

    [Fact]
    public void Invalid_and_full_drafts_never_partially_remap()
    {
        var malformed = new List<WorkflowStepTemplate> { new(), new() { DependsOnStepIndexes = [0, 0] } };
        Assert.Null(WorkflowStepEditor.DuplicateAtEndWithUndo(malformed, 0));
        Assert.Equal(new[] { 0, 0 }, malformed[1].DependsOnStepIndexes);
        var full = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps).Select(_ => new WorkflowStepTemplate()).ToList();
        Assert.Null(WorkflowStepEditor.DuplicateAtEndWithUndo(full, 0));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, full.Count);
        Assert.Null(WorkflowStepEditor.DuplicateAtEndWithUndo(malformed, -1));
        Assert.Null(WorkflowStepEditor.DuplicateAtEndWithUndo(malformed, malformed.Count));
    }

    [Fact]
    public void Undo_does_not_erase_an_edited_tail_copy()
    {
        var draft = new List<WorkflowStepTemplate> { new() { Goal = "Read notes" }, new() { Goal = "Finish" } };
        var undo = WorkflowStepEditor.DuplicateAtEndWithUndo(draft, 0);
        Assert.NotNull(undo);
        Assert.Equal("Finish", draft[1].Goal);
        draft[undo.Position].Goal = "Review differently";
        Assert.False(undo.TryUndo(draft));
        Assert.Equal("Review differently", draft[2].Goal);
    }

    [Fact]
    public void Windows_append_button_is_fenced_and_edits_only_the_local_draft()
    {
        const string path = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        var view = File.ReadAllText(Path.Combine(root.FullName, path));
        int start = view.IndexOf("void DuplicateDraftStep(bool atEnd)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string edit = view[start..view.IndexOf("var inspectImpact", start, StringComparison.Ordinal)];
        Assert.Contains("rendered != editorRender", edit);
        Assert.Contains("ReferenceEquals(steps[index], step)", edit);
        Assert.Contains("DuplicateAtEndWithUndo(steps, index)", edit);
        Assert.Contains("DuplicateWithUndo(steps, index)", edit);
        Assert.Contains("lastDuplicate = ticket;", edit);
        Assert.Contains("RenderSteps(ticket.Position, focusGoal: true)", edit);
        Assert.Contains("appendCopy.Click += (_, _) => DuplicateDraftStep(atEnd: true);", edit);
        Assert.DoesNotContain("await ", edit);
        Assert.DoesNotContain("SaveAsync", edit);
        Assert.DoesNotContain("RunAsync", edit);
    }
}
