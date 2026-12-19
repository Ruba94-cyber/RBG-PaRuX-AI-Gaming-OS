using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSavedVersionComparisonTests
{
    private const string Prior = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Next = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Theory]
    [InlineData(false, "Step 6: newly reachable indirect prerequisite positions: 2.",
        "Step 6: no longer reachable indirect prerequisite positions: 1.")]
    [InlineData(true, "Passaggio 6: posizioni dei prerequisiti indiretti ora raggiungibili: 2.",
        "Passaggio 6: posizioni dei prerequisiti indiretti non più raggiungibili: 1.")]
    public void Saved_comparison_shows_changed_indirect_reachability_without_double_counting_direct_inputs(
        bool italian, string gained, string lost)
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        previous.Steps[2].DependsOnStepIndexes = [0];
        newer.Steps[2].DependsOnStepIndexes = [1];
        foreach (var workflow in new[] { previous, newer })
        {
            workflow.Steps.Add(new() { Goal = "Previously direct input." });
            workflow.Steps.Add(new() { Goal = "Newly direct input." });
        }
        previous.Steps.Add(new() { Goal = "Private recipient goal.", DependsOnStepIndexes = [2, 3] });
        newer.Steps.Add(new() { Goal = "Private recipient goal.", DependsOnStepIndexes = [2, 4] });

        var summary = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian));
        Assert.Contains(gained, summary);
        Assert.Contains(lost, summary);
        Assert.DoesNotContain("Private recipient goal", summary);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Saved_review_reports_indirect_prerequisite_edits_once_without_goal_text(bool italian, bool rerouted)
    {
        WorkflowDto Graph(string id, string? parent, int version)
        {
            WorkflowDto workflow = Snapshot(id, parent, version);
            workflow.Steps =
            [
                new() { Goal = "Source" },
                new() { Goal = "Unrelated" },
                new() { Goal = "First transform", DependsOnStepIndexes = [0] },
                new() { Goal = "Second transform", DependsOnStepIndexes = [0] },
                new() { Goal = "Combine", DependsOnStepIndexes = [2, 3] },
                new() { Goal = "Use combined result", DependsOnStepIndexes = [4, 0] },
                new() { Goal = "Independent", DependsOnStepIndexes = [1] }
            ];
            return workflow;
        }

        WorkflowDto previous = Graph(Prior, null, 1), newer = Graph(Next, Prior, 2);
        newer.Steps[0].Goal = "Private changed saved text";
        if (rerouted) newer.Steps[2].DependsOnStepIndexes = [1];
        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian));
        string marker = italian ? "prerequisiti indiretti: " : "indirect prerequisites: ";
        string[] lines = diff.Split(Environment.NewLine);
        string combine = Assert.Single(lines.Where(line => line.StartsWith(italian ? "Passaggio 5:" : "Step 5:", StringComparison.Ordinal)
            && line.Contains(marker, StringComparison.Ordinal)));
        Assert.EndsWith(marker + "1.", combine);
        Assert.DoesNotContain("Private changed saved text", diff);
        Assert.DoesNotContain(lines, line => line.StartsWith(italian ? "Passaggio 7:" : "Step 7:", StringComparison.Ordinal));
        var displayedUsingCombine = lines.Where(line => line.StartsWith(italian ? "Passaggio 6:" : "Step 6:", StringComparison.Ordinal)
            && line.Contains(marker, StringComparison.Ordinal));
        if (rerouted) Assert.EndsWith(marker + "3.", Assert.Single(displayedUsingCombine));
        else Assert.Empty(displayedUsingCombine);
    }

    [Fact]
    public void Reports_exact_changed_fields_by_position_and_no_goal_text()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        newer.Name = "New name";
        newer.Steps[2].Goal = "Do not render this full saved goal";
        newer.Steps[2].Role = "review";
        newer.Steps[2].DependsOnStepIndexes = [1, 0];
        newer.Steps.Add(new() { Goal = "New final step" });
        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian: false));
        Assert.Contains("Workflow name changed.", diff);
        Assert.Contains("Step 3: goal, role, dependency positions or order", diff);
        Assert.Contains("Step 4: Only in the newer version", diff);
        Assert.DoesNotContain("Do not render", diff);
        Assert.DoesNotContain("Step 1:", diff);
        Assert.Equal(new[] { 1, 0 }, newer.Steps[2].DependsOnStepIndexes);
    }

    [Fact]
    public void Can_report_shorter_and_unchanged_versions_in_italian()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        Assert.Contains("Nessun campo dei passaggi", WorkflowStepEditor.CompareSavedVersions(newer, previous, italian: true));
        newer.Steps.RemoveAt(2);
        Assert.Contains("Passaggio 3: Solo nella versione precedente",
            WorkflowStepEditor.CompareSavedVersions(newer, previous, italian: true));
    }

    [Fact]
    public void Refuses_unrelated_or_corrupt_saved_versions()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, Snapshot(new string('c', 32), null, 1), false));
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, Snapshot(Prior, null, 2), false));
        newer.Steps[2].DependsOnStepIndexes = [0, 0];
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, previous, false));
    }

    [Fact]
    public void Explicit_value_review_preserves_literal_fields_and_one_based_dependency_order()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        previous.Steps[2].Goal = "Old\tline\n";
        newer.Steps[2].Goal = " New \"literal\"  ";
        newer.Steps[2].Role = "";
        newer.Steps[2].DependsOnStepIndexes = [1, 0];
        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, false, showValues: true));
        Assert.Contains("Previous: " + System.Text.Json.JsonSerializer.Serialize(previous.Steps[2].Goal), diff);
        Assert.Contains("Newer: " + System.Text.Json.JsonSerializer.Serialize(newer.Steps[2].Goal), diff);
        Assert.Contains("Previous: null", diff);
        Assert.Contains("Newer: \"\"", diff);
        Assert.Contains("Previous: \"[1, 2]\"", diff);
        Assert.Contains("Newer: \"[2, 1]\"", diff);
        Assert.DoesNotContain("Step 1", diff);
    }

    [Fact]
    public void Overlong_and_invalid_values_omit_the_whole_pair_but_keep_other_exact_values_and_summary()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        previous.Steps[2].Goal = "Do not show the old goal alone";
        newer.Steps[2].Goal = new string('x', 4097);
        previous.Steps[2].Role = "Do not show the old role alone";
        newer.Steps[2].Role = "\uD800";
        newer.Steps[2].Name = "Exact short name";
        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, false, showValues: true));
        Assert.Contains("Step 3: name, goal, role", diff);
        Assert.Contains("Exact short name", diff);
        Assert.Contains("Some value pairs could not be shown", diff);
        Assert.DoesNotContain("Do not show", diff);
        newer.Steps[2].DependsOnStepIndexes = [2];
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(newer, previous, false, showValues: true));
    }

    [Fact]
    public void Escaped_details_are_bounded_and_keep_the_positional_summary_and_italian_labels()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        for (int i = 0; i < 50; i++)
        {
            previous.Steps.Add(new() { Goal = new string('\u0001', 4000) });
            newer.Steps.Add(new() { Goal = new string('\u0002', 4000) });
        }
        newer.Steps[0].Name = "Short change remains";
        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, true, showValues: true));
        Assert.True(diff.Length < 38_000);
        Assert.Contains("Passaggio 53: obiettivo", diff);
        Assert.Contains("Più recente: \"Short change remains\"", diff);
        Assert.Contains("Alcune coppie di valori", diff);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Explicit_value_review_distinguishes_an_unmatched_step_from_empty_and_default_fields(bool added, bool italian)
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        var step = new WorkflowStepTemplate { Goal = "  Review literal notes.\n", DependsOnStepIndexes = [2, 0, 1] };
        (added ? newer : previous).Steps.Add(step);
        var summary = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian));
        Assert.DoesNotContain(step.Goal.Trim(), summary);

        var detail = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian, showValues: true));
        string pos = italian ? "Passaggio 4" : "Step 4";
        string missing = italian ? "[nessun passaggio]" : "[no step]";
        string old = italian ? "  Precedente: " : "  Previous: ";
        string next = italian ? "  Più recente: " : "  Newer: ";
        string Pair(string field, string literal) => pos + " · " + field + Environment.NewLine
            + old + (added ? missing : literal) + Environment.NewLine
            + next + (added ? literal : missing);

        Assert.Contains(Pair(italian ? "nome" : "name", "\"\""), detail);
        Assert.Contains(Pair(italian ? "obiettivo" : "goal", System.Text.Json.JsonSerializer.Serialize(step.Goal)), detail);
        Assert.Contains(Pair(italian ? "ruolo" : "role", "null"), detail);
        Assert.Contains(Pair(italian ? "posizioni o ordine delle dipendenze" : "dependency positions or order",
            "\"[3, 1, 2]\""), detail);
        Assert.Equal(new[] { 2, 0, 1 }, step.DependsOnStepIndexes);
        Assert.Equal("  Review literal notes.\n", step.Goal);
    }

    [Fact]
    public void Unmatched_steps_respect_both_field_and_escaped_output_bounds()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        newer.Steps.Add(new() { Goal = new string('x', 4097), Name = "Visible unmatched name", Role = "\uD800" });
        for (int i = 0; i < 50; i++)
            newer.Steps.Add(new() { Goal = new string('\u0001', 4000) });

        var detail = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, false, showValues: true));
        Assert.Contains("Step 54: Only in the newer version", detail);
        Assert.Contains("Visible unmatched name", detail);
        Assert.Contains("Newer: \"[]\"", detail);
        Assert.Contains("Some value pairs could not be shown", detail);
        Assert.DoesNotContain(new string('x', 50), detail);
        Assert.True(detail.Length < 38_000);
    }

    [Theory]
    [InlineData(false, "Step 3: dependency positions and order unchanged; saved text changed at input steps: 1.")]
    [InlineData(true, "Passaggio 3: posizioni e ordine delle dipendenze invariati; testo salvato modificato nei passaggi di input: 1.")]
    public void Exact_version_comparison_calls_out_a_changed_direct_target_without_revealing_text(
        bool italian, string expected)
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        newer.Steps[0].Goal = "New private project material.";
        previous.Steps.Add(new() { Goal = "Independent branch", DependsOnStepIndexes = [1] });
        newer.Steps.Add(new() { Goal = "Independent branch", DependsOnStepIndexes = [1] });

        string summary = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian));
        Assert.Contains(expected, summary);
        Assert.DoesNotContain("New private project material", summary);
        Assert.DoesNotContain(italian ? "Passaggio 4:" : "Step 4:", summary);
        Assert.Contains(expected, WorkflowStepEditor.CompareSavedVersions(newer, previous, italian, showValues: true));
        Assert.Equal(new[] { 0, 1 }, newer.Steps[2].DependsOnStepIndexes);

        newer.Steps[2].DependsOnStepIndexes = [1, 0];
        string reordered = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian));
        Assert.DoesNotContain(expected, reordered);
        Assert.Contains(italian ? "Passaggio 3: posizioni o ordine delle dipendenze"
            : "Step 3: dependency positions or order", reordered);
    }

    [Theory]
    [InlineData(false, "Step 4: dependency positions and order unchanged; input steps changed their own dependency positions or order: 3.")]
    [InlineData(true, "Passaggio 4: posizioni e ordine delle dipendenze invariati; i passaggi di input hanno cambiato le proprie posizioni o il proprio ordine delle dipendenze: 3.")]
    public void An_ancestor_comparison_identifies_direct_and_indirect_saved_wiring_without_guessing_outputs(
        bool italian, string expected)
    {
        var previous = Snapshot(Prior, null, 1);
        var middle = Snapshot(Next, Prior, 2);
        var newer = Snapshot(new string('c', 32), Next, 3);
        foreach (WorkflowDto row in new[] { previous, middle, newer })
        {
            row.Steps.Add(new() { Goal = "Consumer", DependsOnStepIndexes = [2, 0] });
            row.Steps.Add(new() { Goal = "Indirect consumer", DependsOnStepIndexes = [3] });
        }
        newer.Steps[2].DependsOnStepIndexes = [1, 0];
        WorkflowDto[] history = [newer, middle, previous];

        string summary = Assert.IsType<string>(
            WorkflowStepEditor.CompareSavedAncestorVersions(history, newer, previous, italian));
        Assert.Contains(expected, summary);
        Assert.Contains(italian
            ? "Passaggio 5: posizioni e ordine degli input diretti invariati; testo salvato o dipendenze modificati nei prerequisiti indiretti: 3."
            : "Step 5: direct input positions and order unchanged; saved text or wiring changed at indirect prerequisites: 3.",
            summary);
        Assert.DoesNotContain("Consumer", summary);
        Assert.Contains(expected,
            WorkflowStepEditor.CompareSavedAncestorVersions(history, newer, previous, italian, showValues: true));
        Assert.Equal(new[] { 2, 0 }, newer.Steps[3].DependsOnStepIndexes);

        // A direct change to the consumer's own input order takes precedence.
        newer.Steps[3].DependsOnStepIndexes = [0, 2];
        string reordered = Assert.IsType<string>(
            WorkflowStepEditor.CompareSavedAncestorVersions(history, newer, previous, italian));
        Assert.DoesNotContain(expected, reordered);
    }

    [Fact]
    public void The_notice_preserves_the_saved_input_order_and_bounds_its_target_list()
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        previous.Steps = Enumerable.Range(1, 12).Select(i => new WorkflowStepTemplate { Goal = $"Old {i}" }).ToList();
        newer.Steps = Enumerable.Range(1, 12).Select(i => new WorkflowStepTemplate { Goal = $"New {i}" }).ToList();
        int[] ordered = [9, 3, 2, 1, 0, 4, 8, 7, 5, 6, 10, 11];
        previous.Steps.Add(new() { Goal = "Merge inputs", DependsOnStepIndexes = ordered.ToList() });
        newer.Steps.Add(new() { Goal = "Merge inputs", DependsOnStepIndexes = ordered.ToList() });

        string summary = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, false));
        Assert.Contains("Step 13: dependency positions and order unchanged; saved text changed at input steps: "
            + "10, 4, 3, 2, 1, 5, 9, 8 and 4 more.", summary);
        Assert.DoesNotContain("Old 1", summary);
        Assert.Equal(ordered, newer.Steps[12].DependsOnStepIndexes);
    }

    [Fact]
    public void Historical_version_can_compare_with_any_proved_ancestor_and_reveals_only_the_selected_pair()
    {
        var first = Snapshot(Prior, null, 1);
        var second = Snapshot(Next, Prior, 2);
        var third = Snapshot(new string('c', 32), Next, 3);
        var fourth = Snapshot(new string('d', 32), third.Id, 4);
        first.Steps[0].Goal = "Original saved wording";
        second.Steps[0].Goal = "Intermediate saved wording";
        third.Steps[0].Goal = "Later saved wording";
        WorkflowDto[] history = [fourth, second, third, first];

        Assert.Equal(new[] { second, first }, WorkflowStepEditor.ComparablePreviousVersions(history, third));
        Assert.Empty(WorkflowStepEditor.RestorablePreviousVersions(history, third)); // Not the editable head.
        Assert.Contains("Step 1: goal", WorkflowStepEditor.CompareSavedAncestorVersions(history, third, first, false));
        string detail = Assert.IsType<string>(
            WorkflowStepEditor.CompareSavedAncestorVersions(history, third, first, false, showValues: true));
        Assert.Contains("Original saved wording", detail);
        Assert.Contains("Later saved wording", detail);
        Assert.DoesNotContain("Intermediate saved wording", detail);
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(third, first, false)); // No lineage proof in the direct-pair API.
    }

    [Fact]
    public void Missing_branching_aliased_or_replaced_ancestry_never_supplies_an_earlier_comparison()
    {
        var first = Snapshot(Prior, null, 1);
        var second = Snapshot(Next, Prior, 2);
        var third = Snapshot(new string('c', 32), Next, 3);
        var alternate = Snapshot(new string('d', 32), Prior, 2);
        var caseAlias = Snapshot(first.Id.ToUpperInvariant(), null, 1);
        Assert.Null(WorkflowStepEditor.CompareSavedAncestorVersions([third, first], third, first, false));
        Assert.Null(WorkflowStepEditor.CompareSavedAncestorVersions([third, second, first, alternate], third, first, false));
        Assert.Null(WorkflowStepEditor.CompareSavedAncestorVersions([third, second, first, caseAlias], third, first, false));
        Assert.Null(WorkflowStepEditor.CompareSavedAncestorVersions([third, second, first], third,
            Snapshot(Prior, null, 1), false)); // Equivalent-looking detached DTO.
        Assert.Equal(new[] { second }, WorkflowStepEditor.ComparablePreviousVersions([third, second, first, alternate], third));
    }

    [Theory]
    [InlineData(false, "Step ", ": shared-input markers in the saved goal: ", "[no step]")]
    [InlineData(true, "Passaggio ", ": segnaposto per l’input condiviso nell’obiettivo salvato: ", "[nessun passaggio]")]
    public void Default_comparison_identifies_changes_to_literal_input_use_without_revealing_saved_goals(
        bool italian, string position, string label, string absent)
    {
        var previous = Snapshot(Prior, null, 1);
        var newer = Snapshot(Next, Prior, 2);
        previous.Steps[0].Goal = "Private before {{INPUT}} {{ input }}";
        newer.Steps[0].Goal = "Private after {{input}}{{input}}";
        previous.Steps[1].Goal = "{{input}}";
        newer.Steps[1].Goal = "{{input}} remains one marker";
        previous.Steps[2].Goal = "Summarize {{input}}";
        newer.Steps[2].Goal = "Summarize without external text";
        newer.Steps.Add(new() { Goal = "Local revision of {{input}}" });
        string summary = Assert.IsType<string>(WorkflowStepEditor.CompareSavedVersions(newer, previous, italian));

        Assert.Contains(position + "1" + label + "0 → 2.", summary);
        Assert.DoesNotContain(position + "2" + label, summary);
        Assert.Contains(position + "3" + label + "1 → 0.", summary);
        Assert.Contains(position + "4" + label + absent + " → 1.", summary);
        Assert.DoesNotContain("Private", summary);
        Assert.DoesNotContain("{{input}}", summary);
        Assert.Equal("Private after {{input}}{{input}}", newer.Steps[0].Goal);
    }

    [Fact]
    public void Nonconsecutive_comparison_distinguishes_removed_input_step_and_fails_closed_on_missing_lineage()
    {
        var previous = Snapshot(Prior, null, 1);
        previous.Steps.Add(new() { Goal = "{{input}} or {{input}}" });
        var middle = Snapshot(Next, Prior, 2);
        var newer = Snapshot(new string('c', 32), Next, 3);

        string diff = Assert.IsType<string>(WorkflowStepEditor.CompareSavedAncestorVersions(
            [newer, middle, previous], newer, previous, false, showValues: true));
        Assert.Contains("Step 4: shared-input markers in the saved goal: 2 → [no step].", diff);
        Assert.Null(WorkflowStepEditor.CompareSavedAncestorVersions([newer, previous], newer, previous, false));
    }

    [Theory]
    [InlineData("{{input}}{{input}}", 2)]
    [InlineData("{ {{input}} } {{INPUT}} {{ input }}", 1)]
    [InlineData("{{input} {{INPUT}} {{ input }}", 0)]
    public void Comparison_count_uses_the_same_nonrecursive_ordinal_markers_as_core(string goal, int expected)
    {
        Assert.Equal(expected, WorkflowRunExpansion.CountInputPlaceholders(goal));
        _ = WorkflowRunExpansion.ExpandGoal(goal, "{{input}}", out int actual);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Value_reveal_is_explicit_read_only_and_rechecks_the_current_version_pair()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int begin = view.IndexOf("compare.Click += async", StringComparison.Ordinal);
        int end = view.IndexOf("actions.Children.Add(compare);", begin, StringComparison.Ordinal);
        string handler = view[begin..end];
        Assert.Contains("IsTextSelectionEnabled = false", handler);
        Assert.DoesNotContain("new TextBox", handler);
        Assert.Contains("ReferenceEquals(v, workflow)", handler);
        Assert.Contains("ReferenceEquals(v, previous)", handler);
        Assert.Contains("reveal.Checked +=", handler);
        Assert.Contains("if (!ReviewIsCurrent()) { RetireReview(); return; }", handler);
        Assert.Contains("showValues: true", handler);
        Assert.Contains("reveal.Unchecked +=", handler);
        int selection = handler.IndexOf("SelectionChangedEventHandler earlierChanged", StringComparison.Ordinal);
        Assert.True(selection >= 0);
        int reset = handler.IndexOf("reveal.IsChecked = false", selection, StringComparison.Ordinal);
        int nextSummary = handler.IndexOf("CompareSelected()", selection, StringComparison.Ordinal);
        Assert.True(reset > selection && nextSummary > reset);
        Assert.Contains("CompareSavedAncestorVersions(_snapshot, workflow, selected", handler);
        Assert.Contains("earlier.SelectionChanged -= earlierChanged;", handler);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireReview();", handler);
        Assert.Contains("details.Text = string.Empty;", handler);
        Assert.Contains("dialog.Hide();", handler);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);", handler);
        Assert.Contains("compare.Unloaded -= unloaded;", handler);
        int render = view.IndexOf("private void Render()", StringComparison.Ordinal);
        int clear = view.IndexOf("_families.Children.Clear();", render, StringComparison.Ordinal);
        Assert.Contains("_retireVersionComparison?.Invoke();", view[render..clear]);
        Assert.DoesNotContain("RunAsync(", handler);
        Assert.DoesNotContain("CreateOrReviseAsync(", handler);
    }

    [Theory]
    [InlineData(false, "Step 3: saved input repetitions changed; effective order unchanged")]
    [InlineData(true, "Passaggio 3: ripetizioni degli input salvati modificate; ordine effettivo invariato")]
    public void Read_only_comparison_identifies_repeat_cleanup_without_claiming_rewiring(bool italian, string expected)
    {
        var before = Snapshot(Prior, null, 1);
        var after = Snapshot(Next, Prior, 2);
        foreach (WorkflowDto row in new[] { before, after })
        {
            row.Steps.Add(new() { Goal = "Consumer", DependsOnStepIndexes = [2] });
            row.Steps.Add(new() { Goal = "Later consumer", DependsOnStepIndexes = [3] });
        }
        before.Steps[2].DependsOnStepIndexes = [0, 1, 0];
        WorkflowDto[] snapshot = [after, before];
        Assert.Equal(new[] { before }, WorkflowStepEditor.ComparablePreviousVersions(snapshot, after));
        Assert.Empty(WorkflowStepEditor.RestorablePreviousVersions(snapshot, after));
        Assert.Null(WorkflowStepEditor.CopySavedStepsAsNewDraft(before));
        var comparison = Assert.IsType<string>(
            WorkflowStepEditor.CompareSavedAncestorVersions(snapshot, after, before, italian));
        Assert.Contains(expected, comparison);
        Assert.DoesNotContain(italian ? "Passaggio 4:" : "Step 4:", comparison);
        Assert.DoesNotContain(italian ? "Passaggio 5:" : "Step 5:", comparison);
        Assert.Contains(expected, WorkflowStepEditor.CompareSavedVersions(after, before, italian));
        var values = Assert.IsType<string>(
            WorkflowStepEditor.CompareSavedAncestorVersions(snapshot, after, before, italian, showValues: true));
        Assert.Contains("[1, 2, 1]", values);
        Assert.Contains("[1, 2]", values);
        Assert.Equal(new[] { 0, 1, 0 }, before.Steps[2].DependsOnStepIndexes);
    }

    [Fact]
    public void Legacy_comparison_still_reports_effective_reordering_and_refuses_malformed_edges()
    {
        var before = Snapshot(Prior, null, 1);
        var after = Snapshot(Next, Prior, 2);
        before.Steps[2].DependsOnStepIndexes = [1, 0, 1];
        Assert.Contains("Step 3: dependency positions or order",
            WorkflowStepEditor.CompareSavedVersions(after, before, false));
        before.Steps[2].DependsOnStepIndexes = [1, 0, 2, 1];
        Assert.Null(WorkflowStepEditor.CompareSavedVersions(after, before, false));
        Assert.Empty(WorkflowStepEditor.ComparablePreviousVersions([after, before], after));
    }

    private static WorkflowDto Snapshot(string id, string? parent, int version) => new()
    {
        Id = id, PreviousVersionId = parent, VersionNumber = version, Name = "Example",
        Steps = [new() { Goal = "First" }, new() { Goal = "Second" }, new() { Goal = "Third", DependsOnStepIndexes = [0, 1] }]
    };
}
