using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowAppendDependentStepTests
{
    [Fact]
    public void Appending_a_follow_up_uses_only_the_exact_source_not_its_predecessors_or_neighbors()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Goal = "Read the first source" },
            new() { Goal = "Read the second source" },
            new() { Goal = "Review the sources", Name = "Review", Role = "review", DependsOnStepIndexes = [1, 0] },
            new() { Goal = "Summarize existing review", DependsOnStepIndexes = [2, 0] },
        };
        var existing = draft.ToArray();
        Assert.Equal(4, WorkflowStepEditor.AppendDependentDraftStep(draft, 2, existing[2]));
        Assert.Equal(existing, draft.Take(4));
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 0 }, draft[3].DependsOnStepIndexes);
        var added = draft[4];
        Assert.True(string.IsNullOrEmpty(added.Goal));
        Assert.True(string.IsNullOrEmpty(added.Name));
        Assert.True(string.IsNullOrEmpty(added.Role));
        Assert.Equal(new[] { 2 }, added.DependsOnStepIndexes);
        Assert.NotNull(WorkflowStepEditor.Validate("Example", draft, italian: false));
        added.Goal = "Summarize a second viewpoint";
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
    }

    [Fact]
    public void Stale_card_with_identical_values_cannot_create_a_follow_up()
    {
        var visible = new WorkflowStepTemplate { Goal = "Review the notes" };
        var stored = new WorkflowStepTemplate { Goal = visible.Goal };
        var draft = new List<WorkflowStepTemplate> { stored };
        Assert.Null(WorkflowStepEditor.AppendDependentDraftStep(draft, 0, visible));
        Assert.Same(stored, Assert.Single(draft));
    }

    [Fact]
    public void An_invalid_graph_or_full_draft_never_partially_changes()
    {
        var first = new WorkflowStepTemplate { Goal = "Read notes" };
        var malformed = new WorkflowStepTemplate { DependsOnStepIndexes = [0, 0] };
        var draft = new List<WorkflowStepTemplate> { first, malformed };
        Assert.Null(WorkflowStepEditor.AppendDependentDraftStep(draft, 0, first));
        Assert.Equal(new[] { 0, 0 }, malformed.DependsOnStepIndexes);
        Assert.Equal(2, draft.Count);
        var full = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps).Select(_ => new WorkflowStepTemplate()).ToList();
        Assert.Null(WorkflowStepEditor.AppendDependentDraftStep(full, 0, full[0]));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, full.Count);
    }

    [Fact]
    public void Inserting_next_keeps_every_original_input_identity_and_priority()
    {
        var steps = new List<WorkflowStepTemplate>
        {
            new() { Goal = "Find sources", Name = "Research", Role = "research" },
            new() { Goal = "Group sources", DependsOnStepIndexes = [0] },
            new() { Goal = "Review both", DependsOnStepIndexes = [1, 0] }
        };
        var originals = steps.ToArray();
        Assert.Equal(1, WorkflowStepEditor.InsertNextDependentDraftStep(steps, 0, originals[0]));
        Assert.Equal(originals, steps.Where((_, index) => index != 1));
        var created = steps[1];
        Assert.Equal(new[] { 0 }, created.DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, steps[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 0 }, steps[3].DependsOnStepIndexes);
        Assert.True(string.IsNullOrEmpty(created.Goal));
        Assert.True(string.IsNullOrEmpty(created.Name));
        Assert.True(string.IsNullOrEmpty(created.Role));
        Assert.NotNull(WorkflowStepEditor.Validate("Example", steps, italian: false));
        created.Goal = "Check dates";
        Assert.Null(WorkflowStepEditor.Validate("Example", steps, italian: false));
    }

    [Fact]
    public void Inserting_next_refuses_last_stale_malformed_and_full_drafts_without_changes()
    {
        var source = new WorkflowStepTemplate { Goal = "Collect sources" };
        var other = new WorkflowStepTemplate { DependsOnStepIndexes = [0] };
        var steps = new List<WorkflowStepTemplate> { source, other };
        var sameText = new WorkflowStepTemplate { Goal = source.Goal };
        Assert.Null(WorkflowStepEditor.InsertNextDependentDraftStep(steps, 0, sameText));
        Assert.Null(WorkflowStepEditor.InsertNextDependentDraftStep(steps, 1, other));
        other.DependsOnStepIndexes.Add(0);
        Assert.Null(WorkflowStepEditor.InsertNextDependentDraftStep(steps, 0, source));
        Assert.Equal(new[] { 0, 0 }, other.DependsOnStepIndexes);
        Assert.Equal(new[] { source, other }, steps);
        var full = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps).Select(_ => new WorkflowStepTemplate()).ToList();
        Assert.Null(WorkflowStepEditor.InsertNextDependentDraftStep(full, 0, full[0]));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, full.Count);
    }

    [Fact]
    public void Windows_follow_up_uses_visible_card_and_focuses_the_unsaved_goal_only()
    {
        const string path = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, path));
        int start = view.IndexOf("Workflows_AppendDependentStep_", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string edit = view[start..view.IndexOf("var inspectImpact", start, StringComparison.Ordinal)];
        Assert.Contains("rendered != editorRender", edit);
        Assert.Contains("ReferenceEquals(steps[index], step)", edit);
        Assert.Contains("AppendDependentDraftStep(steps, index, step)", edit);
        Assert.Contains("Workflows_InsertNextDependentStep_", edit);
        Assert.Contains("InsertNextDependentDraftStep(steps, index, step)", edit);
        Assert.Contains("AddDraftFollowUp(immediatelyAfter: true)", edit);
        Assert.Contains("RenderSteps(position, focusGoal: true)", edit);
        Assert.DoesNotContain("await ", edit);
        Assert.DoesNotContain("SaveAsync", edit);
        Assert.DoesNotContain("RunAsync", edit);
    }
}
