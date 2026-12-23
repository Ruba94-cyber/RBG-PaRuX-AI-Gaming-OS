using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowStarterDraftReplacementTests
{
    private static WorkflowStepTemplate Card(string name, string goal, string? role = null, params int[] inputs) =>
        new() { Name = name, Goal = goal, Role = role, DependsOnStepIndexes = inputs.ToList() };

    [Fact]
    public void One_use_undo_preserves_incomplete_literal_steps_and_ordered_input_priority_without_aliasing()
    {
        List<WorkflowStepTemplate> draft =
        [
            Card("Gather", "inspect the lighthouse fixtures", "research"),
            Card("Outline", "  preserve exact spacing ", "documentation"),
            Card("Draft", "", null, 1, 0)
        ];
        List<WorkflowStepTemplate> template = [Card("Outline", "write an outline"), Card("Review", "review the outline", "review", 0)];
        var (applied, undo) = WorkflowStepEditor.ReplaceWithStarter(draft, template)!.Value;
        Assert.NotSame(template[0], applied[0]);
        Assert.Equal("Review", applied[1].Name);
        draft[1].Goal = "retired editor text";
        draft[2].DependsOnStepIndexes.Reverse();
        template[0].Name = "alias change";
        Assert.Null(WorkflowStepEditor.ReplaceWithStarter(applied, [Card("Outline", "write an outline"), Card("Review", "review the outline", "review", 0)]));
        var restored = Assert.IsType<List<WorkflowStepTemplate>>(undo.TryUndo(applied));
        Assert.Equal("  preserve exact spacing ", restored[1].Goal);
        Assert.Equal("documentation", restored[1].Role);
        Assert.Equal(new[] { 1, 0 }, restored[2].DependsOnStepIndexes);
        Assert.Empty(restored[2].Goal);
        Assert.Null(undo.TryUndo(applied));
    }

    [Theory]
    [InlineData("goal")]
    [InlineData("role")]
    [InlineData("name")]
    [InlineData("priority")]
    [InlineData("identity")]
    public void Observed_changes_retire_undo_even_after_reverting_values(string change)
    {
        List<WorkflowStepTemplate> starter =
        [
            Card("Collect", "read test notes"),
            Card("Group", "group test notes"),
            Card("Review", "review test notes", null, 1, 0)
        ];
        var (draft, undo) = WorkflowStepEditor.ReplaceWithStarter([Card("", "")], starter)!.Value;
        var original = draft[2];
        switch (change)
        {
            case "goal": original.Goal = "other goal"; break;
            case "role": original.Role = "testing"; break;
            case "name": original.Name = "other name"; break;
            case "priority": original.DependsOnStepIndexes.Reverse(); break;
            case "identity": draft[2] = WorkflowStepEditor.Copy([original])[0]; break;
        }
        Assert.False(undo.CanUndo(draft));
        var expected = starter[2];
        original.Goal = expected.Goal;
        original.Role = expected.Role;
        original.Name = expected.Name;
        original.DependsOnStepIndexes = expected.DependsOnStepIndexes.ToList();
        draft[2] = original;
        Assert.Null(undo.TryUndo(draft));
    }

    [Fact]
    public void Invalid_template_or_draft_cannot_overwrite_current_steps()
    {
        var original = Card("Plan", "draft private project notes");
        Assert.Null(WorkflowStepEditor.ReplaceWithStarter([original], [Card("Too early", "read notes", null, 0)]));
        Assert.Null(WorkflowStepEditor.ReplaceWithStarter([original], [Card("Missing goal", "")]));
        Assert.Null(WorkflowStepEditor.ReplaceWithStarter([original, original], [Card("New", "outline test notes")]));
        Assert.Equal("draft private project notes", original.Goal);
    }

    [Fact]
    public void Existing_editor_uses_current_visit_and_observes_step_changes_before_undo()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int a = view.IndexOf("private async Task CreateOrReviseAsync", StringComparison.Ordinal);
        int b = view.IndexOf("private async Task RunAsync", a, StringComparison.Ordinal);
        string editor = view[a..b];
        Assert.Contains("!starterVisitRetired && ReconnectVisitCurrent()", editor);
        Assert.Contains("lastStarterReplacement?.TryUndo(steps)", editor);
        Assert.Contains("starterVisitRetired = true", editor);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireStarterVisit();", editor);
        Assert.Contains("Unloaded -= OnStarterUnloaded;", editor);
        Assert.Contains("void CheckInsertedDraft()", editor);
        // 74ff22bb0 moved the epoch bump into one shared observer; every inserted-draft edit still runs it first.
        Assert.Contains("void ObserveJoinedInputDraftEdit()" + Environment.NewLine + "                {" + Environment.NewLine + "                    reconnectDraftEpoch++;",
            editor.ReplaceLineEndings());
        Assert.Contains("void CheckInsertedDraft()" + Environment.NewLine + "                    {" + Environment.NewLine + "                        ObserveJoinedInputDraftEdit();" + Environment.NewLine + "                        UpdateStarterUndo();",
            editor.ReplaceLineEndings());
        Assert.Contains("void UpdatePriorityActions()" + Environment.NewLine + "                            {" + Environment.NewLine + "                                UpdateStarterUndo();",
            editor.ReplaceLineEndings());
    }
}
