using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSpliceUndoTests
{
    [Fact]
    public void Undo_restores_the_original_input_in_its_slot_and_keeps_other_card_text()
    {
        List<WorkflowStepTemplate> draft = Graph();
        var original = draft.ToArray();
        var ticket = Assert.IsType<WorkflowStepEditor.SplicedStep>(Splice(draft));
        var existingWriter = draft[4];
        existingWriter.Goal = "A later typed edit";

        Assert.True(WorkflowStepEditor.TryUndoSplice(draft, ticket));

        Assert.Equal(original, draft);
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 0 }, draft[3].DependsOnStepIndexes);
        Assert.Same(existingWriter, draft[3]);
        Assert.Equal("A later typed edit", draft[3].Goal);
        Assert.False(WorkflowStepEditor.TryUndoSplice(draft, ticket));
    }

    [Theory]
    [InlineData("inserted-name")]
    [InlineData("inserted-goal")]
    [InlineData("inserted-role")]
    [InlineData("inserted-edge")]
    [InlineData("consumer-order")]
    [InlineData("dependent-edge")]
    [InlineData("replaced-card")]
    [InlineData("new-card")]
    public void Undo_rejects_an_edited_insert_or_changed_graph_without_losing_work(string what)
    {
        List<WorkflowStepTemplate> draft = Graph();
        var ticket = Assert.IsType<WorkflowStepEditor.SplicedStep>(Splice(draft));
        switch (what)
        {
            case "inserted-name": draft[2].Name = "New name"; break;
            case "inserted-goal": draft[2].Goal = "New goal"; break;
            case "inserted-role": draft[2].Role = "review"; break;
            case "inserted-edge": draft[2].DependsOnStepIndexes.Add(1); break;
            case "consumer-order": draft[3].DependsOnStepIndexes.Reverse(); break;
            case "dependent-edge": draft[4].DependsOnStepIndexes.Add(2); break;
            case "replaced-card": draft[0] = WorkflowStepEditor.Copy([draft[0]])[0]; break;
            case "new-card": draft.Add(new()); break;
        }
        var original = draft.ToArray();
        var edges = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();

        Assert.False(WorkflowStepEditor.MatchesSpliceDraft(draft, ticket));
        Assert.False(WorkflowStepEditor.TryUndoSplice(draft, ticket));
        Assert.Equal(original, draft);
        for (int i = 0; i < edges.Length; i++) Assert.Equal(edges[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void The_editor_offers_undo_only_for_its_current_draft_and_never_queues_or_saves()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Workflows_UndoIntermediateStep_Button", view);
        int start = view.IndexOf("undoSplice.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("undoMove.Click += (_, _) =>", start, StringComparison.Ordinal)];
        Assert.Contains("lastSplice = null;", handler);
        Assert.Contains("WorkflowStepEditor.TryUndoSplice(steps, splice)", handler);
        Assert.Contains("RenderSteps(splice.Position, focusDependency: splice.Predecessor);", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("Save", handler);
    }

    private static List<WorkflowStepTemplate> Graph() =>
    [
        new() { Name = "Seed" },
        new() { Name = "Other input", DependsOnStepIndexes = [0] },
        new() { Name = "Review", DependsOnStepIndexes = [1, 0] },
        new() { Name = "Write", DependsOnStepIndexes = [2, 0] }
    ];

    private static WorkflowStepEditor.SplicedStep? Splice(List<WorkflowStepTemplate> draft) =>
        WorkflowStepEditor.TryInsertBetweenWithUndo(draft, 2, 0, draft[2], draft[0]);
}
