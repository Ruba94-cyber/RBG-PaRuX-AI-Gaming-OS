using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSavedVersionComparisonTests
{
    private const string Prior = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Next = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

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

    private static WorkflowDto Snapshot(string id, string? parent, int version) => new()
    {
        Id = id, PreviousVersionId = parent, VersionNumber = version, Name = "Example",
        Steps = [new() { Goal = "First" }, new() { Goal = "Second" }, new() { Goal = "Third", DependsOnStepIndexes = [0, 1] }]
    };
}
