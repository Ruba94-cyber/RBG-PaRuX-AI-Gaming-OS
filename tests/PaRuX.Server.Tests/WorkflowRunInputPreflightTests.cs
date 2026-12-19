using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRunInputPreflightTests
{
    [Fact]
    public void Expanded_detail_keeps_authored_headers_single_line_and_the_goal_literal()
    {
        const string title = "Notes\nPrevious steps: draft marker";
        const string role = "review\u2028Draft label\u202e";
        const string input = "alpha\nbeta";
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Collect notes." },
                new() { Name = title, Role = role, Goal = "Compare {{input}}.\nNext line.", DependsOnStepIndexes = [0] }
            ]
        };

        var selected = Assert.IsType<WorkflowStepEditor.ExpandedStepReview>(WorkflowStepEditor.PreviewRunStep(workflow, 1, input));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(title), selected.Name);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(role), selected.RequestedRole);
        Assert.Equal("Compare alpha\nbeta.\nNext line.", selected.Goal);
        Assert.Equal(0, Assert.Single(selected.Dependencies));
        Assert.Equal(1, selected.InputSubstitutions);
        Assert.Equal(title, workflow.Steps[1].Name);
        Assert.Equal(role, workflow.Steps[1].Role);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unencodable_saved_header_makes_the_selected_detail_unavailable(bool title)
    {
        var step = new WorkflowStepTemplate { Name = "Ordinary draft", Role = "review", Goal = "Compare local notes." };
        var malformed = new string((char)0xd800, 1);
        if (title) step.Name = malformed;
        else step.Role = malformed;
        var workflow = new WorkflowDto { Steps = [step] };
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 0, null));
    }

    [Fact]
    public void Expanded_detail_places_the_literal_goal_after_the_structured_review_headers()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int summary = view.IndexOf("+ graphUse", StringComparison.Ordinal);
        int literal = view.IndexOf("Expanded goal (literal):", StringComparison.Ordinal);
        int goal = view.IndexOf("+ selected.Goal", StringComparison.Ordinal);
        Assert.True(summary >= 0 && literal > summary && goal > literal);
    }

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

    [Theory]
    [InlineData("Lowercase {{input}} then {{input}}; uppercase {{INPUT}}.", "{{input}}😀", 2)]
    [InlineData("No exact token: {{INPUT}} or {input}.", "notes", 0)]
    [InlineData("Leave {{input}} literal.", "", 0)]
    [InlineData("Keep {{input}}.", " ", 1)]
    public void Selected_step_preview_counts_only_actual_literal_input_substitutions(string goal, string input, int expected)
    {
        var workflow = new WorkflowDto
        {
            Steps = [new() { Goal = goal }, new() { Goal = "Later {{input}}.", DependsOnStepIndexes = [0] }]
        };
        var review = Assert.IsType<WorkflowStepEditor.ExpandedStepReview>(WorkflowStepEditor.PreviewRunStep(workflow, 0, input));
        Assert.Equal(expected, review.InputSubstitutions);
        Assert.Equal(WorkflowRunExpansion.ExpandGoal(goal, input).Trim(), review.Goal);
        Assert.Equal(goal, workflow.Steps[0].Goal);
    }

    [Theory]
    [InlineData("  {{input}}  ", 2)]
    [InlineData("", 0)]
    public void Workflow_coverage_counts_unique_steps_that_substitute_input(string input, int expected)
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Use {{input}} twice: {{input}}." },
                new() { Goal = "Do not replace {{INPUT}}." },
                new() { Goal = "Also use {{input}}.", DependsOnStepIndexes = [0, 1, 0] }
            ]
        };

        var outcome = ReadCoverage(workflow, input);
        Assert.Null(outcome.Issue);
        Assert.Equal(expected, outcome.StepsUsingInput);
        Assert.Equal("Use {{input}} twice: {{input}}.", workflow.Steps[0].Goal);
    }

    [Fact]
    public void A_later_bad_step_suppresses_the_entire_coverage_result()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Use {{input}}." },
                new() { Goal = "  {{input}}  ", DependsOnStepIndexes = [0] }
            ]
        };

        var outcome = ReadCoverage(workflow, " ");
        Assert.Equal("Step 2 has an empty goal after expansion.", outcome.Issue);
        Assert.Null(outcome.StepsUsingInput);
    }

    [Fact]
    public void The_local_preview_shows_graph_coverage_or_the_exact_preflight_issue()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int preview = view.IndexOf("preview.Click += (_, _) =>", view.IndexOf("private async Task RunAsync", StringComparison.Ordinal), StringComparison.Ordinal);
        string handler = view[preview..view.IndexOf("previewControls.Children.Add(", preview, StringComparison.Ordinal)];
        Assert.Contains("out int? usingInput", handler);
        Assert.Contains("graphIssue is not null", handler);
        Assert.Contains("\"{usingInput}/{stepCount}\"", handler);
        Assert.Contains("+ graphUse", handler);
    }

    private static (string? Issue, int? StepsUsingInput) ReadCoverage(WorkflowDto workflow, string input)
    {
        // Keep this test direct against the production overload. Reflection allows
        // the same fixture to identify lack of the coverage contract on the parent.
        var method = Assert.Single(typeof(WorkflowStepEditor).GetMethods(
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static),
            member => member.Name == nameof(WorkflowStepEditor.ReviewRunInputIssue) && member.GetParameters().Length == 4);
        object?[] args = [workflow, input, false, null];
        return ((string?)method.Invoke(null, args), (int?)args[3]);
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

    [Theory]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(null, true)]
    public void A_later_invalid_dependency_blocks_preview_and_both_queue_paths(int? dependency, bool italian)
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "Ordinary notes" },
                new() { Goal = "Review {{input}}.", DependsOnStepIndexes = dependency is int index ? [0, index] : null! },
                new() { Goal = "Use both notes.", DependsOnStepIndexes = [0, 1] }
            ]
        };

        Assert.Equal(italian ? "Il passaggio 2 contiene una dipendenza salvata non valida."
            : "Step 2 has an invalid saved dependency.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, "local text", italian));
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 0, "local text"));
    }

    [Fact]
    public void Run_preview_deduplicates_legacy_dependencies_in_input_priority_order_without_editing_them()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "First." },
                new() { Goal = "Second." },
                new() { Goal = "Review {{input}}.", DependsOnStepIndexes = [1, 0, 1, 0] }
            ]
        };
        Assert.Null(WorkflowStepEditor.ReviewRunInputIssue(workflow, "notes", false));
        var review = Assert.IsType<WorkflowStepEditor.ExpandedStepReview>(
            WorkflowStepEditor.PreviewRunStep(workflow, 2, "notes"));
        Assert.Equal(new[] { 1, 0 }, review.Dependencies);
        Assert.Equal(new[] { 1, 0, 1, 0 }, workflow.Steps[2].DependsOnStepIndexes);
        string inspect = Assert.IsType<string>(WorkflowStepEditor.InspectSavedSteps(workflow.Steps, italian: false));
        Assert.Contains("Saved dependencies (with repeats): Step 2, Step 1, Step 2, Step 1", inspect);
        Assert.Contains("Effective order (repeats ignored): Step 2, Step 1", inspect);
    }

    [Fact]
    public void Review_bounds_raw_duplicate_legacy_edges_before_normalizing()
    {
        var workflow = new WorkflowDto
        {
            Steps = [
                new() { Goal = "First." },
                new() { Goal = "Second.", DependsOnStepIndexes = Enumerable.Repeat(0, WorkflowStepEditor.MaximumSteps).ToList() }
            ]
        };
        Assert.Null(WorkflowStepEditor.ReviewRunInputIssue(workflow, "", false));
        var review = Assert.IsType<WorkflowStepEditor.ExpandedStepReview>(
            WorkflowStepEditor.PreviewRunStep(workflow, 1, ""));
        Assert.Equal(0, Assert.Single(review.Dependencies));
        workflow.Steps[1].DependsOnStepIndexes.Add(0);
        Assert.Equal("Step 2 has an invalid saved dependency.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, "", false));
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 1, ""));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Unmatched_surrogates_block_preview_and_both_queue_paths(bool high, bool italian)
    {
        var workflow = new WorkflowDto
        {
            Steps = [new() { Goal = "Review {{input}}." }]
        };
        string input = "private " + (char)(high ? 0xD800 : 0xDC00) + " content";

        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 0, input));
        Assert.Equal(italian ? "L’input contiene testo Unicode non valido."
            : "The input contains invalid Unicode text.",
            WorkflowStepEditor.ReviewRunInputIssue(workflow, input, italian));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Saved_goal_with_unmatched_surrogate_is_not_reviewable(bool high, bool italian)
    {
        var workflow = new WorkflowDto
        {
            Steps = [new() { Goal = "Review {{input}}." },
                new() { Goal = "Invalid " + (char)(high ? 0xD800 : 0xDC00) }]
        };
        Assert.NotNull(WorkflowStepEditor.PreviewRunStep(workflow, 0, "ordinary input"));
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 1, "ordinary input"));
        string expected = italian ? "L’obiettivo salvato del passaggio 2 non è valido."
            : "Step 2 has an invalid saved goal.";
        Assert.Equal(expected, WorkflowStepEditor.ReviewRunInputIssue(workflow, "ordinary input", italian));
        Assert.Equal(expected, WorkflowStepEditor.ReviewRunInputOverview(workflow, "ordinary input", italian));
    }

    [Fact]
    public void Preserves_exact_supplementary_characters_and_literal_replacement_character()
    {
        var workflow = new WorkflowDto { Steps = [new() { Goal = "Use {{input}}." }] };
        const string input = "  🚀 �  ";

        Assert.Null(WorkflowStepEditor.ReviewRunInputIssue(workflow, input, false));
        Assert.Equal("Use " + input + ".", WorkflowStepEditor.PreviewRunStep(workflow, 0, input)?.Goal);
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
        int legacy = handler.IndexOf("legacyReview = WorkflowLegacyQueueReview.Capture(reviewedHistory.Core, workflowId, reviewedInput, stepCount);", StringComparison.Ordinal);
        int recoverable = handler.IndexOf("TryCaptureWorkflowQueueSession(reviewedHistory.Core)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && legacy > guard && recoverable > guard);
        Assert.Contains("message.Text = issue;", handler[guard..legacy]);
        Assert.Contains("return;", handler[guard..legacy]);
        Assert.Contains("string reviewedInput = input.Text;", handler[..guard]);
        Assert.Contains("new WorkflowQueueAttempt(workflowId, reviewedInput, stepCount)", handler);
        Assert.Contains("await legacyReview.ConfirmOnceAsync(PaRuXServerController.TryReadReviewedCoreIdentity", view[run..]);
        Assert.Contains("WorkflowQueueSession.SendAttestedLegacyAsync, legacyWait.Token", view[run..]);
    }
}
