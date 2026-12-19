using System;
using System.IO;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftInputOverviewTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Missing_or_aliased_cards_cannot_produce_a_draft_overview(bool italian, bool missing)
    {
        var card = new WorkflowStepTemplate { Goal = "Use {{input}}" };
        WorkflowStepTemplate[] draft = [card, new() { Goal = "Independent" }, missing ? null! : card];
        string result = WorkflowStepEditor.ReviewDraftInputOverview(draft, "sample", italian);
        Assert.Equal(italian ? "La scheda del passaggio 3 è mancante o riutilizzata."
            : "Step 3 has a missing or reused draft card.", result);
        Assert.Same(card, draft[0]);
        Assert.Equal("Use {{input}}", card.Goal);
    }

    [Theory]
    [InlineData(false, "Step 1: 1 substitution.", "Step 2: 2 substitutions.", "Step 3: 0 substitutions.")]
    [InlineData(true, "Passaggio 1: 1 sostituzione.", "Passaggio 2: 2 sostituzioni.", "Passaggio 3: 0 sostituzioni.")]
    public void One_local_sample_checks_all_editable_steps_without_leaking_or_editing(bool italian,
        string first, string second, string third)
    {
        WorkflowStepTemplate[] draft =
        [
            new() { Goal = "Private goal {{input}}" },
            new() { Goal = "Second {{input}}{{input}}", DependsOnStepIndexes = [0] },
            new() { Goal = "No input {{Input}}", DependsOnStepIndexes = [1, 0] }
        ];
        string text = WorkflowStepEditor.ReviewDraftInputOverview(draft, "Private sample {{input}}", italian);
        Assert.Contains(first, text);
        Assert.Contains(second, text);
        Assert.Contains(third, text);
        Assert.DoesNotContain("Private", text);
        Assert.Equal("Private goal {{input}}", draft[0].Goal);
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
    }

    [Fact]
    public void Overflow_at_a_later_step_cannot_pass_based_on_a_safe_first_step()
    {
        WorkflowStepTemplate[] draft = [new() { Goal = "First." }, new() { Goal = "{{input}}{{input}}" }];
        string result = WorkflowStepEditor.ReviewDraftInputOverview(draft,
            new string('x', WorkflowRunExpansion.MaximumInputCharacters), false);
        Assert.Equal("Step 2 has a goal that is too long after expansion.", result);
        Assert.Contains("Step 2: 0 substitutions.", WorkflowStepEditor.ReviewDraftInputOverview(draft, "", false));
    }

    [Fact]
    public void Invalid_draft_input_or_step_does_not_render_partial_success_counts()
    {
        WorkflowStepTemplate[] draft = [new() { Goal = "{{input}}" },
            new() { Goal = "Second", DependsOnStepIndexes = [0, 0] }];
        Assert.Equal("The input contains invalid Unicode text.",
            WorkflowStepEditor.ReviewDraftInputOverview(draft, "\ud800", false));
        Assert.Equal("Check the inputs for step 2.", WorkflowStepEditor.ReviewDraftInputOverview(draft, "ok", false));
        draft[1].Goal = "\ud800";
        Assert.Equal("Check the goal for step 2.", WorkflowStepEditor.ReviewDraftInputOverview(draft, "ok", false));
    }

    [Fact]
    public void Draft_sample_is_guarded_local_and_not_a_part_of_the_save_request()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int begin = view.IndexOf("var sampleInput = new TextBox", StringComparison.Ordinal);
        int end = view.IndexOf("WorkflowStepEditor.DuplicatedDraftRange? lastRangeCopy", begin, StringComparison.Ordinal);
        string sample = view[begin..end];
        Assert.Contains("!RangeVisitCurrent() || !draftInputReview.IsExpanded", sample);
        Assert.Contains("draftInputReview.Collapsed += (_, _) => ClearDraftInputReview()", sample);
        Assert.Contains("ReviewDraftInputOverview(steps, sampleInput.Text", sample);
        Assert.DoesNotContain("WorkflowClient", sample);
        Assert.Contains("draftInputReview.IsEnabled = false;\n                ClearDraftInputReview();", view);
        Assert.Contains("step.Goal = goal.Text;\n                        ClearDraftInputResult();", view);
        int submission = view.IndexOf("var request = new CreateWorkflowRequest", end, StringComparison.Ordinal);
        int deferral = view.IndexOf("var deferral", submission, StringComparison.Ordinal);
        Assert.DoesNotContain("sample", view[submission..deferral], StringComparison.OrdinalIgnoreCase);
    }
}
