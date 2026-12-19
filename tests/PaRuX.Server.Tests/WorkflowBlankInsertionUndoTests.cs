using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowBlankInsertionUndoTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Undo_restores_exact_steps_and_edges_without_replacing_other_edits(int position)
    {
        var draft = Draft();
        var original = draft.ToArray();
        var ticket = Assert.IsType<WorkflowStepEditor.AddedDraftStep>(
            WorkflowStepEditor.InsertBlankWithUndo(draft, position));
        Assert.Equal(position, ticket.Position);
        Assert.Empty(draft[position].DependsOnStepIndexes);
        original[1].Goal = "A later local edit";
        original[2].DependsOnStepIndexes = [position <= 0 ? 1 : 0];
        Assert.True(ticket.CanUndo(draft));
        Assert.True(ticket.TryUndo(draft));
        Assert.Equal(3, draft.Count);
        for (int i = 0; i < original.Length; i++) Assert.Same(original[i], draft[i]);
        Assert.Equal("A later local edit", draft[1].Goal);
        Assert.Equal(new[] { 0 }, draft[1].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, draft[2].DependsOnStepIndexes);
        Assert.False(ticket.TryUndo(draft));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("goal")]
    [InlineData("role")]
    [InlineData("own input")]
    [InlineData("consumer")]
    [InlineData("replaced")]
    public void Undo_cannot_remove_an_edited_referenced_or_replaced_card(string change)
    {
        var draft = Draft();
        var ticket = Assert.IsType<WorkflowStepEditor.AddedDraftStep>(
            WorkflowStepEditor.InsertBlankWithUndo(draft, 1));
        switch (change)
        {
            case "name": draft[1].Name = "Proofread"; break;
            case "goal": draft[1].Goal = "Proofread the notes"; break;
            case "role": draft[1].Role = "review"; break;
            case "own input": draft[1].DependsOnStepIndexes = [0]; break;
            case "consumer": draft[2].DependsOnStepIndexes = [1]; break;
            case "replaced": draft[1] = new(); break;
        }
        var original = System.Text.Json.JsonSerializer.Serialize(draft);
        Assert.False(ticket.CanUndo(draft));
        Assert.False(ticket.TryUndo(draft));
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(draft));
    }

    [Fact]
    public void Invalid_insertion_changes_nothing_and_yields_no_undo()
    {
        var draft = Draft();
        draft[2].DependsOnStepIndexes = [0, 0];
        var original = System.Text.Json.JsonSerializer.Serialize(draft);
        Assert.Null(WorkflowStepEditor.InsertBlankWithUndo(draft, 1));
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(draft));
    }

    [Fact]
    public void Blank_undo_is_wired_only_to_the_live_unsaved_editor()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("void InsertBlankAt(int position)", StringComparison.Ordinal);
        string handlers = view[start..view.IndexOf("undoRangeCopy.Click +=", start, StringComparison.Ordinal)];
        Assert.Contains("if (!RangeVisitCurrent()) return;", handlers);
        Assert.Contains("InsertBlankWithUndo(steps, position)", handlers);
        Assert.Contains("undoBlank.Click +=", handlers);
        Assert.Contains("if (!RangeVisitCurrent() || !undoBlank.IsLoaded", handlers);
        Assert.Contains("ticket.TryUndo(steps)", handlers);
        Assert.Contains("Workflows_UndoBlankStep_Button", view);
        Assert.DoesNotContain("Async(", handlers);
    }

    private static List<WorkflowStepTemplate> Draft() =>
    [
        new() { Name = "Collect" },
        new() { Name = "Outline", DependsOnStepIndexes = [0] },
        new() { Name = "Proofread", DependsOnStepIndexes = [1, 0] },
    ];
}
