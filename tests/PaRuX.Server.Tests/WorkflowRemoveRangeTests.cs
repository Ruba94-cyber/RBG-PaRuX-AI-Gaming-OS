using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRemoveRangeTests
{
    private static List<WorkflowStepTemplate> Draft() =>
    [
        new() { Name = "A", Goal = "Start" },
        new() { Name = "B", Goal = "Inspect", Role = "research", DependsOnStepIndexes = [0] },
        new() { Name = "C", Goal = "Summarize", DependsOnStepIndexes = [1, 0] },
        new() { Name = "D", Goal = "Prepare" },
        new() { Name = "E", Goal = "Review", DependsOnStepIndexes = [3, 0] }
    ];

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(0, 4)]
    [InlineData(0, 5)]
    [InlineData(2, 3)]
    public void Invalid_ranges_and_ranges_consumed_by_survivors_are_not_offered(int first, int last)
    {
        var cards = Draft();
        var original = cards.ToArray();
        Assert.Null(WorkflowStepEditor.ReviewRangeRemoval(cards, first, last));
        Assert.Equal(original, cards);
        Assert.Equal(new[] { 1, 0 }, cards[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 0 }, cards[4].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("goal")]
    [InlineData("role")]
    [InlineData("same-content replacement")]
    [InlineData("priorities")]
    [InlineData("new consumer")]
    public void Refusal_after_review_makes_no_edits(string change)
    {
        var cards = Draft();
        var review = WorkflowStepEditor.ReviewRangeRemoval(cards, 1, 2)!;
        switch (change)
        {
            case "name": cards[1].Name = "Revised"; break;
            case "goal": cards[2].Goal = "Revised"; break;
            case "role": cards[1].Role = "coding"; break;
            case "same-content replacement": cards[2] = WorkflowStepEditor.Copy(cards)[2]; break;
            case "priorities": cards[4].DependsOnStepIndexes.Reverse(); break;
            case "new consumer": cards[4].DependsOnStepIndexes.Add(2); break;
        }
        var before = cards.ToArray();
        int[] edges = cards[4].DependsOnStepIndexes.ToArray();
        Assert.Null(review.TryApply(cards));
        Assert.Equal(before, cards);
        Assert.Equal(edges, cards[4].DependsOnStepIndexes);
    }

    [Fact]
    public void Removes_an_internal_chain_and_undo_preserves_exact_remaining_cards_and_text_edits()
    {
        var cards = Draft();
        var before = cards.ToArray();
        var review = WorkflowStepEditor.ReviewRangeRemoval(cards, 1, 2)!;
        var undo = review.TryApply(cards)!;
        Assert.Equal(new[] { before[0], before[3], before[4] }, cards);
        Assert.Equal(new[] { 1, 0 }, cards[2].DependsOnStepIndexes);
        before[1].Goal = "Changed after removal";
        cards[1].Goal = "Edited survivor";
        Assert.True(undo.TryUndo(cards));
        Assert.Equal(new[] { "A", "B", "C", "D", "E" }, cards.Select(card => card.Name));
        Assert.Equal("Inspect", cards[1].Goal);
        Assert.Equal("research", cards[1].Role);
        Assert.Equal("Edited survivor", cards[3].Goal);
        Assert.Same(before[3], cards[3]);
        Assert.Equal(new[] { 1, 0 }, cards[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 0 }, cards[4].DependsOnStepIndexes);
        Assert.False(undo.TryUndo(cards));
        Assert.Null(review.TryApply(cards)); // Old confirmation cannot remove the restored copies.
    }

    [Fact]
    public void Undo_does_not_override_a_new_ordered_graph()
    {
        var cards = Draft();
        var undo = WorkflowStepEditor.ReviewRangeRemoval(cards, 1, 2)!.TryApply(cards)!;
        cards[2].DependsOnStepIndexes.Reverse();
        Assert.False(undo.CanUndo(cards));
        Assert.False(undo.TryUndo(cards));
        Assert.Equal(new[] { 0, 1 }, cards[2].DependsOnStepIndexes);
        Assert.Equal(3, cards.Count);
    }

    [Fact]
    public void Explicit_save_creates_one_new_version_and_round_trips_the_unmodified_prior_graph()
    {
        string folder = Path.Combine(Path.GetTempPath(), "parux-workflow-remove-range-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cards = Draft();
            var store = new WorkflowStore(folder);
            var original = store.Create(new() { Name = "Original", Steps = cards });
            Assert.NotNull(WorkflowStepEditor.ReviewRangeRemoval(cards, 1, 2)!.TryApply(cards));
            Assert.Single(store.List());
            var saved = store.Create(new() { Name = "Refined", Steps = cards, PreviousVersionId = original.Id });
            var reopened = new WorkflowStore(folder);
            var current = reopened.Get(saved.Id)!;
            Assert.Equal(original.Id, current.PreviousVersionId);
            Assert.Equal(new[] { "A", "D", "E" }, current.Steps.Select(card => card.Name));
            Assert.Equal(new[] { 1, 0 }, current.Steps[^1].DependsOnStepIndexes);
            Assert.Equal(new[] { "A", "B", "C", "D", "E" }, reopened.Get(original.Id)!.Steps.Select(card => card.Name));
            Assert.Equal(new[] { 3, 0 }, reopened.Get(original.Id)!.Steps[^1].DependsOnStepIndexes);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Desktop_preview_requires_explicit_local_remove_and_undo_without_save_or_run()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("void ReviewRemoval()", StringComparison.Ordinal);
        int click = view.IndexOf("removeRange.Click +=", StringComparison.Ordinal);
        string preview = view[start..click];
        Assert.Contains("ReviewRangeRemoval(steps, begin - 1, end - 1)", preview);
        Assert.Contains("StepLabel(steps[i], i, UiText.IsItalian)", preview);
        Assert.DoesNotContain("TryApply", preview);
        string remove = view[click..view.IndexOf("var removeEditor = ", click, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent() || rendered != editorRender", remove);
        Assert.Contains("confirmed.TryApply(steps)", remove);
        Assert.DoesNotContain("SaveAsync", remove);
        Assert.DoesNotContain("RunAsync", remove);
        int undoAt = view.IndexOf("undoRangeRemove.Click +=", StringComparison.Ordinal);
        string undo = view[undoAt..view.IndexOf("undoRangeMove.Click +=", undoAt, StringComparison.Ordinal)];
        Assert.Contains("removed.TryUndo(steps)", undo);
        Assert.DoesNotContain("await ", undo);
    }
}
