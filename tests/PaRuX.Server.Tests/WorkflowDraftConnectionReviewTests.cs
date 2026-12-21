using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftConnectionReviewTests
{
    [Fact]
    public void Connected_choices_are_typed_unique_and_keep_input_priority()
    {
        WorkflowStepTemplate[] draft =
        [
            Card(), Card(0), Card(0), Card(2, 1), Card(3), Card(4, 3), Card(4), Card()
        ];
        var review = Assert.IsType<WorkflowStepEditor.DraftConnectionReview>(
            WorkflowStepEditor.CaptureDraftConnections(draft, 3, draft[3]));
        Assert.Equal(new[]
        {
            (2, WorkflowStepEditor.DraftConnectionKind.DirectInput),
            (1, WorkflowStepEditor.DraftConnectionKind.DirectInput),
            (0, WorkflowStepEditor.DraftConnectionKind.IndirectInput),
            (4, WorkflowStepEditor.DraftConnectionKind.DirectConsumer),
            (5, WorkflowStepEditor.DraftConnectionKind.DirectConsumer),
            (6, WorkflowStepEditor.DraftConnectionKind.IndirectConsumer)
        }, review.Choices.Select(choice => (choice.Index, choice.Kind)));
        Assert.All(review.Choices, choice =>
        {
            Assert.Same(draft[choice.Index], choice.Step);
            Assert.True(review.CanNavigate(draft, choice));
        });
        Assert.False(review.CanNavigate(draft, review.Choices[0] with { }));
        Assert.All(draft, step => Assert.Equal("Synthetic goal", step.Goal));
    }

    [Fact]
    public void Priority_changes_and_replacement_cards_require_a_new_review_not_a_reused_choice()
    {
        WorkflowStepTemplate[] draft = [Card(), Card(), Card(0, 1)];
        var reviewed = WorkflowStepEditor.CaptureDraftConnections(draft, 2, draft[2])!;
        var first = reviewed.Choices[0];
        draft[2].DependsOnStepIndexes = [1, 0];
        Assert.False(reviewed.Matches(draft));
        Assert.False(reviewed.CanNavigate(draft, first));
        var after = WorkflowStepEditor.CaptureDraftConnections(draft, 2, draft[2])!;
        Assert.Equal(new[] { 1, 0 }, after.Choices.Select(choice => choice.Index));
        Assert.False(after.CanNavigate(draft, first));
        Assert.True(after.CanNavigate(draft, after.Choices[0]));

        draft[1] = Card(); // Same visible text and ordinal, different card identity.
        Assert.False(after.CanNavigate(draft, after.Choices[0]));
    }

    [Fact]
    public void Isolated_and_unsafe_graphs_never_offer_a_destination()
    {
        WorkflowStepTemplate[] empty = [Card()];
        Assert.Empty(WorkflowStepEditor.CaptureDraftConnections(empty, 0, empty[0])!.Choices);
        Assert.Null(WorkflowStepEditor.CaptureDraftConnections(empty, 0, Card()));
        Assert.Null(WorkflowStepEditor.CaptureDraftConnections(empty, 1, empty[0]));
        Assert.Null(WorkflowStepEditor.CaptureDraftConnections([empty[0], empty[0]], 0, empty[0]));
        Assert.Null(WorkflowStepEditor.CaptureDraftConnections([empty[0], Card(0, 0)], 0, empty[0]));
        Assert.Null(WorkflowStepEditor.CaptureDraftConnections([empty[0], Card(1)], 0, empty[0]));
        Assert.Null(WorkflowStepEditor.CaptureDraftConnections([empty[0], Card(3)], 0, empty[0]));
    }

    private static WorkflowStepTemplate Card(params int[] edges) =>
        new() { Name = "Synthetic step", Goal = "Synthetic goal", DependsOnStepIndexes = edges.ToList() };
}
