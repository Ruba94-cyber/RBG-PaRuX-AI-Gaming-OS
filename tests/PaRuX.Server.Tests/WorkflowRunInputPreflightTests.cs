using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRunInputPreflightTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reports_a_later_oversized_step_even_if_the_first_step_previews(bool italian)
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Review approved local notes." },
                new() { Goal = "Compare {{input}} with {{input}}.", DependsOnStepIndexes = [0] }
            ]
        };
        var input = new string('x', 64_000);
        Assert.NotNull(WorkflowStepEditor.PreviewRunStep(workflow, 0, input));
        Assert.Equal(italian ? "L’obiettivo del passaggio 2 è troppo lungo dopo l’espansione."
            : "Step 2 has a goal that is too long after expansion.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, input, italian));
        Assert.Equal("Compare {{input}} with {{input}}.", workflow.Steps[1].Goal);
    }

    [Fact]
    public void Reports_first_empty_expansion_without_exposing_input_or_later_goal()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Ordinary notes" },
                new() { Goal = "  {{input}} " },
                new() { Goal = "  {{input}} ", DependsOnStepIndexes = [0, 1] }
            ]
        };
        Assert.Equal("Step 2 has an empty goal after expansion.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, " \t ", false));
    }

    [Fact]
    public void Oversized_workflow_input_is_reported_without_echoing_it()
    {
        var workflow = new WorkflowDto { Steps = [new() { Goal = "A literal goal." }] };
        Assert.Equal("The input exceeds the allowed length.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, new string('x', 64_001), false));
    }

    [Theory]
    [InlineData((string?)null)]
    [InlineData("")]
    [InlineData("  {{input}} & literal   ")]
    public void Accepts_valid_literal_inputs_and_leaves_existing_legacy_dependencies_unchanged(string? input)
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "A literal goal." },
                new() { Goal = "Use {{input}}.", DependsOnStepIndexes = [0, 0] }
            ]
        };
        Assert.Null(WorkflowStepEditor.ReviewRunInputIssue(workflow, input, false));
        Assert.Equal(new[] { 0, 0 }, workflow.Steps[1].DependsOnStepIndexes);
    }

    [Fact]
    public void Malformed_saved_goal_is_reported_before_expansion()
    {
        var workflow = new WorkflowDto { Steps = [new() { Goal = null! }] };
        Assert.Equal("Step 1 has an invalid saved goal.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, "input", false));
    }

    [Fact]
    public void The_run_dialog_checks_input_before_either_dispatch_path()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int run = view.IndexOf("private async Task RunAsync(WorkflowDto workflow)", StringComparison.Ordinal);
        Assert.True(run >= 0);
        int begin = view.IndexOf("dialog.PrimaryButtonClick += async (_, args) =>", run, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string handler = view[begin..view.IndexOf("dialog.SecondaryButtonClick", begin, StringComparison.Ordinal)];
        int guard = handler.IndexOf("WorkflowStepEditor.ReviewRunInputIssue(workflow, reviewedInput, UiText.IsItalian)", StringComparison.Ordinal);
        int legacy = handler.IndexOf("legacyInput = reviewedInput;", StringComparison.Ordinal);
        int recoverable = handler.IndexOf("TryCaptureWorkflowQueueSession()", StringComparison.Ordinal);
        Assert.True(guard >= 0 && legacy > guard && recoverable > guard);
        Assert.Contains("message.Text = issue;", handler[guard..legacy]);
        Assert.Contains("return;", handler[guard..legacy]);
        Assert.Contains("string reviewedInput = input.Text;", handler[..guard]);
        Assert.Contains("new WorkflowQueueAttempt(workflowId, reviewedInput, stepCount)", handler);
        Assert.Contains("RunAsync(workflowId, legacyInput, CancellationToken.None)", view[run..]);
    }
}
