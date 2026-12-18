using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSavedVersionInspectionTests
{
    [Theory]
    [InlineData(false, "Agent role: Default", "Depends on: Step 2, Step 1")]
    [InlineData(true, "Ruolo agente: Predefinito", "Dipende da: Passaggio 2, Passaggio 1")]
    public void Literal_review_preserves_the_version_goal_and_original_predecessor_order(
        bool italian, string firstRole, string dependencies)
    {
        WorkflowStepTemplate[] earlier =
        [
            new() { Name = "Collect", Goal = "Collect {{input}}\nKeep this formatting." },
            new() { Name = "Review", Goal = "Review previously collected input", Role = "legacy-review" },
            new() { Name = "Summarize", Goal = "Summarize", DependsOnStepIndexes = [1, 0] }
        ];
        var draft = WorkflowStepEditor.Copy(earlier);
        draft[0].Goal = "A later version must not be shown.";
        draft[2].DependsOnStepIndexes.Clear();

        string snapshot = Assert.IsType<string>(WorkflowStepEditor.InspectSavedSteps(earlier, italian));

        Assert.Contains(firstRole, snapshot);
        Assert.Contains("Collect {{input}}\nKeep this formatting.", snapshot);
        Assert.Contains("legacy-review", snapshot);
        Assert.Contains(dependencies, snapshot);
        Assert.DoesNotContain(draft[0].Goal, snapshot);
        Assert.Equal(new[] { 1, 0 }, earlier[2].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("\n", "\\n")]
    [InlineData("\u2028", "\\u2028")]
    [InlineData("\u202e", "\\u202E")]
    public void Exceptional_header_characters_remain_recoverable_without_adding_apparent_metadata_rows(
        string control, string escaped)
    {
        var step = new WorkflowStepTemplate
        {
            Name = "Collect" + control + "Step 2: Fake",
            Goal = "Keep a real\nmultiline goal.",
            Role = "review" + control + "Agent role: False",
        };
        string snapshot = Assert.IsType<string>(WorkflowStepEditor.InspectSavedSteps([step], false));
        Assert.Contains("Step 1: \"Collect" + escaped + "Step 2: Fake\"", snapshot);
        Assert.Contains("Agent role: \"review" + escaped + "Agent role: False\"", snapshot);
        Assert.Contains(step.Goal, snapshot);
        Assert.DoesNotContain(step.Name, snapshot);
        Assert.DoesNotContain(step.Role, snapshot);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("goal")]
    [InlineData("role")]
    public void Ill_formed_saved_text_is_not_presented_as_a_literal_snapshot(string field)
    {
        string invalid = new((char)0xd800, 1);
        var step = new WorkflowStepTemplate
        {
            Name = field == "name" ? invalid : "Collect",
            Goal = field == "goal" ? invalid : "Collect work",
            Role = field == "role" ? invalid : "review",
        };
        Assert.Null(WorkflowStepEditor.InspectSavedSteps([step], false));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(3, 0)]
    public void Invalid_predecessors_refuse_the_whole_snapshot(int first, int second)
    {
        WorkflowStepTemplate[] malformed =
        [
            new() { Goal = "One" }, new() { Goal = "Two" },
            new() { Goal = "Do not show partial evidence", DependsOnStepIndexes = [first, second] }
        ];
        Assert.Null(WorkflowStepEditor.InspectSavedSteps(malformed, false));
    }

    [Theory]
    [InlineData(false, "Saved dependencies (with repeats): Step 2, Step 1, Step 2", "Effective order (repeats ignored): Step 2, Step 1")]
    [InlineData(true, "Dipendenze salvate (con ripetizioni): Passaggio 2, Passaggio 1, Passaggio 2", "Ordine effettivo (ripetizioni ignorate): Passaggio 2, Passaggio 1")]
    public void Bounded_legacy_dependencies_remain_inspectable_without_modifying_saved_edges(
        bool italian, string saved, string effective)
    {
        WorkflowStepTemplate[] earlier =
        [
            new() { Goal = "One" }, new() { Goal = "Two" },
            new() { Goal = "Retain the saved goal.", DependsOnStepIndexes = [1, 0, 1] }
        ];
        string snapshot = Assert.IsType<string>(WorkflowStepEditor.InspectSavedSteps(earlier, italian));
        Assert.Contains(saved, snapshot);
        Assert.Contains(effective, snapshot);
        Assert.Contains("Retain the saved goal.", snapshot);
        Assert.Equal(new[] { 1, 0, 1 }, earlier[2].DependsOnStepIndexes);
        Assert.False(WorkflowStepEditor.HasBoundedSavedSteps(earlier));
    }

    [Fact]
    public void Missing_or_oversized_saved_data_is_not_presented_as_complete()
    {
        Assert.Null(WorkflowStepEditor.InspectSavedSteps([], false));
        Assert.Null(WorkflowStepEditor.InspectSavedSteps([null!], false));
        Assert.Null(WorkflowStepEditor.InspectSavedSteps([
            new() { Goal = "One" },
            new() { Goal = "Two", DependsOnStepIndexes = Enumerable.Repeat(0, WorkflowStepEditor.MaximumSteps + 1).ToList() }
        ], false));
        Assert.Null(WorkflowStepEditor.InspectSavedSteps(
            [new() { Goal = new string('x', WorkflowStepEditor.MaximumGoalCharacters + 1) }], false));
    }
    [Fact]
    public void History_inspects_the_captured_version_without_run_save_or_delete_controls()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        Assert.Contains("inspect.Click += async (_, _) => await InspectSavedVersionAsync(workflow, inspect);", view);
        int start = view.IndexOf("private async Task InspectSavedVersionAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private async Task ImportTemplateTextAsync()", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string inspection = view[start..end];
        Assert.Contains("InspectSavedSteps(workflow.Steps", inspection);
        Assert.Contains("IsReadOnly = true", inspection);
        Assert.Contains("CloseButtonText", inspection);
        Assert.DoesNotContain("PrimaryButtonText", inspection);
        Assert.DoesNotContain("WorkflowClient", inspection);
        Assert.Contains("ReferenceEquals(v, workflow)", inspection);
        Assert.Contains("origin.Unloaded += unloaded", inspection);
        Assert.Contains("choice != ContentDialogResult.Secondary || !OwnsReview()", inspection);
        Assert.Contains("if (preview is not null) preview.Text = string.Empty;", inspection);
        Assert.Contains("_retireVersionInspection?.Invoke();", view);
    }
}
