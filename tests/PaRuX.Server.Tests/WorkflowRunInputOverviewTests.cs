using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRunInputOverviewTests
{
    private static string Overview(WorkflowDto workflow, string? input, bool italian)
    {
        // Keep the new behavior check runnable against the previous editor.
        MethodInfo? method = typeof(WorkflowStepEditor).GetMethod("ReviewRunInputOverview", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [workflow, input, italian]));
    }

    [Fact]
    public void Reports_exact_substitutions_by_ordinal_without_retaining_private_input_or_expanded_goal()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Name = "Private title", Goal = "Private goal {{input}} then {{input}}." },
                new() { Goal = "Upper {{INPUT}} and similar {input}.", DependsOnStepIndexes = [0] },
                new() { Goal = "Use {{input}}.", DependsOnStepIndexes = [1, 0, 1] }
            ]
        };
        const string input = "Secret text {{input}} 😀";
        Assert.Equal("Steps using the entered input: 2/3.\nStep 1: 2 substitutions.\nStep 2: 0 substitutions.\nStep 3: 1 substitution.",
            Overview(workflow, input, false));
        Assert.DoesNotContain("Private", Overview(workflow, input, false));
        Assert.DoesNotContain("Secret", Overview(workflow, input, false));
        Assert.Equal("Private goal {{input}} then {{input}}.", workflow.Steps[0].Goal);
        Assert.Equal(new[]{1,0,1}, workflow.Steps[2].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("", true, "Nessun input fornito; i segnaposto restano invariati.")]
    [InlineData("", false, "No input provided; placeholders are left as written.")]
    [InlineData("nonempty", true, "Nessun passaggio usa l’input inserito.")]
    [InlineData("nonempty", false, "No step uses the entered input.")]
    public void Distinguishes_missing_input_from_nonempty_input_unused_by_all_steps(string input, bool italian, string firstLine)
    {
        var workflow = new WorkflowDto { Steps = [new() { Goal = "No exact {{INPUT}} token" }] };
        Assert.Equal(firstLine, Overview(workflow, input, italian).Split('\n')[0]);
    }

    [Theory]
    [InlineData(false, "Step 2 has an empty goal after expansion.")]
    [InlineData(true, "L’obiettivo del passaggio 2 è vuoto dopo l’espansione.")]
    public void A_later_preflight_failure_reports_only_that_problem_not_partial_counts(bool italian, string issue)
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Use {{input}}." },
                new() { Goal = "  {{input}}  ", DependsOnStepIndexes = [0] },
                new() { Goal = "Later {{input}}", DependsOnStepIndexes = [0,1] }
            ]
        };
        Assert.Equal(issue, Overview(workflow, " \t ", italian));
        Assert.Equal(WorkflowStepEditor.ReviewRunInputIssue(workflow, " \t ", italian), issue);
    }

    [Fact]
    public void Keeps_maximum_workflow_overview_bounded_and_refuses_oversized_graph()
    {
        var workflow = new WorkflowDto
        {
            Steps = Enumerable.Range(0, 64).Select(_ => new WorkflowStepTemplate { Goal = "Replace {{input}}." }).ToList()
        };
        var report = Overview(workflow, "local text", false);
        Assert.Equal(65, report.Split('\n').Length);
        Assert.EndsWith("Step 64: 1 substitution.", report);
        Assert.True(report.Length < 2400);
        workflow.Steps.Add(new WorkflowStepTemplate { Goal = "Not in this overview." });
        Assert.Equal("The saved workflow contains invalid steps.", Overview(workflow, "local text", false));
    }

    [Fact]
    public void Run_overview_is_contextual_local_and_retires_on_input_or_visibility_change()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int run = view.IndexOf("private async Task RunAsync(WorkflowDto workflow)", StringComparison.Ordinal);
        int start = view.IndexOf("overview.Click +=", run, StringComparison.Ordinal);
        Assert.True(start > run);
        string local = view[start..view.IndexOf("preview.Click +=", start, StringComparison.Ordinal)];
        Assert.Contains("if (!ownsPreview()) return;", local);
        Assert.Contains("ReviewRunInputOverview(workflow, input.Text, UiText.IsItalian)", local);
        Assert.DoesNotContain("await ", local);
        Assert.DoesNotContain("SendAsync", local);
        var scope = view[run..view.IndexOf("private async Task DeleteLeafAsync(", run, StringComparison.Ordinal)];
        Assert.Contains("input.TextChanged += (_, _) => RetirePreview();", scope);
        Assert.Contains("ownsPreview = () => !previewRetired && OwnsReview() && !busy && submitted is null;", scope);
        Assert.Contains("previewRetired = true;\n                retirePreview();", scope);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, previewVisibilityChanged);", scope);
    }
}
