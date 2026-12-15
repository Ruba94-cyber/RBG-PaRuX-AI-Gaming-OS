using System;
using System.IO;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftGoalSampleTests
{
    [Theory]
    [InlineData("  Plan {{input}} then review {{input}}\n ", "a 🛰 {{input}}\nX", 2)]
    [InlineData("Input {{input}}", "", 0)]
    [InlineData("Input {{input}}", null, 0)]
    [InlineData("Do not replace {{INPUT}}", "example", 0)]
    [InlineData("Goal before input: {{input}}", "  ", 1)]
    public void Preview_keeps_exact_core_expansion_and_original_literal(string goal, string? input, int substitutions)
    {
        string expected = WorkflowRunExpansion.ExpandGoal(goal, WorkflowRunExpansion.NormalizeInput(input));
        var review = Assert.IsType<WorkflowStepEditor.DraftGoalSample>(WorkflowStepEditor.PreviewDraftGoal(goal, input));
        Assert.Equal(expected, review.Goal);
        Assert.Equal(substitutions, review.Substitutions);
    }

    [Fact]
    public void Refuses_invalid_unicode_and_empty_expansion_without_partial_preview()
    {
        const string broken = "\ud800";
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal("Read " + broken, "sample"));
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal("Read {{input}}", broken));
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal(" ", "sample"));
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal(" {{input}} ", " "));
    }

    [Fact]
    public void Draft_editor_binds_a_read_only_sample_to_its_goal_without_dispatch()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int begin = view.IndexOf("var samplePreview = new Expander", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("fields.Children.Add(samplePreview);", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string local = view[begin..end];
        Assert.Contains("IsReadOnly = true", local);
        Assert.Contains("!StarterVisitCurrent() || !OwnsRenderedStep() || !samplePreview.IsExpanded", local);
        Assert.Contains("PreviewDraftGoal(goal.Text, sample.Text)", local);
        Assert.Contains("sample.TextChanged += (_, _) => ClearPreview();", local);
        Assert.Contains("goal.TextChanged += (_, _) => ClearPreview();", local);
        Assert.Contains("samplePreview.Collapsed +=", local);
        Assert.Contains("sample.Text = string.Empty;", local);
        Assert.DoesNotContain("WorkflowClient", local);
        Assert.DoesNotContain("await ", local);
    }

    [Fact]
    public void Uses_core_size_limits_and_does_not_truncate_expansion()
    {
        var largestInput = new string('s', WorkflowRunExpansion.MaximumInputCharacters);
        var largestGoal = new string('x', WorkflowRunExpansion.MaximumGoalCharacters - 9) + "{{input}}";
        Assert.Equal(WorkflowRunExpansion.MaximumGoalCharacters + largestInput.Length - 9,
            WorkflowStepEditor.PreviewDraftGoal(largestGoal, largestInput)?.Goal.Length);
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal(largestGoal + " ", largestInput));
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal("No placeholders", largestInput + "x"));
        Assert.Null(WorkflowStepEditor.PreviewDraftGoal("{{input}} {{input}}", largestInput));
    }
}
