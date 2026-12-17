using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowJoinOutputTests
{
    private static WorkflowDto SavedWorkflow() => new()
    {
        Id = "workflow-v2",
        Name = "Private release summary",
        VersionNumber = 2,
        PreviousVersionId = "workflow-v1",
        Steps =
        [
            new() { Name = "Notes", Goal = "Collect local release notes", Role = "documentation" },
            new() { Name = "Summary", Goal = "Summarize notes", Role = "documentation", DependsOnStepIndexes = [0] },
            new() { Name = "Coverage", Goal = "Summarize existing local test report", Role = "testing" },
        ],
    };

    [Fact]
    public void Join_appends_a_blank_step_with_exact_user_input_priority_without_touching_saved_workflow()
    {
        var saved = SavedWorkflow();
        var draft = WorkflowStepEditor.Copy(saved.Steps);
        var originalCards = draft.ToArray();
        var originalInputLists = draft.Select(static step => step.DependsOnStepIndexes).ToArray();

        var join = Assert.IsType<WorkflowStepEditor.FollowUpInsertion>(
            WorkflowStepEditor.JoinOutputsWithUndo(draft, 2, draft[2], 0, draft[0]));

        Assert.Equal(2, join.Source);
        Assert.Equal(3, join.Added.Position);
        for (int i = 0; i < originalCards.Length; i++)
        {
            Assert.Same(originalCards[i], draft[i]);
            Assert.Same(originalInputLists[i], draft[i].DependsOnStepIndexes);
        }
        Assert.Equal(new[] { 2, 0 }, draft[3].DependsOnStepIndexes);
        Assert.Empty(draft[3].Name);
        Assert.Empty(draft[3].Goal);
        Assert.Null(draft[3].Role);
        Assert.Equal(3, saved.Steps.Count);
        Assert.Equal("workflow-v1", saved.PreviousVersionId);
        Assert.Equal(new[] { 0 }, saved.Steps[1].DependsOnStepIndexes);

        // A real draft edit on an unrelated card survives removal of the new blank join.
        draft[1].Goal = "Review the existing local notes";
        Assert.True(join.Added.TryUndo(draft));
        Assert.False(join.Added.TryUndo(draft));
        Assert.Equal("Review the existing local notes", draft[1].Goal);
        Assert.Equal("Summarize notes", saved.Steps[1].Goal);
        Assert.Equal(new[] { 0 }, draft[1].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("out-of-range")]
    [InlineData("stale-first")]
    [InlineData("stale-second")]
    [InlineData("malformed-edge")]
    [InlineData("aliased-card")]
    [InlineData("at-capacity")]
    public void Join_refuses_unreviewed_or_invalid_drafts_without_a_partial_change(string problem)
    {
        var draft = WorkflowStepEditor.Copy(SavedWorkflow().Steps);
        int a = 0, b = 2;
        var first = draft[a];
        var second = draft[b];
        switch (problem)
        {
            case "duplicate": b = a; second = first; break;
            case "out-of-range": b = draft.Count; break;
            case "stale-first": draft[a] = WorkflowStepEditor.Copy([first])[0]; break;
            case "stale-second": draft[b] = WorkflowStepEditor.Copy([second])[0]; break;
            case "malformed-edge": draft[1].DependsOnStepIndexes = [2]; break;
            case "aliased-card": draft[1] = draft[0]; break;
            case "at-capacity":
                while (draft.Count < WorkflowStepEditor.MaximumSteps) draft.Add(new());
                break;
        }
        var originalCards = draft.ToArray();
        var originalEdges = draft.Select(static card => card.DependsOnStepIndexes.ToArray()).ToArray();

        Assert.Null(WorkflowStepEditor.JoinOutputsWithUndo(draft, a, first, b, second));

        Assert.Equal(originalCards, draft.ToArray());
        for (int i = 0; i < draft.Count; i++)
            Assert.Equal(originalEdges[i], draft[i].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("new-goal")]
    [InlineData("changed-input-order")]
    [InlineData("consumed-output")]
    [InlineData("replacement-card")]
    public void Join_undo_never_removes_an_edited_replaced_or_consumed_step(string change)
    {
        var draft = SavedWorkflow().Steps;
        var join = WorkflowStepEditor.JoinOutputsWithUndo(draft, 2, draft[2], 1, draft[1])!;
        int appended = join.Added.Position;
        switch (change)
        {
            case "new-goal": draft[appended].Goal = "Combine the local summaries"; break;
            case "changed-input-order": draft[appended].DependsOnStepIndexes.Reverse(); break;
            case "consumed-output": draft.Add(new() { DependsOnStepIndexes = [appended] }); break;
            case "replacement-card": draft[appended] = WorkflowStepEditor.Copy([draft[appended]])[0]; break;
        }
        var snapshot = draft.ToArray();
        Assert.False(join.Added.CanUndo(draft));
        Assert.False(join.Added.TryUndo(draft));
        Assert.Equal(snapshot, draft.ToArray());
    }
    [Fact]
    public void Join_preserves_all_selected_inputs_in_explicit_order_through_the_existing_step_limit()
    {
        var draft = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps - 1)
            .Select(i => new WorkflowStepTemplate { Name = $"Source {i}", Goal = $"Use input {i}" })
            .ToList();
        var original = draft.ToArray();
        var sources = draft.Select((card, index) => (index, card)).Reverse().ToArray();

        var join = Assert.IsType<WorkflowStepEditor.FollowUpInsertion>(
            WorkflowStepEditor.JoinOutputsWithUndo(draft, sources));

        Assert.Equal(WorkflowStepEditor.MaximumSteps, draft.Count);
        Assert.Equal(original, draft.Take(original.Length));
        Assert.Equal(sources.Select(source => source.index), draft[^1].DependsOnStepIndexes);
        Assert.Empty(draft[^1].Goal);
        Assert.Null(WorkflowStepEditor.JoinOutputsWithUndo(draft, sources));
        Assert.True(join.Added.TryUndo(draft));
        Assert.Equal(original, draft);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("future-self")]
    [InlineData("stale-third")]
    [InlineData("one-only")]
    public void Join_refuses_invalid_ordered_sources_atomically_even_after_valid_sources(string problem)
    {
        var draft = SavedWorkflow().Steps;
        (int, WorkflowStepTemplate)[] sources = [(0, draft[0]), (1, draft[1]), (2, draft[2])];
        switch (problem)
        {
            case "duplicate": sources[2] = sources[0]; break;
            case "future-self": sources[2] = (draft.Count, draft[2]); break;
            case "stale-third": draft[2] = WorkflowStepEditor.Copy([draft[2]])[0]; break;
            case "one-only": sources = sources[..1]; break;
        }
        var original = draft.ToArray();
        var inputs = draft.Select(card => card.DependsOnStepIndexes).ToArray();
        Assert.Null(WorkflowStepEditor.JoinOutputsWithUndo(draft, sources));
        Assert.Equal(original, draft);
        for (int i = 0; i < original.Length; i++) Assert.Same(inputs[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Join_editor_action_uses_exact_rendered_cards_and_never_queues_or_saves()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int start = view.IndexOf("join.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("rangeActions.Children.Add", start, StringComparison.Ordinal)];
        Assert.Contains("RangeVisitCurrent() && rendered == editorRender", view);
        Assert.Contains("!OwnsJoinEditor() || ordered.Count < 2", handler);
        Assert.Contains("JoinOutputsWithUndo(steps, ordered)", handler);
        Assert.Contains("lastFollowUp = joined;", handler);
        Assert.Contains("RenderSteps(joined.Added.Position, focusGoal: true);", handler);
        Assert.DoesNotContain("await ", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
        Assert.Contains("ordered.Add((index, joinSources[index]))", view);
        Assert.Contains("ReferenceEquals(steps[index], joinSources[index])", view);
        Assert.Contains("ordered.Any(source => source.Index == index)", view);
        Assert.Contains("WorkflowStepEditor.StepLabel(source.Card, source.Index", view);
        Assert.Contains("joinEditor.Expanding += (_, _) => refreshJoinLabels?.Invoke()", view);
    }
}
