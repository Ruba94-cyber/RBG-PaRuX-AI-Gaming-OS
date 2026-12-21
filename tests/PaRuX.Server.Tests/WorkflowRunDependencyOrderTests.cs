using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRunDependencyOrderTests
{
    private static string Review(WorkflowDto workflow, bool italian)
    {
        MethodInfo? method = typeof(WorkflowStepEditor).GetMethod("ReviewRunDependencyOrder", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [workflow, italian]));
    }

    private static string ReviewDraft(IReadOnlyList<WorkflowStepTemplate> draft, bool italian)
    {
        MethodInfo? method = typeof(WorkflowStepEditor).GetMethod("ReviewDraftDependencyOrder", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [draft, italian]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Missing_or_aliased_cards_cannot_produce_a_draft_overview(bool italian, bool missing)
    {
        var card = new WorkflowStepTemplate { Goal = "Use {{input}}" };
        WorkflowStepTemplate[] draft = [card, new() { Goal = "Independent" }, missing ? null! : card];
        string result = ReviewDraft(draft, italian);
        Assert.Equal(italian ? "La scheda del passaggio 3 è mancante o riutilizzata."
            : "Step 3 has a missing or reused draft card.", result);
        Assert.Same(card, draft[0]);
        Assert.Equal("Use {{input}}", card.Goal);
    }

    [Fact]
    public void Draft_order_can_be_reviewed_before_text_is_complete_and_does_not_expose_or_move_draft_content()
    {
        List<WorkflowStepTemplate> draft =
        [
            new() { Name = "Private name", Goal = "Private goal", Role = "Private role" },
            new(),
            new() { DependsOnStepIndexes = [1, 0] },
            new() { DependsOnStepIndexes = [2] }
        ];
        var original = draft.ToArray();
        Assert.Equal("Draft dependencies only: levels do not indicate parallel execution or timings.\n"
            + "Level 1: 1, 2\nLevel 2: 3\nLevel 3: 4\nSteps with no downstream consumers: 4",
            ReviewDraft(draft, false));
        Assert.Equal(original, draft);
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        draft[3].DependsOnStepIndexes.Clear();
        Assert.Contains("Livello 1: 1, 2, 4\nLivello 2: 3\nPassaggi senza successori: 3, 4", ReviewDraft(draft, true));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void Invalid_or_repeated_draft_edges_produce_no_partial_order(int other)
    {
        List<WorkflowStepTemplate> draft = [new(), new(), new() { DependsOnStepIndexes = [0, other] }];
        Assert.Equal("Step 3 has an invalid or repeated draft dependency.", ReviewDraft(draft, false));
        if (other == 0)
            Assert.Contains("Level 2: 3", Review(new WorkflowDto { Steps = draft }, false));
    }

    [Fact]
    public void Draft_review_stays_local_and_retires_on_graph_edit_and_workspace_exit()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int preview = view.IndexOf("checkDraftDependencies.Click +=", StringComparison.Ordinal);
        Assert.True(preview >= 0);
        string local = view[preview..view.IndexOf("DuplicatedDraftRange? lastRangeCopy", preview, StringComparison.Ordinal)];
        Assert.Contains("if (!RangeVisitCurrent() || !draftDependencyReview.IsExpanded) return;", local);
        Assert.Contains("ReviewDraftDependencyOrder(steps, UiText.IsItalian)", local);
        Assert.DoesNotContain("await ", local);
        Assert.DoesNotContain("WorkflowClient", local);
        Assert.Contains("draftDependencyReview.Collapsed += (_, _) => ClearDraftDependencyReview();", view);
        Assert.Contains("draftDependencyReview.IsEnabled = false;\n                ClearDraftDependencyReview();", view);
        Assert.Contains("long rendered = ++editorRender;\n                ClearDraftDependencyReview();", view);
        Assert.Contains("step.DependsOnStepIndexes.Add(dependency);\n                                        ClearDraftDependencyReview();", view);
        Assert.Contains("lastInputRemoval = removed;\n                                        ObserveJoinedInputDraftEdit();\n                                        ClearDraftDependencyReview();", view);
        int observe = view.IndexOf("void ObserveJoinedInputDraftEdit()", StringComparison.Ordinal);
        Assert.True(observe >= 0);
        string epoch = view[observe..view.IndexOf("if (!rangeVisitRetired", observe, StringComparison.Ordinal)];
        Assert.Contains("reconnectDraftEpoch++;", epoch);
        Assert.Contains("panel.Children.Add(draftDependencyReview);", view);
        Assert.Contains("var deferral = args.GetDeferral();\n                ClearDraftDependencyReview();", view);
    }

    [Fact]
    public void Separates_independent_roots_parallel_candidates_merges_and_unconsumed_steps_without_reordering()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Name = "Private name", Goal = "Private goal" },
                new() { DependsOnStepIndexes = [0] },
                new(),
                new() { DependsOnStepIndexes = [2, 1, 2] },
                new() { DependsOnStepIndexes = [0] },
                new()
            ]
        };

        Assert.Equal("Saved dependencies only: levels do not indicate parallel execution or timings.\n"
            + "Level 1: 1, 3, 6\nLevel 2: 2, 5\nLevel 3: 4\nSteps with no downstream consumers: 4, 5, 6",
            Review(workflow, false));
        Assert.Equal(new[] { 2, 1, 2 }, workflow.Steps[3].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Refuses_invalid_saved_dependencies_without_emitting_a_partial_order(int predecessor)
    {
        var workflow = new WorkflowDto { Steps = [new(), new(), new() { DependsOnStepIndexes = [0, predecessor] }] };
        Assert.Equal("Il passaggio 3 contiene una dipendenza salvata non valida.", Review(workflow, true));
    }

    [Fact]
    public void Refuses_missing_and_oversized_raw_legacy_dependencies()
    {
        var workflow = new WorkflowDto
        {
            Steps = [new(), new() { DependsOnStepIndexes = Enumerable.Repeat(0, 65).ToList() }]
        };
        const string expected = "Step 2 has an invalid saved dependency.";
        Assert.Equal(expected, Review(workflow, false));
        workflow.Steps[1].DependsOnStepIndexes = null!;
        Assert.Equal(expected, Review(workflow, false));
        workflow.Steps[1] = null!;
        Assert.Equal(expected, Review(workflow, false));
    }

    [Fact]
    public void Handles_a_full_serial_chain_and_rejects_an_oversized_graph()
    {
        var steps = Enumerable.Range(0, 64).Select(i => new WorkflowStepTemplate
        {
            DependsOnStepIndexes = i == 0 ? [] : [i - 1]
        }).ToList();
        var workflow = new WorkflowDto { Steps = steps };
        var result = Review(workflow, true);
        Assert.Equal(66, result.Split('\n').Length);
        Assert.EndsWith("Livello 64: 64\nPassaggi senza successori: 64", result);
        Assert.True(result.Length < 1500);
        steps.Add(new());
        Assert.Equal("Il workflow salvato contiene passaggi non validi.", Review(workflow, true));
    }

    [Fact]
    public void Selected_chain_shows_ordered_inputs_ancestors_and_downstream_consumers()
    {
        var workflow = new WorkflowDto
        {
            Steps =
            [
                new() { Name = "Do not reveal the name", Goal = "Do not reveal the goal" },
                new() { DependsOnStepIndexes = [0] },
                new() { DependsOnStepIndexes = [0] },
                new(),
                new() { DependsOnStepIndexes = [2, 1, 2], Role = "Do not reveal the role" },
                new() { DependsOnStepIndexes = [4] }
            ]
        };

        string report = Assert.IsType<string>(WorkflowStepEditor.ReviewRunInputChain(workflow, 4, false));
        Assert.Equal("Saved input chain for Step 5\n"
            + "Direct inputs (saved order): 3, 2\n"
            + "Indirect prerequisites (saved order): 1\n"
            + "Input connections in this chain:\nStep 2 receives: 1\nStep 3 receives: 1\nStep 5 receives: 3, 2\n"
            + "Direct consumers (saved order): 6\nIndirect consumers (saved order): None\n"
            + "This is not a partial run: Queue still submits the whole saved workflow.", report);
        Assert.Equal(new[] { 2, 1, 2 }, workflow.Steps[4].DependsOnStepIndexes);
        Assert.DoesNotContain("Do not reveal", report);
    }

    [Fact]
    public void Saved_review_shows_each_downstream_consumer_once_without_showing_text_or_unrelated_steps()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new(), new() { DependsOnStepIndexes = [0, 0] },
                new() { DependsOnStepIndexes = [1] }, new(),
                new() { DependsOnStepIndexes = [2, 0] },
                new() { DependsOnStepIndexes = [2, 4], Goal = "Hidden text" }
            ]
        };
        string report = Assert.IsType<string>(WorkflowStepEditor.ReviewRunInputChain(workflow, 0, true));
        Assert.Contains("Passaggi che usano direttamente l’output (ordine salvato): 2, 5\n", report);
        Assert.Contains("Passaggi che usano indirettamente l’output (ordine salvato): 3, 6\n", report);
        Assert.DoesNotContain("Hidden text", report);
        Assert.Equal(new[] { 0, 0 }, workflow.Steps[1].DependsOnStepIndexes);
    }

    [Fact]
    public void Independent_step_has_an_empty_exact_chain_even_when_the_rest_has_dependencies()
    {
        var workflow = new WorkflowDto { Steps = [new(), new() { DependsOnStepIndexes = [0] }, new()] };
        Assert.Equal("Catena degli input salvati per il passaggio 3\n"
            + "Input diretti (ordine salvato): Nessuno\nPrerequisiti indiretti (ordine salvato): Nessuno\n"
            + "Non è un’esecuzione parziale: Accoda invia comunque l’intero workflow salvato.",
            WorkflowStepEditor.ReviewRunInputChain(workflow, 2, true));
        Assert.Null(WorkflowStepEditor.ReviewRunInputChain(workflow, -1, true));
        Assert.Null(WorkflowStepEditor.ReviewRunInputChain(workflow, 3, true));
    }

    [Fact]
    public void Missing_or_invalid_dependency_anywhere_does_not_produce_a_partial_chain()
    {
        var workflow = new WorkflowDto
        {
            Steps = [new(), new() { DependsOnStepIndexes = [0] }, new() { DependsOnStepIndexes = [2] }]
        };
        Assert.Null(WorkflowStepEditor.ReviewRunInputChain(workflow, 1, false));
        workflow.Steps[2].DependsOnStepIndexes = null!;
        Assert.Null(WorkflowStepEditor.ReviewRunInputChain(workflow, 1, false));
        workflow.Steps[2].DependsOnStepIndexes = Enumerable.Repeat(0, 65).ToList();
        Assert.Null(WorkflowStepEditor.ReviewRunInputChain(workflow, 1, false));
    }

    [Fact]
    public void A_full_sixty_four_step_chain_keeps_all_predecessors_without_recursion()
    {
        var workflow = new WorkflowDto
        {
            Steps = Enumerable.Range(0, 64).Select(i => new WorkflowStepTemplate
            {
                DependsOnStepIndexes = i == 0 ? [] : [i - 1]
            }).ToList()
        };
        string report = Assert.IsType<string>(WorkflowStepEditor.ReviewRunInputChain(workflow, 63, false));
        Assert.Contains("Direct inputs (saved order): 63", report);
        Assert.Contains("Indirect prerequisites (saved order): " + string.Join(", ", Enumerable.Range(1, 62)), report);
        Assert.Contains("Step 64 receives: 63", report);
        Assert.True(report.Length < 2_000);
        workflow.Steps.Add(new());
        Assert.Null(WorkflowStepEditor.ReviewRunInputChain(workflow, 63, false));
    }

    [Fact]
    public void Input_chain_control_stays_local_and_reuses_the_selection_and_lifetime_of_the_run_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int begin = view.IndexOf("inputChain.Click +=", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("preview.Click +=", begin, StringComparison.Ordinal);
        string local = view[begin..end];
        Assert.Contains("if (!ownsPreview()) return;", local);
        Assert.Contains("ReviewRunInputChain(workflow, choose.SelectedIndex, UiText.IsItalian)", local);
        Assert.DoesNotContain("input.Text", local);
        Assert.DoesNotContain("await ", local);
        Assert.DoesNotContain("QueueAsync", local);
        Assert.Contains("choose.SelectionChanged += (_, _) => RetirePreview();", view);
        Assert.Contains("previewControls.Children.Add(inputChain);", view);
        Assert.Contains("Review selected step’s inputs and consumers", view);
    }

    [Fact]
    public void Run_dialog_uses_an_explicit_read_only_review_with_existing_lifetime_and_no_queue()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int run = view.IndexOf("private async Task RunAsync(WorkflowDto workflow)", StringComparison.Ordinal);
        int start = view.IndexOf("dependenciesOverview.Click +=", run, StringComparison.Ordinal);
        Assert.True(start > run);
        string local = view[start..view.IndexOf("preview.Click +=", start, StringComparison.Ordinal)];
        Assert.Contains("if (!ownsPreview()) return;", local);
        Assert.Contains("ReviewRunDependencyOrder(workflow, UiText.IsItalian)", local);
        Assert.DoesNotContain("await ", local);
        Assert.DoesNotContain("input.Text", local);
        string scope = view[run..view.IndexOf("private async Task DeleteLeafAsync(", run, StringComparison.Ordinal)];
        Assert.Contains("previewControls.Children.Add(dependenciesOverview);", scope);
        Assert.Contains("IsReadOnly = true", scope);
        Assert.Contains("ownsPreview = () => !previewRetired && OwnsReview() && !busy && submitted is null;", scope);
        Assert.Contains("previewRetired = true;\n                retirePreview();", scope);
    }
}
