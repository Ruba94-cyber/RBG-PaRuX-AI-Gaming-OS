using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowInputReplacementUndoTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Undo_restores_the_original_ordinal_while_preserving_current_text_and_other_edges(int ordinal)
    {
        List<WorkflowStepTemplate> draft = MakeDraft();
        var originalOrder = draft.ToArray();
        int[] originalInputs = draft[4].DependsOnStepIndexes.ToArray();
        int original = originalInputs[ordinal];
        var ticket = Assert.IsType<WorkflowStepEditor.ReplacedInput>(
            WorkflowStepEditor.TryReplaceDependencyWithUndo(draft, 4, original, 3,
                draft[4], draft[original], draft[3], originalInputs));
        Assert.Equal(3, draft[4].DependsOnStepIndexes[ordinal]);
        draft[4].Goal = "updated goal";
        draft[original].Name = "updated source name";
        Assert.True(ticket.Matches(draft));
        Assert.True(ticket.TryUndo(draft));
        Assert.Equal(originalOrder, draft);
        Assert.Equal(originalInputs, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 4, 0 }, draft[5].DependsOnStepIndexes);
        Assert.Equal("updated goal", draft[4].Goal);
        Assert.Equal("updated source name", draft[original].Name);
        Assert.False(ticket.TryUndo(draft));
    }

    [Theory]
    [InlineData("replace-card")]
    [InlineData("move-cards")]
    [InlineData("remove-card")]
    [InlineData("changed-order")]
    [InlineData("changed-other-edge")]
    [InlineData("replace-again")]
    [InlineData("clone")]
    public void Undo_refuses_changed_graphs_without_mutating_current_cards_or_edges(string change)
    {
        List<WorkflowStepTemplate> draft = MakeDraft();
        var ticket = Assert.IsType<WorkflowStepEditor.ReplacedInput>(
            WorkflowStepEditor.TryReplaceDependencyWithUndo(draft, 4, 0, 3,
                draft[4], draft[0], draft[3], [2, 0, 1]));
        switch (change)
        {
            case "replace-card": draft[0] = new(); break;
            case "move-cards": (draft[0], draft[1]) = (draft[1], draft[0]); break;
            case "remove-card": draft.RemoveAt(5); break;
            case "changed-order": draft[4].DependsOnStepIndexes.Reverse(); break;
            case "changed-other-edge": draft[5].DependsOnStepIndexes.Remove(0); break;
            case "replace-again":
                Assert.True(WorkflowStepEditor.TryReplaceDependency(draft, 4, 3, 0,
                    draft[4], draft[3], draft[0], [2, 3, 1]));
                break;
            case "clone": draft = WorkflowStepEditor.Copy(draft); break;
        }
        var cards = draft.ToArray();
        var edges = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(ticket.Matches(draft));
        Assert.False(ticket.TryUndo(draft));
        Assert.Equal(cards, draft);
        for (int i = 0; i < edges.Length; i++)
            Assert.Equal(edges[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Stale_replacement_review_does_not_create_an_undo_ticket()
    {
        List<WorkflowStepTemplate> draft = MakeDraft();
        Assert.Null(WorkflowStepEditor.TryReplaceDependencyWithUndo(draft, 4, 0, 3,
            draft[4], draft[0], draft[3], [0, 1, 2]));
        Assert.Equal(new[] { 2, 0, 1 }, draft[4].DependsOnStepIndexes);
    }

    [Fact]
    public void Undo_control_stays_local_and_retires_its_ticket_before_attempting_restore()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("undoReplacement.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("undoSplice.Click", start, StringComparison.Ordinal)];
        Assert.Contains("lastReplacement = null;", handler);
        Assert.Contains("!ticket.TryUndo(steps)", handler);
        Assert.Contains("RenderSteps(ticket.Consumer, focusDependency: ticket.Original);", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
        Assert.Contains("if (lastReplacement is { } ticket && !ticket.Matches(steps))", view);
        Assert.Contains("lastReplacement = replaced;", view);
        Assert.Contains("panel.Children.Add(undoReplacement);", view);
    }

    private static List<WorkflowStepTemplate> MakeDraft() =>
        [new(), new(), new(), new(), new() { DependsOnStepIndexes = [2, 0, 1] },
            new() { DependsOnStepIndexes = [4, 0] }];
}
