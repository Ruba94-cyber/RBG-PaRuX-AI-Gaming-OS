using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowInvalidInputRepairTests
{
    private static WorkflowStepTemplate Card(string description, params int[] indices) =>
        new() { Name = description, Goal = description, DependsOnStepIndexes = [.. indices] };

    [Fact]
    public void Each_review_can_repair_only_one_card_and_preserves_valid_input_order()
    {
        WorkflowStepTemplate[] saved =
        [
            Card("first", -1),
            Card("second", 0),
            Card("third", 1, 1),
            Card("fourth", 2, 1, 2, 0, 3, -1, int.MaxValue)
        ];
        var draft = WorkflowStepEditor.Copy(saved);
        var first = Assert.IsType<WorkflowStepEditor.DraftInputRepairReview>(
            WorkflowStepEditor.ReviewDraftInputRepair(draft, 0, draft[0]));
        Assert.Equal(new[] { new WorkflowStepEditor.MalformedInput(0, -1, false) }, first.Removed);
        Assert.Empty(first.Kept);
        Assert.Equal(new[] { -1 }, draft[0].DependsOnStepIndexes);
        Assert.True(first.TryApply(draft));
        Assert.False(first.TryApply(draft));
        Assert.Empty(draft[0].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, draft[1].DependsOnStepIndexes);
        Assert.Equal(new[] { 1, 1 }, draft[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 1, 2, 0, 3, -1, int.MaxValue }, draft[3].DependsOnStepIndexes);

        var fourth = Assert.IsType<WorkflowStepEditor.DraftInputRepairReview>(
            WorkflowStepEditor.ReviewDraftInputRepair(draft, 3, draft[3]));
        Assert.Equal(new[] { 2, 1, 0 }, fourth.Kept);
        Assert.Equal(new[]
        {
            new WorkflowStepEditor.MalformedInput(2, 2, true),
            new WorkflowStepEditor.MalformedInput(4, 3, false),
            new WorkflowStepEditor.MalformedInput(5, -1, false),
            new WorkflowStepEditor.MalformedInput(6, int.MaxValue, false),
        }, fourth.Removed);
        Assert.True(fourth.TryApply(draft));
        Assert.Equal(new[] { 2, 1, 0 }, draft[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 1, 1 }, draft[2].DependsOnStepIndexes);

        var third = Assert.IsType<WorkflowStepEditor.DraftInputRepairReview>(
            WorkflowStepEditor.ReviewDraftInputRepair(draft, 2, draft[2]));
        Assert.True(third.TryApply(draft));
        Assert.Equal(new[] { 1 }, draft[2].DependsOnStepIndexes);
        Assert.True(WorkflowStepEditor.HasBoundedSavedSteps(draft));
        Assert.Equal(new[] { -1 }, saved[0].DependsOnStepIndexes);
        Assert.Equal(new[] { 1, 1 }, saved[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 1, 2, 0, 3, -1, int.MaxValue }, saved[3].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("moved card")]
    [InlineData("equal-looking clone")]
    [InlineData("raw approved input edits")]
    [InlineData("identical-looking replacement list")]
    [InlineData("other card changed")]
    public void Stale_or_replaced_exact_graph_cannot_apply_an_older_review(string mutation)
    {
        var draft = new List<WorkflowStepTemplate> { Card("one"), Card("two", 0, 0), Card("three", 1) };
        var review = Assert.IsType<WorkflowStepEditor.DraftInputRepairReview>(
            WorkflowStepEditor.ReviewDraftInputRepair(draft, 1, draft[1]));
        switch (mutation)
        {
            case "moved card": (draft[0], draft[1]) = (draft[1], draft[0]); break;
            case "equal-looking clone": draft[1] = Card("two", 0, 0); break;
            case "raw approved input edits": draft[1].DependsOnStepIndexes.Add(-1); break;
            case "identical-looking replacement list": draft[1].DependsOnStepIndexes = [0, 0]; break;
            case "other card changed": draft[2].DependsOnStepIndexes[0] = 0; break;
        }
        var before = draft.Select(card => card.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(review.TryApply(draft));
        for (int i = 0; i < draft.Count; i++) Assert.Equal(before[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Valid_cards_and_unknown_unbounded_or_aliased_shapes_do_not_produce_a_repair()
    {
        var first = Card("first");
        var bad = Card("bad", -1);
        var noMetadata = Card("unknown");
        noMetadata.DependsOnStepIndexes = null!;
        var oversized = Card("oversized", Enumerable.Repeat(-1, WorkflowStepEditor.MaximumSteps + 1).ToArray());
        Assert.Null(WorkflowStepEditor.ReviewDraftInputRepair([first, Card("second", 0)], 1, Card("second", 0)));
        Assert.Null(WorkflowStepEditor.ReviewDraftInputRepair([first], 0, first));
        Assert.Null(WorkflowStepEditor.ReviewDraftInputRepair([first, bad], 0, bad));
        Assert.Null(WorkflowStepEditor.ReviewDraftInputRepair([bad, noMetadata], 0, bad));
        Assert.Null(WorkflowStepEditor.ReviewDraftInputRepair([bad, oversized], 0, bad));
        Assert.Null(WorkflowStepEditor.ReviewDraftInputRepair([bad, bad], 0, bad));
        Assert.Empty(first.DependsOnStepIndexes);
        Assert.Equal(new[] { -1 }, bad.DependsOnStepIndexes);
    }

    [Fact]
    public void The_review_requires_the_same_open_visible_card_and_cannot_save_or_queue()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string path = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, path));
        int start = view.IndexOf("if (WorkflowStepEditor.MayNeedInputRepair", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("if (i > 0)", start, StringComparison.Ordinal); // reached even for the first card
        Assert.True(end > start);
        string repair = view[start..end];
        Assert.Contains("repairInputs.Expanding +=", repair);
        Assert.Contains("ReviewDraftInputRepair(steps, index, step)", repair);
        Assert.Contains("apply.Click +=", repair);
        Assert.Contains("!RangeVisitCurrent() || !OwnsRenderedStep() || !repairInputs.IsExpanded", repair);
        Assert.Contains("!ReferenceEquals(repairInputs.Content, reviewPanel)", repair);
        Assert.Contains("reviewedEpoch != reconnectDraftEpoch || !repair.TryApply(steps)", repair);
        Assert.Contains("Nothing was saved or run.", repair);
        Assert.DoesNotContain("WorkflowClient", repair);
        Assert.DoesNotContain("SaveAuthoringDraftAsync", repair);
        Assert.DoesNotContain("QueueSession", repair);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireEditorVisit();", view);
    }
}
