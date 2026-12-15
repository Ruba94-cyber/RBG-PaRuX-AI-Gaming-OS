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
