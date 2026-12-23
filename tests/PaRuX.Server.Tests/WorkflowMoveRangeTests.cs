using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowMoveRangeTests
{
    private static List<WorkflowStepTemplate> Draft() =>
    [
        new() { Name = "A", Goal = "Collect evidence." },
        new() { Name = "B", Goal = "Summarize input.", Role = "research", DependsOnStepIndexes = [0] },
        new() { Name = "C", Goal = "Inspect the summary.", DependsOnStepIndexes = [1, 0] },
        new() { Name = "D", Goal = "Summarize locally.", DependsOnStepIndexes = [0] },
        new() { Name = "E", Goal = "Review the results.", DependsOnStepIndexes = [2, 3] }
    ];

    [Fact]
    public void Move_preserves_exact_cards_and_ordered_input_sources_and_undo_preserves_text_edits()
    {
        var steps = Draft();
        var original = steps.ToArray();
        var review = Assert.IsType<WorkflowStepEditor.DraftRangeMoveReview>(WorkflowStepEditor.ReviewRangeMove(steps, 1, 2));
        Assert.Equal(new[] { 2 }, review.Destinations);
        Assert.Null(review.TryApply(steps, 0));
        Assert.Null(review.TryApply(steps, 1));
        Assert.Null(review.TryApply(steps, 3));
        Assert.Equal(original, steps);

        var ticket = Assert.IsType<WorkflowStepEditor.MovedDraftRange>(review.TryApply(steps, 2));
        Assert.Equal(new[] { original[0], original[3], original[1], original[2], original[4] }, steps);
        Assert.Equal(new[] { 2, 0 }, steps[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 1 }, steps[4].DependsOnStepIndexes);
        Assert.Equal("research", steps[2].Role);

        steps[2].Goal = "Edited after moving.";
        Assert.True(ticket.CanUndo(steps));
        Assert.True(ticket.TryUndo(steps));
        Assert.Equal(original, steps);
        Assert.Equal(new[] { 1, 0 }, steps[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 3 }, steps[4].DependsOnStepIndexes);
        Assert.Equal("Edited after moving.", steps[1].Goal);
        Assert.False(ticket.TryUndo(steps));
    }

    [Fact]
    public void Applies_a_leftward_move_whose_range_overlaps_its_original_positions()
    {
        var steps = Draft();
        var forward = WorkflowStepEditor.ReviewRangeMove(steps, 1, 2)!.TryApply(steps, 2);
        Assert.NotNull(forward);
        var backward = WorkflowStepEditor.ReviewRangeMove(steps, 2, 3)!.TryApply(steps, 1);
        Assert.NotNull(backward);
        Assert.Equal(new[] { "A", "B", "C", "D", "E" }, steps.Select(x => x.Name));
        Assert.Equal(new[] { 1, 0 }, steps[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 3 }, steps[4].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    [InlineData(0, 5)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Invalid_ranges_are_not_reviewed(int first, int last) =>
        Assert.Null(WorkflowStepEditor.ReviewRangeMove(Draft(), first, last));

    [Fact]
    public void No_valid_target_is_offered_for_a_bound_chain_or_the_whole_draft()
    {
        var steps = Draft();
        steps[3].DependsOnStepIndexes = [2];
        Assert.Empty(WorkflowStepEditor.ReviewRangeMove(steps, 1, 2)!.Destinations);
        Assert.Empty(WorkflowStepEditor.ReviewRangeMove(steps, 0, 4)!.Destinations);
        steps[3].DependsOnStepIndexes = [2, 2];
        Assert.Null(WorkflowStepEditor.ReviewRangeMove(steps, 1, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Review_and_undo_refuse_reordered_inputs_even_when_the_topology_is_still_valid(bool afterMove)
    {
        var steps = Draft();
        var review = WorkflowStepEditor.ReviewRangeMove(steps, 1, 2)!;
        var ticket = afterMove ? review.TryApply(steps, 2) : null;
        steps[^1].DependsOnStepIndexes.Reverse();
        var before = steps.ToArray();
        var inputs = steps[^1].DependsOnStepIndexes.ToArray();
        if (afterMove)
        {
            Assert.NotNull(ticket);
            Assert.False(ticket!.CanUndo(steps));
            Assert.False(ticket.TryUndo(steps));
        }
        else Assert.Null(review.TryApply(steps, 2));
        Assert.Equal(before, steps);
        Assert.Equal(inputs, steps[^1].DependsOnStepIndexes);
    }

    [Fact]
    public void Exact_review_refuses_a_replaced_card_with_equivalent_fields()
    {
        var steps = Draft();
        var review = WorkflowStepEditor.ReviewRangeMove(steps, 1, 2)!;
        steps[2] = WorkflowStepEditor.Copy(steps)[2];
        Assert.Null(review.TryApply(steps, 2));
        Assert.Equal(new[] { "A", "B", "C", "D", "E" }, steps.Select(x => x.Name));
    }

    [Fact]
    public void Desktop_move_and_undo_only_mutate_the_visible_draft()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("moveRange.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string click = view[start..view.IndexOf("var rangeEditor = ", start, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent() || rendered != editorRender", click);
        Assert.Contains("review.TryApply(steps, position - 1)", click);
        Assert.Contains("RenderSteps(position - 1, focusGoal: true)", click);
        Assert.DoesNotContain("SaveAsync", click);
        Assert.DoesNotContain("RunAsync", click);
        int undo = view.IndexOf("undoRangeMove.Click +=", StringComparison.Ordinal);
        Assert.True(undo >= 0);
        string undoClick = view[undo..view.IndexOf("undoMove.Click +=", undo, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent()", undoClick);
        Assert.Contains("!ticket.TryUndo(steps)", undoClick);
        Assert.DoesNotContain("await ", undoClick);
    }

    [Fact]
    public void Explicit_new_version_round_trips_order_and_priority_without_rewriting_the_previous_version()
    {
        string folder = Path.Combine(Path.GetTempPath(), "parux-range-move-" + Guid.NewGuid().ToString("N"));
        try
        {
            var steps = Draft();
            var store = new WorkflowStore(folder);
            var prior = store.Create(new() { Name = "Original", Steps = steps });
            var ticket = WorkflowStepEditor.ReviewRangeMove(steps, 1, 2)!.TryApply(steps, 2);
            Assert.NotNull(ticket);
            Assert.Single(store.List()); // Staging a move does not write a workflow version.
            var saved = store.Create(new() { Name = "Reordered", Steps = steps, PreviousVersionId = prior.Id });

            var reopened = new WorkflowStore(folder);
            var loaded = reopened.Get(saved.Id)!;
            Assert.Equal(2, loaded.VersionNumber);
            Assert.Equal(prior.Id, loaded.PreviousVersionId);
            Assert.Equal(new[] { "A", "D", "B", "C", "E" }, loaded.Steps.Select(x => x.Name));
            Assert.Equal(new[] { 3, 1 }, loaded.Steps[4].DependsOnStepIndexes);
            Assert.Equal("research", loaded.Steps[2].Role);
            Assert.Equal(new[] { "A", "B", "C", "D", "E" }, reopened.Get(prior.Id)!.Steps.Select(x => x.Name));
            Assert.Equal(new[] { 2, 3 }, reopened.Get(prior.Id)!.Steps[4].DependsOnStepIndexes);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
