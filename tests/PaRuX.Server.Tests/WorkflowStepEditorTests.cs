using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowStepEditorTests
{
    [Fact]
    public void Editing_a_copy_preserves_existing_version_and_every_step_field()
    {
        WorkflowStepTemplate[] previous =
        [
            new() { Name = "Plan", Goal = "Plan {{input}}", Role = null },
            new() { Name = "Review", Goal = "Review exactly.\nKeep this formatting.", Role = "ui-verification", DependsOnStepIndexes = [0] }
        ];
        var draft = WorkflowStepEditor.Copy(previous);

        Assert.Null(draft[0].Role);
        Assert.Equal(previous[1].Name, draft[1].Name);
        Assert.Equal(previous[1].Goal, draft[1].Goal);
        Assert.Equal("ui-verification", draft[1].Role);
        Assert.Equal(new[] { 0 }, draft[1].DependsOnStepIndexes);
        draft[1].Goal = "Revised goal";
        draft[1].DependsOnStepIndexes.Clear();
        Assert.Equal("Review exactly.\nKeep this formatting.", previous[1].Goal);
        Assert.Equal(new[] { 0 }, previous[1].DependsOnStepIndexes);
    }

    [Fact]
    public void Remove_blockers_report_only_exact_direct_consumers_in_draft_order()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Name = "Collect" },
            new() { Name = " Review ", DependsOnStepIndexes = [0] },
            new() { Name = "Write", DependsOnStepIndexes = [1] },
            new() { Name = "Review", DependsOnStepIndexes = [2, 0] },
            new() { Name = "  ", DependsOnStepIndexes = [0] }
        };
        var originalEdges = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();

        int[] blockers = WorkflowStepEditor.DirectDependentIndexes(draft, 0).ToArray();
        Assert.Equal(new[] { 1, 3, 4 }, blockers);
        Assert.Equal(new[] { "Step 2: Review", "Step 4: Review", "Step 5" },
            blockers.Select(i => WorkflowStepEditor.StepLabel(draft[i], i, italian: false)));
        Assert.Equal(new[] { "Passaggio 2: Review", "Passaggio 4: Review", "Passaggio 5" },
            blockers.Select(i => WorkflowStepEditor.StepLabel(draft[i], i, italian: true)));
        Assert.False(WorkflowStepEditor.TryRemove(draft, 0));
        Assert.Equal(5, draft.Count);
        for (int i = 0; i < draft.Count; i++)
            Assert.Equal(originalEdges[i], draft[i].DependsOnStepIndexes);
        Assert.Empty(WorkflowStepEditor.DirectDependentIndexes(draft, -1));
        Assert.Empty(WorkflowStepEditor.DirectDependentIndexes(draft, 5));

        // Explicit unchecking replaces a blocker list produced before the edit.
        draft[1].DependsOnStepIndexes.Clear();
        Assert.Equal(new[] { 3, 4 }, WorkflowStepEditor.DirectDependentIndexes(draft, 0));
    }

    [Fact]
    public void Removing_a_step_never_silently_drops_dependencies_and_remaps_retained_edges()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Name = "First", Goal = "Plan" },
            new() { Name = "Unused", Goal = "Notes" },
            new() { Name = "Build", Goal = "Build", DependsOnStepIndexes = [0] },
            new() { Name = "Review", Goal = "Review", DependsOnStepIndexes = [2, 0] }
        };
        Assert.False(WorkflowStepEditor.TryRemove(draft, 0));
        Assert.False(WorkflowStepEditor.TryRemove(draft, 2));
        Assert.Equal(4, draft.Count);
        Assert.True(WorkflowStepEditor.TryRemove(draft, 1));
        Assert.Equal(new[] { "First", "Build", "Review" }, draft.Select(step => step.Name));
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Moving_independent_steps_preserves_the_exact_dependency_targets(int from, int to)
    {
        var first = new WorkflowStepTemplate { Goal = "Collect names", Role = "research" };
        var second = new WorkflowStepTemplate { Goal = "Read supplied notes", Role = "review" };
        var review = new WorkflowStepTemplate { Goal = "Summarize", DependsOnStepIndexes = [0, 1] };
        var draft = new List<WorkflowStepTemplate> { first, second, review };

        Assert.True(WorkflowStepEditor.TryMoveAdjacent(draft, from, to));
        Assert.Same(second, draft[0]);
        Assert.Same(first, draft[1]);
        Assert.Same(review, draft[2]);
        Assert.Equal(new[] { 1, 0 }, review.DependsOnStepIndexes);
        Assert.Same(first, draft[review.DependsOnStepIndexes[0]]);
        Assert.Same(second, draft[review.DependsOnStepIndexes[1]]);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(0, 2)]
    [InlineData(2, 3)]
    public void Refused_moves_leave_the_exact_draft_unchanged(int from, int to)
    {
        var first = new WorkflowStepTemplate { Goal = "Collect notes" };
        var second = new WorkflowStepTemplate { Goal = "Review notes", DependsOnStepIndexes = [0] };
        var third = new WorkflowStepTemplate { Goal = "Summarize", DependsOnStepIndexes = [0, 1] };
        var draft = new List<WorkflowStepTemplate> { first, second, third };

        Assert.False(WorkflowStepEditor.TryMoveAdjacent(draft, from, to));
        Assert.Equal(new[] { first, second, third }, draft);
        Assert.Equal(new[] { 0 }, second.DependsOnStepIndexes);
        Assert.Equal(new[] { 0, 1 }, third.DependsOnStepIndexes);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    public void Direct_move_preserves_the_exact_version_fields_and_ordered_edges_across_multiple_slots(int from, int to)
    {
        WorkflowStepTemplate[] previous =
        [
            new() { Name = "A", Goal = "Observe A", Role = "research" },
            new() { Name = "B", Goal = "Observe B", Role = "unlisted" },
            new() { Name = "C", Goal = "Review B", DependsOnStepIndexes = [1] },
            new() { Name = "D", Goal = "Observe D", Role = "review" },
            new() { Name = "Result", Goal = "Draft", DependsOnStepIndexes = [3, 1, 0, 2] }
        ];
        var draft = WorkflowStepEditor.Copy(previous);

        Assert.True(WorkflowStepEditor.TryMoveTo(draft, from, to));
        Assert.Equal(from == 0 ? new[] { "B", "C", "D", "A", "Result" } : new[] { "D", "A", "B", "C", "Result" },
            draft.Select(step => step.Name));
        foreach (var step in draft)
        {
            var original = Assert.Single(previous, candidate => candidate.Name == step.Name);
            Assert.Equal(original.Goal, step.Goal);
            Assert.Equal(original.Role, step.Role);
            Assert.Equal(original.DependsOnStepIndexes.Select(index => previous[index].Name),
                step.DependsOnStepIndexes.Select(index => draft[index].Name));
        }
        Assert.Equal(new[] { "A", "B", "C", "D", "Result" }, previous.Select(step => step.Name));
        Assert.Equal(new[] { 3, 1, 0, 2 }, previous[4].DependsOnStepIndexes);
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
    }

    [Fact]
    public void Direct_move_across_a_dependent_step_is_atomic_even_when_an_initial_pair_could_swap()
    {
        var root = new WorkflowStepTemplate { Name = "Root", Goal = "Read notes" };
        var peer = new WorkflowStepTemplate { Name = "Peer", Goal = "Read metadata" };
        var child = new WorkflowStepTemplate { Name = "Child", Goal = "Review notes", DependsOnStepIndexes = [0] };
        var draft = new List<WorkflowStepTemplate> { root, peer, child };
        var edges = child.DependsOnStepIndexes;

        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 0, 2));
        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 2, 0));
        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 0, 0));
        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 0, 3));
        Assert.Equal(new[] { root, peer, child }, draft);
        Assert.Same(edges, child.DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, edges);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Inserting_a_blank_card_keeps_existing_edges_and_does_not_infer_new_ones(int position)
    {
        WorkflowStepTemplate[] original =
        [
            new() { Name = "Collect", Goal = "Collect notes" },
            new() { Name = "Review", Goal = "Review those notes", Role = "review", DependsOnStepIndexes = [0] },
            new() { Name = "Draft", Goal = "Draft the report", DependsOnStepIndexes = [1, 0] }
        ];
        var draft = WorkflowStepEditor.Copy(original);
        var existing = draft.ToArray();
        Assert.True(WorkflowStepEditor.TryInsertBlank(draft, position));

        var inserted = draft[position];
        Assert.Empty(inserted.Name);
        Assert.True(string.IsNullOrEmpty(inserted.Goal));
        Assert.Null(inserted.Role);
        Assert.Empty(inserted.DependsOnStepIndexes);
        Assert.NotNull(WorkflowStepEditor.Validate("Workflow", draft, italian: false));
        inserted.Goal = "Independent notes";
        Assert.Null(WorkflowStepEditor.Validate("Workflow", draft, italian: false));
        Assert.Equal(existing, draft.Where(card => !ReferenceEquals(card, inserted)));
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i].DependsOnStepIndexes.Select(edge => existing[edge]),
                existing[i].DependsOnStepIndexes.Select(edge => draft[edge]));
    }

    [Fact]
    public void Invalid_insertions_leave_the_exact_draft_unchanged()
    {
        var first = new WorkflowStepTemplate { Goal = "Read notes" };
        var malformed = new WorkflowStepTemplate { Goal = "Review", DependsOnStepIndexes = [0, 0] };
        var draft = new List<WorkflowStepTemplate> { first, malformed };
        var edges = malformed.DependsOnStepIndexes;
        Assert.False(WorkflowStepEditor.TryInsertBlank(draft, -1));
        Assert.False(WorkflowStepEditor.TryInsertBlank(draft, 3));
        Assert.False(WorkflowStepEditor.TryInsertBlank(draft, 1));
        Assert.Equal(new[] { first, malformed }, draft);
        Assert.Same(edges, malformed.DependsOnStepIndexes);
        Assert.Equal(new[] { 0, 0 }, edges);

        var full = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps)
            .Select(_ => new WorkflowStepTemplate()).ToList();
        Assert.False(WorkflowStepEditor.TryInsertBlank(full, 17));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, full.Count);
    }

    [Fact]
    public void Inserted_card_is_independent_after_saving_a_revision_and_materializing_tasks()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-workflow-insert-");
        try
        {
            var tasks = new TaskStore(temp.FullName);
            var service = new WorkflowService(new WorkflowStore(temp.FullName), tasks);
            var previous = service.Create(new CreateWorkflowRequest
            {
                Name = "Workflow",
                Steps =
                [
                    new() { Name = "Collect", Goal = "Collect local notes", Role = "research" },
                    new() { Name = "Review", Goal = "Review {{input}}", Role = "review", DependsOnStepIndexes = [0] }
                ]
            });
            var draft = WorkflowStepEditor.Copy(previous.Steps);
            Assert.True(WorkflowStepEditor.TryInsertBlank(draft, 0));
            draft[0].Name = "Check scope";
            draft[0].Goal = "Check local scope";
            var revision = service.Create(new CreateWorkflowRequest
            {
                Name = previous.Name, PreviousVersionId = previous.Id, Steps = draft
            });
            Assert.Empty(tasks.List());

            tasks = new TaskStore(temp.FullName);
            service = new WorkflowService(new WorkflowStore(temp.FullName), tasks);
            Assert.Equal(new[] { "Collect", "Review" }, service.Get(previous.Id)!.Steps.Select(step => step.Name));
            var run = service.Run(revision.Id, new RunWorkflowRequest { Input = "local notes" });
            Assert.Equal(3, run.CreatedTaskIds.Count);
            var materialized = run.CreatedTaskIds.Select(id => Assert.IsType<AgentTaskDto>(tasks.Get(id))).ToArray();
            Assert.All(materialized, task => Assert.Equal(AgentTaskStatus.Queued, task.Status));
            Assert.Empty(materialized[0].DependsOnTaskIds);
            Assert.Empty(materialized[1].DependsOnTaskIds);
            Assert.Equal(materialized[1].Id, Assert.Single(materialized[2].DependsOnTaskIds));
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(temp.FullName, "workflows.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(temp.FullName, "orchestrator.db"));
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Duplicating_a_step_keeps_existing_dependents_bound_to_the_original_cards()
    {
        WorkflowStepTemplate[] previous =
        [
            new() { Name = "Collect", Goal = "Collect source notes" },
            new() { Name = "Review", Goal = "Review {{input}}\nKeep formatting.", Role = "review", DependsOnStepIndexes = [0] },
            new() { Name = "Write", Goal = "Write a draft", DependsOnStepIndexes = [1] },
            new() { Name = "Check", Goal = "Check local draft", DependsOnStepIndexes = [2, 0, 1] }
        ];
        var draft = WorkflowStepEditor.Copy(previous);
        var originalDraft = draft.ToArray();
        Assert.True(WorkflowStepEditor.TryDuplicate(draft, 1));

        Assert.Equal(5, draft.Count);
        Assert.Same(originalDraft[0], draft[0]);
        Assert.Same(originalDraft[1], draft[1]);
        Assert.Same(originalDraft[2], draft[3]);
        Assert.Same(originalDraft[3], draft[4]);
        Assert.Equal(new[] { 1 }, draft[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 0, 1 }, draft[4].DependsOnStepIndexes);
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));

        WorkflowStepTemplate copy = draft[2], source = draft[1];
        Assert.NotSame(source, copy);
        Assert.Equal(source.Name, copy.Name);
        Assert.Equal(source.Goal, copy.Goal);
        Assert.Equal(source.Role, copy.Role);
        Assert.Equal(new[] { 0 }, copy.DependsOnStepIndexes);
        Assert.NotSame(source.DependsOnStepIndexes, copy.DependsOnStepIndexes);

        copy.Name = "Extra review";
        copy.Goal = "A different goal";
        copy.Role = "testing";
        copy.DependsOnStepIndexes.Clear();
        Assert.Equal("Review", source.Name);
        Assert.Equal("Review {{input}}\nKeep formatting.", source.Goal);
        Assert.Equal("review", source.Role);
        Assert.Equal(new[] { 0 }, source.DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 0, 1 }, previous[3].DependsOnStepIndexes);
        Assert.Equal(4, previous.Length);
    }

    [Fact]
    public void Persisted_revision_materializes_dependents_of_the_original_not_the_duplicate()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-workflow-duplicate-");
        try
        {
            var tasks = new TaskStore(temp.FullName);
            var service = new WorkflowService(new WorkflowStore(temp.FullName), tasks);
            var previous = service.Create(new CreateWorkflowRequest
            {
                Name = "Review workflow",
                Steps =
                [
                    new() { Name = "Collect", Goal = "Collect local notes", Role = "research" },
                    new() { Name = "Review", Goal = "Read {{input}}", Role = "review", DependsOnStepIndexes = [0] },
                    new() { Name = "Write", Goal = "Summarize the review", Role = "documentation", DependsOnStepIndexes = [1] },
                    new() { Name = "Check", Goal = "Check the summary", Role = "testing", DependsOnStepIndexes = [2, 1] }
                ]
            });

            WorkflowDto persisted = Assert.IsType<WorkflowDto>(service.Get(previous.Id));
            var draft = WorkflowStepEditor.Copy(persisted.Steps);
            Assert.True(WorkflowStepEditor.TryDuplicate(draft, 1));
            draft[2].Name = "Extra review";
            draft[2].Goal = "Compare {{input}}";
            var revision = service.Create(new CreateWorkflowRequest
            {
                Name = persisted.Name, PreviousVersionId = persisted.Id, Steps = draft
            });
            Assert.Empty(tasks.List());

            // Open the SQLite data through fresh stores and materialize tasks without a scheduler.
            tasks = new TaskStore(temp.FullName);
            service = new WorkflowService(new WorkflowStore(temp.FullName), tasks);
            WorkflowDto stillPrevious = Assert.IsType<WorkflowDto>(service.Get(previous.Id));
            WorkflowDto saved = Assert.IsType<WorkflowDto>(service.Get(revision.Id));
            Assert.Equal(1, stillPrevious.VersionNumber);
            Assert.Null(stillPrevious.PreviousVersionId);
            Assert.Equal(persisted.UpdatedUtc, stillPrevious.UpdatedUtc);
            Assert.Equal(new[] { "Collect", "Review", "Write", "Check" }, stillPrevious.Steps.Select(step => step.Name));
            Assert.Equal(new[] { 1 }, stillPrevious.Steps[2].DependsOnStepIndexes);
            Assert.Equal(new[] { 2, 1 }, stillPrevious.Steps[3].DependsOnStepIndexes);
            Assert.Equal(2, saved.VersionNumber);
            Assert.Equal(previous.Id, saved.PreviousVersionId);

            var run = service.Run(saved.Id, new RunWorkflowRequest { Input = "local notes" });
            Assert.Equal(saved.Id, run.WorkflowId);
            Assert.Equal(5, run.CreatedTaskIds.Count);
            var materialized = run.CreatedTaskIds.Select(id => Assert.IsType<AgentTaskDto>(tasks.Get(id))).ToArray();
            Assert.All(materialized, task => Assert.Equal(AgentTaskStatus.Queued, task.Status));
            Assert.Equal("Read local notes", materialized[1].Goal);
            Assert.Equal("Compare local notes", materialized[2].Goal);
            Assert.Equal(materialized[0].Id, Assert.Single(materialized[2].DependsOnTaskIds));
            Assert.Equal(materialized[1].Id, Assert.Single(materialized[3].DependsOnTaskIds));
            Assert.Equal(new[] { materialized[3].Id, materialized[1].Id }.Order(),
                materialized[4].DependsOnTaskIds.Order());
            Assert.DoesNotContain(materialized[2].Id, materialized[4].DependsOnTaskIds);
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(temp.FullName, "workflows.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(temp.FullName, "orchestrator.db"));
            temp.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void Duplicate_refuses_an_invalid_index_without_editing_the_draft(int index)
    {
        var draft = Enumerable.Range(0, 4).Select(_ => new WorkflowStepTemplate()).ToList();
        var before = draft.ToArray();
        Assert.False(WorkflowStepEditor.TryDuplicate(draft, index));
        Assert.Equal(before, draft);
        Assert.False(WorkflowStepEditor.TryDuplicate([], 0));
    }

    [Theory]
    [InlineData("forward")]
    [InlineData("negative")]
    [InlineData("repeated")]
    [InlineData("missing edges")]
    [InlineData("missing step")]
    [InlineData("shared step")]
    public void Duplicate_validates_the_whole_draft_before_remapping_any_edge(string fault)
    {
        var first = new WorkflowStepTemplate { Goal = "Collect notes" };
        var source = new WorkflowStepTemplate { Goal = "Review notes", DependsOnStepIndexes = [0] };
        var dependent = new WorkflowStepTemplate { Goal = "Write draft", DependsOnStepIndexes = [1] };
        WorkflowStepTemplate? malformed = new() { Goal = "Check draft" };
        switch (fault)
        {
            case "forward": malformed.DependsOnStepIndexes = [3]; break;
            case "negative": malformed.DependsOnStepIndexes = [-1]; break;
            case "repeated": malformed.DependsOnStepIndexes = [1, 1]; break;
            case "missing edges": malformed.DependsOnStepIndexes = null!; break;
            case "missing step": malformed = null; break;
            case "shared step": malformed = dependent; break;
        }
        var originalEdges = dependent.DependsOnStepIndexes;
        var draft = new List<WorkflowStepTemplate> { first, source, dependent, malformed! };
        var before = draft.ToArray();
        Assert.False(WorkflowStepEditor.TryDuplicate(draft, 1));
        Assert.Equal(before, draft);
        Assert.Same(originalEdges, dependent.DependsOnStepIndexes);
        Assert.Equal(new[] { 1 }, dependent.DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, source.DependsOnStepIndexes);
    }

    [Fact]
    public void Duplicate_can_fill_the_last_slot_but_cannot_exceed_the_editor_limit()
    {
        var draft = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps - 1)
            .Select(i => new WorkflowStepTemplate { Goal = "Draft step " + i }).ToList();
        var source = draft[^1];
        source.DependsOnStepIndexes.Add(0);

        Assert.True(WorkflowStepEditor.TryDuplicate(draft, draft.Count - 1));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, draft.Count);
        Assert.Same(source, draft[^2]);
        Assert.NotSame(source, draft[^1]);
        Assert.Equal(source.Goal, draft[^1].Goal);
        Assert.Equal(new[] { 0 }, draft[^1].DependsOnStepIndexes);
        var before = draft.ToArray();
        Assert.False(WorkflowStepEditor.TryDuplicate(draft, 0));
        Assert.Equal(before, draft);
    }

    [Fact]
    public void Validation_locates_the_exact_invalid_step_without_changing_the_draft()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Goal = "Valid first step" },
            new() { Goal = "", DependsOnStepIndexes = [0] }
        };
        Assert.Equal("Enter a workflow name.", WorkflowStepEditor.Validate(" ", draft, italian: false));
        Assert.Equal("Step 2: enter a goal.", WorkflowStepEditor.Validate("Example", draft, italian: false));
        draft[1].Goal = new string('x', 16_001);
        Assert.Equal("Step 2: the goal exceeds 16,000 characters.", WorkflowStepEditor.Validate("Example", draft, italian: false));
        draft[1].Goal = "Second step";
        draft[1].DependsOnStepIndexes = [1];
        Assert.Equal("Step 2: dependency 2 must point to an earlier step.", WorkflowStepEditor.Validate("Example", draft, italian: false));
        draft[1].DependsOnStepIndexes = [0];
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
        Assert.False(WorkflowStepEditor.TryRemove([new()], 0));
    }
}
