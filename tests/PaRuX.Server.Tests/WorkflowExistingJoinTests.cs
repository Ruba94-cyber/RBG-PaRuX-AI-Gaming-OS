using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowExistingJoinTests
{
    private static WorkflowDto Previous() => new()
    {
        Id = new string('a', 32), Name = "Private operations review", VersionNumber = 2,
        PreviousVersionId = new string('b', 32),
        Steps =
        [
            new() { Name = "Notes", Goal = "Summarize private notes", Role = "documentation" },
            new() { Name = "Evidence", Goal = "Read the local evidence", Role = "review", DependsOnStepIndexes = [0] },
            new() { Name = "Coverage", Goal = "Summarize the private test report", Role = "testing" },
            new() { Name = "Keep this", Goal = "Review the evidence", Role = "review", DependsOnStepIndexes = [1] },
            new() { Name = "Private draft", Goal = "Draft a private summary for {{input}}.", Role = "documentation", DependsOnStepIndexes = [1] },
            new() { Name = "Keep later", Goal = "Review this private draft", Role = "review", DependsOnStepIndexes = [4, 2] }
        ]
    };

    [Fact]
    public void Reviewed_order_changes_only_the_existing_draft_consumer_and_round_trips_into_local_preview()
    {
        var previous = Previous();
        string untouched = JsonSerializer.Serialize(previous);
        var draft = WorkflowStepEditor.Copy(previous.Steps);
        var cards = draft.ToArray();
        var originalLists = draft.Select(card => card.DependsOnStepIndexes).ToArray();
        var review = Assert.IsType<WorkflowStepEditor.ReviewedJoinedInputs>(
            WorkflowStepEditor.ReviewJoinedInputs(draft, Sources(draft), 4, draft[4], italian: false));
        Assert.Contains("Private draft", review.TargetLabel);
        Assert.Contains("Evidence", Assert.Single(review.Before));
        Assert.Collection(review.After, first => Assert.Contains("Coverage", first), second => Assert.Contains("Notes", second));
        Assert.Equal(new[] { 1 }, draft[4].DependsOnStepIndexes);

        var receipt = Assert.IsType<WorkflowStepEditor.JoinedInputChange>(review.TryApply(draft, true, 6, 6));
        for (int i = 0; i < draft.Count; i++)
        {
            Assert.Same(cards[i], draft[i]);
            if (i != 4) Assert.Same(originalLists[i], draft[i].DependsOnStepIndexes);
        }
        Assert.Equal(new[] { 2, 0 }, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 4, 2 }, draft[5].DependsOnStepIndexes);
        Assert.Null(review.TryApply(draft, true, 6, 6));
        Assert.Equal(untouched, JsonSerializer.Serialize(previous));

        Assert.Null(WorkflowStepEditor.ValidateForSave(previous.Name, previous.Description, draft, italian: false));
        var request = new CreateWorkflowRequest { Name = previous.Name, PreviousVersionId = previous.Id, Steps = WorkflowStepEditor.Copy(draft) };
        var decoded = JsonSerializer.Deserialize<CreateWorkflowRequest>(JsonSerializer.Serialize(request))!;
        var unsubmitted = new WorkflowDto
        {
            Id = new string('c', 32), Name = decoded.Name, VersionNumber = 3, PreviousVersionId = decoded.PreviousVersionId,
            Steps = decoded.Steps
        };
        var preview = Assert.IsType<WorkflowStepEditor.ExpandedStepReview>(WorkflowStepEditor.PreviewRunStep(unsubmitted, 4, "example"));
        Assert.Equal(new[] { 2, 0 }, preview.Dependencies);
        Assert.Equal("Draft a private summary for example.", preview.Goal);
        Assert.Equal("documentation", preview.RequestedRole);
        Assert.Equal(previous.Id, unsubmitted.PreviousVersionId);
        Assert.Equal(untouched, JsonSerializer.Serialize(previous));

        draft[4].Goal = "Keep this newer draft text.";
        draft[0].Name = "Keep this newer name.";
        Assert.True(receipt.TryUndo(draft));
        Assert.False(receipt.TryUndo(draft));
        Assert.Equal(new[] { 1 }, draft[4].DependsOnStepIndexes);
        Assert.Equal("Keep this newer draft text.", draft[4].Goal);
        Assert.Equal("Keep this newer name.", draft[0].Name);
        Assert.Equal(new[] { 2, 0 }, decoded.Steps[4].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("early")]
    [InlineData("self")]
    [InlineData("repeated")]
    [InlineData("wrong-target")]
    [InlineData("wrong-source")]
    [InlineData("malformed-graph")]
    [InlineData("same-order")]
    public void Refusal_does_not_change_any_draft_card(string reason)
    {
        var draft = Previous().Steps;
        int target = 4;
        var sources = Sources(draft);
        if (reason == "early") target = 1;
        if (reason == "self") target = 2;
        if (reason == "repeated") sources[0] = sources[1];
        if (reason == "wrong-source") sources[0] = (2, WorkflowStepEditor.Copy([draft[2]])[0]);
        if (reason == "malformed-graph") draft[5].DependsOnStepIndexes = [6];
        if (reason == "same-order") draft[4].DependsOnStepIndexes = [2, 0];
        var expected = reason == "wrong-target" ? WorkflowStepEditor.Copy([draft[target]])[0] : draft[target];
        string before = JsonSerializer.Serialize(draft);
        Assert.Null(WorkflowStepEditor.ReviewJoinedInputs(draft, sources, target, expected, false));
        Assert.Equal(before, JsonSerializer.Serialize(draft));
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("epoch")]
    [InlineData("replaced-card")]
    [InlineData("changed-old-input")]
    [InlineData("changed-source-goal")]
    [InlineData("changed-target-role")]
    [InlineData("changed-graph")]
    public void Old_confirmation_cannot_mutate_a_stale_graph_or_editor_visit(string reason)
    {
        var draft = Previous().Steps;
        var review = WorkflowStepEditor.ReviewJoinedInputs(draft, Sources(draft), 4, draft[4], false)!;
        if (reason == "replaced-card") draft[2] = WorkflowStepEditor.Copy([draft[2]])[0];
        if (reason == "changed-old-input") draft[1].Name = "A renamed existing predecessor";
        if (reason == "changed-source-goal") draft[2].Goal = "A different source goal";
        if (reason == "changed-target-role") draft[4].Role = "review";
        if (reason == "changed-graph") draft[3].DependsOnStepIndexes = [0, 1];
        string before = JsonSerializer.Serialize(draft);
        Assert.Null(review.TryApply(draft, reason != "retired", 10, reason == "epoch" ? 11 : 10));
        Assert.Equal(before, JsonSerializer.Serialize(draft));
    }

    [Fact]
    public void Full_draft_can_reorder_existing_wiring_without_unlocking_new_steps_or_stale_undo()
    {
        var draft = Previous().Steps;
        while (draft.Count < WorkflowStepEditor.MaximumSteps) draft.Add(new());
        var chosen = Sources(draft).ToList();
        Assert.True(WorkflowStepEditor.TryMoveJoinOutput(draft, chosen, 0, 2, draft[2], 1));
        Assert.Null(WorkflowStepEditor.JoinOutputsWithUndo(draft, chosen));
        var review = WorkflowStepEditor.ReviewJoinedInputs(draft, chosen, 4, draft[4], false)!;
        var change = Assert.IsType<WorkflowStepEditor.JoinedInputChange>(review.TryApply(draft, true, 0, 0));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, draft.Count);
        Assert.Equal(new[] { 0, 2 }, draft[4].DependsOnStepIndexes);
        draft[4].DependsOnStepIndexes = [0];
        Assert.False(change.TryUndo(draft));
        Assert.Equal(new[] { 0 }, draft[4].DependsOnStepIndexes);
    }

    [Fact]
    public void Existing_editor_changes_only_the_explicit_current_review_and_never_uses_a_client()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int begin = view.IndexOf("reviewJoinedInputs.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("void RefreshOrderButtons()", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string handlers = view[begin..end];
        Assert.Contains("exact.Before", handlers);
        Assert.Contains("exact.After", handlers);
        Assert.Contains("CurrentJoinTarget() != exact.Consumer", handlers);
        Assert.Contains("exact.TryApply(steps, CanChangeJoinSelection(), reviewedJoinEpoch, reconnectDraftEpoch)", handlers);
        Assert.Contains("RenderSteps(applied.Consumer, focusGoal: true)", handlers);
        Assert.Contains("rangeVisitRetired", view);
        Assert.Contains("joinEditor.Collapsed += (_, _) => ClearJoinedInputReview()", view);
        Assert.Contains("ordered.Max(source => source.Index) + 1", view);
        Assert.Contains("invalidateReviewedJoin?.Invoke()", view);
        Assert.DoesNotContain("await ", handlers);
        Assert.DoesNotContain("WorkflowClient", handlers);
    }

    [Fact]
    public void Append_merge_retains_existing_priority_deduplicates_and_undoes_only_the_same_graph()
    {
        var previous = Previous();
        var draft = WorkflowStepEditor.Copy(previous.Steps);
        draft[4].DependsOnStepIndexes = [3, 0];
        while (draft.Count < WorkflowStepEditor.MaximumSteps) draft.Add(new());
        var chosen = new[] { (2, draft[2]), (0, draft[0]), (1, draft[1]) };
        var review = Assert.IsType<WorkflowStepEditor.ReviewedJoinedInputs>(
            WorkflowStepEditor.ReviewJoinedInputs(draft, chosen, 4, draft[4], false, appendMissing: true));
        Assert.True(review.AppendMissing);
        Assert.Collection(review.Before, first => Assert.Contains("Keep this", first), second => Assert.Contains("Notes", second));
        Assert.Collection(review.After, first => Assert.Contains("Keep this", first), second => Assert.Contains("Notes", second),
            third => Assert.Contains("Coverage", third), fourth => Assert.Contains("Evidence", fourth));
        Assert.Equal(new[] { 3, 0 }, draft[4].DependsOnStepIndexes);

        var change = Assert.IsType<WorkflowStepEditor.JoinedInputChange>(review.TryApply(draft, true, 4, 4));
        Assert.Equal(new[] { 3, 0, 2, 1 }, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 1 }, previous.Steps[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 4, 2 }, draft[5].DependsOnStepIndexes);
        Assert.Null(WorkflowStepEditor.ReviewJoinedInputs(draft, chosen, 4, draft[4], false, appendMissing: true));
        Assert.True(change.TryUndo(draft));
        Assert.Equal(new[] { 3, 0 }, draft[4].DependsOnStepIndexes);
        Assert.False(change.TryUndo(draft));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("downstream")]
    [InlineData("previously-retained-source-changed")]
    [InlineData("malformed-graph")]
    [InlineData("stale-epoch")]
    [InlineData("changed-input-list")]
    public void Append_merge_refuses_unsafe_or_obsolete_reviews(string scenario)
    {
        var draft = Previous().Steps;
        draft[4].DependsOnStepIndexes = [3, 0];
        int target = scenario == "target" ? 2 : 4;
        var chosen = new[] { (scenario == "downstream" ? 5 : 2, scenario == "downstream" ? draft[5] : draft[2]), (0, draft[0]) };
        if (scenario == "malformed-graph") draft[4].DependsOnStepIndexes = [3, 3];
        var review = WorkflowStepEditor.ReviewJoinedInputs(draft, chosen, target, draft[target], false, appendMissing: true);
        if (scenario is "target" or "downstream" or "malformed-graph")
        {
            Assert.Null(review);
            return;
        }
        Assert.NotNull(review);
        if (scenario == "previously-retained-source-changed") draft[3].Goal = "A later change to the retained priority input.";
        if (scenario == "changed-input-list") draft[4].DependsOnStepIndexes = [0, 3];
        Assert.Null(review.TryApply(draft, true, 4, scenario == "stale-epoch" ? 5 : 4));
    }

    [Fact]
    public void Join_editor_mode_is_bound_to_the_exact_same_preview()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        Assert.Contains("keepJoinedInputs.Checked += (_, _) => ClearJoinedInputReview()", view);
        Assert.Contains("keepJoinedInputs.Unchecked += (_, _) => ClearJoinedInputReview()", view);
        Assert.Contains("appendMissing: keepJoinedInputs.IsChecked == true", view);
        Assert.Contains("exact.AppendMissing != (keepJoinedInputs.IsChecked == true)", view);
    }

    private static (int Index, WorkflowStepTemplate Card)[] Sources(IReadOnlyList<WorkflowStepTemplate> draft) =>
        [(2, draft[2]), (0, draft[0])];

}
