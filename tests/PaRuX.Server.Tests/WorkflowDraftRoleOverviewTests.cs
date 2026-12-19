using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftRoleOverviewTests
{
    [Fact]
    public void Reads_only_requested_roles_in_current_draft_order_even_with_blank_goals()
    {
        WorkflowStepTemplate[] steps =
        [
            new() { Name = "Résumé", Role = "review", Goal = "Hidden draft text" },
            new() { Name = "Résumé", Role = "testing", Goal = "Another goal", DependsOnStepIndexes = [0] },
            new(),
        ];
        Assert.Equal("Step 1: Résumé — review\nStep 2: Résumé — testing\nStep 3 — default role",
            WorkflowStepEditor.ReviewDraftRoles(steps, false));
        Assert.Equal("Passaggio 1 — ruolo predefinito\nPassaggio 2: Résumé — review",
            WorkflowStepEditor.ReviewDraftRoles([steps[2], steps[0]], true));
        Assert.Equal("Hidden draft text", steps[0].Goal);
        Assert.Equal("testing", steps[1].Role);
        Assert.Equal(new[] { 0 }, steps[1].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("review\nStep 3 — testing")]
    [InlineData("review\u202e")]
    [InlineData("review\u2028testing")]
    public void Ambiguous_multiline_or_directional_labels_never_masquerade_as_draft_rows(string label)
    {
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles([new() { Name = label }], false));
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles([new() { Role = label }], false));
    }

    [Fact]
    public void Refuses_empty_oversized_and_invalid_drafts_without_publishing_a_partial_table()
    {
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles([], false));
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles([new(), new() { Role = new string('a', 257) }], false));
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles([new() { Name = new string('\ud800', 1) }], false));
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles(
            Enumerable.Range(0, WorkflowStepEditor.MaximumSteps + 1).Select(_ => new WorkflowStepTemplate()).ToArray(), false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reused_draft_card_never_reports_two_independent_role_requests(bool italian)
    {
        var card = new WorkflowStepTemplate { Name = "Review", Role = "testing" };
        var equivalent = new WorkflowStepTemplate { Name = "Review", Role = "testing" };

        Assert.NotNull(WorkflowStepEditor.ReviewDraftRoles([card, equivalent], italian));
        Assert.Null(WorkflowStepEditor.ReviewDraftRoles([card, equivalent, card], italian));
        Assert.Equal("testing", card.Role);
    }

    [Fact]
    public void Review_is_local_and_clears_after_reordering_renaming_role_changes_or_visit_retirement()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string click = view.Split("checkRoles.Click +=", StringSplitOptions.None)[1]
            .Split("WorkflowStepEditor.DuplicatedDraftRange?", StringSplitOptions.None)[0];
        Assert.Contains("!RangeVisitCurrent() || !draftRoleReview.IsExpanded", click);
        Assert.Contains("WorkflowStepEditor.ReviewDraftRoles(steps, UiText.IsItalian)", click);
        Assert.DoesNotContain("WorkflowClient", click);
        Assert.DoesNotContain("await", click);
        Assert.DoesNotContain("ModelHub", click);
        foreach (var (start, end) in new[] {
            ("void RenderSteps(", "ClearDraftInputResult();"),
            ("step.Name = stepName.Text;", "CheckInsertedDraft();"),
            ("step.Role = selectedRoleName;", "CheckInsertedDraft();"),
            ("void RetireRangeVisit()", "ClearDraftInputReview();"),
        })
        {
            string body = view.Split(start, StringSplitOptions.None)[1].Split(end, StringSplitOptions.None)[0];
            Assert.Contains("ClearDraftRoleReview();", body);
        }
    }
}
