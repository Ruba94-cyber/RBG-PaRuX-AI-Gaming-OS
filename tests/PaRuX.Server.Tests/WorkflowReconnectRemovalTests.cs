using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowReconnectRemovalTests
{
    private static WorkflowStepTemplate Step(string name, params int[] inputs) =>
        new() { Name = name, Goal = "Neutral " + name, Role = "review", DependsOnStepIndexes = inputs.ToList() };

    private static List<WorkflowStepTemplate> Draft() =>
        [Step("Extract facts"), Step("Independent notes"), Step("Remove intermediary", 0),
         Step("Downstream A", 1, 2), Step("Keep unrelated", 1), Step("Downstream B", 2, 4, 3)];

    [Fact]
    public void Reconnection_preserves_each_exact_slot_and_all_unrelated_cards_and_round_trips()
    {
        var draft = Draft();
        var original = WorkflowStepEditor.Copy(draft);
        var survivors = draft.Where((_, index) => index != 2).ToArray();
        var review = Assert.IsType<WorkflowStepEditor.ReconnectRemovalReview>(
            WorkflowStepEditor.ReviewReconnectRemoval(draft, 2, draft[2], false));
        Assert.Equal("Step 1: Extract facts", review.SourceLabel);
        Assert.Equal("Step 3: Remove intermediary", review.RemovedLabel);
        Assert.Equal(new[] { (3, 1), (5, 0) }, review.Consumers.Select(c => (c.Position, c.InputOrdinal)));
        Assert.Equal(Json(original), Json(draft)); // Inspecting or cancelling does not edit anything.

        var receipt = Assert.IsType<WorkflowStepEditor.ReconnectedRemoval>(review.TryApply(draft));
        Assert.Null(review.TryApply(draft));
        Assert.Equal(survivors, draft.ToArray());
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 1 }, draft[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 0, 3, 2 }, draft[4].DependsOnStepIndexes);
        Assert.Equal(original.Where((_, index) => index != 2).Select(step => (step.Name, step.Goal, step.Role)),
            draft.Select(step => (step.Name, step.Goal, step.Role)));

        draft[4].Goal = "An edited survivor goal";
        draft[4].Role = "testing";
        original[5].Goal = draft[4].Goal;
        original[5].Role = draft[4].Role;
        Assert.True(receipt.TryUndo(draft));
        Assert.False(receipt.TryUndo(draft));
        Assert.Equal(Json(original), Json(draft));
    }

    [Theory]
    [InlineData("duplicate-source")]
    [InlineData("multiple-predecessors")]
    [InlineData("root")]
    [InlineData("unconsumed")]
    [InlineData("forward-edge")]
    [InlineData("repeated-edge")]
    [InlineData("repeated-card")]
    public void Unsupported_or_ambiguous_graph_never_gets_a_partial_preview_or_edit(string change)
    {
        var draft = Draft();
        int position = 2;
        switch (change)
        {
            case "duplicate-source": draft[5].DependsOnStepIndexes.Add(0); break;
            case "multiple-predecessors": draft[2].DependsOnStepIndexes.Add(1); break;
            case "root": position = 1; break;
            case "unconsumed": position = 5; break;
            case "forward-edge": draft[3].DependsOnStepIndexes.Add(5); break;
            case "repeated-edge": draft[5].DependsOnStepIndexes.Add(2); break;
            case "repeated-card": draft[4] = draft[3]; break;
        }
        string before = Json(draft);
        Assert.Null(WorkflowStepEditor.ReviewReconnectRemoval(draft, position, draft[position], false));
        Assert.Equal(before, Json(draft));
    }

    [Theory]
    [InlineData("consumer-input")]
    [InlineData("new-consumer")]
    [InlineData("card-copy")]
    [InlineData("goal")]
    [InlineData("role")]
    public void Any_stale_review_refuses_without_touching_the_new_draft(string change)
    {
        var draft = Draft();
        var review = WorkflowStepEditor.ReviewReconnectRemoval(draft, 2, draft[2], true)!;
        switch (change)
        {
            case "consumer-input": draft[5].DependsOnStepIndexes.Reverse(); break;
            case "new-consumer": draft[4].DependsOnStepIndexes.Add(2); break;
            case "card-copy": draft[3] = WorkflowStepEditor.Copy([draft[3]])[0]; break;
            case "goal": draft[2].Goal += " changed"; break;
            case "role": draft[0].Role = "testing"; break;
        }
        string before = Json(draft);
        Assert.Null(review.TryApply(draft));
        Assert.Equal(before, Json(draft));
    }

    [Fact]
    public void Undo_never_erases_a_new_dependency_change()
    {
        var draft = Draft();
        var receipt = WorkflowStepEditor.ReviewReconnectRemoval(draft, 2, draft[2], false)!.TryApply(draft)!;
        draft[4].DependsOnStepIndexes.Reverse();
        string before = Json(draft);
        Assert.False(receipt.CanUndo(draft));
        Assert.False(receipt.TryUndo(draft));
        Assert.Equal(before, Json(draft));
    }

    [Fact]
    public void Editor_requires_exact_explicit_confirmation_and_keeps_actions_in_the_local_draft()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("var review = WorkflowStepEditor.ReviewReconnectRemoval", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("if (dependents.Children.Count > 0", begin, StringComparison.Ordinal);
        string block = view[begin..end];
        Assert.Contains("ReconnectVisitCurrent() && rendered == editorRender", block);
        Assert.Contains("consumer.InputOrdinal + 1", block);
        Assert.Contains("exact.Consumers", block);
        int confirm = block.IndexOf("confirm.Click +=", StringComparison.Ordinal);
        int apply = block.IndexOf("exact.TryApply(steps)", StringComparison.Ordinal);
        Assert.True(confirm >= 0 && apply > confirm);
        Assert.Contains("reviewedEpoch != reconnectDraftEpoch", block);
        Assert.Contains("!reviewPanel.Children.Contains(confirm)", block);
        Assert.DoesNotContain("WorkflowClient", block);
        Assert.DoesNotContain("CreateAsync", block);
        Assert.DoesNotContain("RunAsync", block);
        Assert.Contains("undoReconnect.Click +=", view);
        Assert.Contains("!ticket.TryUndo(steps)", view);
    }

    private static string Json(List<WorkflowStepTemplate> steps) => System.Text.Json.JsonSerializer.Serialize(steps);
}
