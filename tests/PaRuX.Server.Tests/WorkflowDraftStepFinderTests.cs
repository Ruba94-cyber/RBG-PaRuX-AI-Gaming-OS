using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftStepFinderTests
{
    private static WorkflowDto Saved() => new()
    {
        Name = "Synthetic private workflow", VersionNumber = 2,
        Steps =
        [
            new() { Name = "Café research", Goal = "Hidden matching phrase", Role = "review" },
            new() { Name = "Report", Goal = "Do not search this Café text", Role = "testing", DependsOnStepIndexes = [0] },
            new() { Name = "Cafe\u0301 research", Goal = "Independent draft", Role = "documentation" },
            new() { Name = string.Empty, Goal = "Untitled draft", DependsOnStepIndexes = [2, 1] }
        ],
    };

    [Fact]
    public void Read_only_run_picker_labels_authored_steps_without_exposing_other_fields()
    {
        var existing = Saved();
        existing.Steps[0].Name = "Collect\nnotes\u202e";
        existing.Steps[1].Name = existing.Steps[0].Name;
        Assert.Equal("Step 1 · Collect notes", WorkflowStepEditor.RunPreviewStepLabel(existing.Steps[0], 0, false));
        Assert.Equal("Passaggio 2 · Collect notes", WorkflowStepEditor.RunPreviewStepLabel(existing.Steps[1], 1, true));
        Assert.Equal("Step 4", WorkflowStepEditor.RunPreviewStepLabel(existing.Steps[3], 3, false));
        Assert.Equal("Collect\nnotes\u202e", existing.Steps[0].Name);
        existing.Steps[0].Name = new string('x', 99) + "📄extra";
        Assert.Equal("Step 1 · " + new string('x', 99) + "…",
            WorkflowStepEditor.RunPreviewStepLabel(existing.Steps[0], 0, false));
        existing.Steps[0].Name = new string((char)0xd800, 1);
        Assert.Equal("Step 1", WorkflowStepEditor.RunPreviewStepLabel(existing.Steps[0], 0, false));
        existing.Steps[0].Name = new string('x', 4097);
        Assert.Equal("Step 1", WorkflowStepEditor.RunPreviewStepLabel(existing.Steps[0], 0, false));
    }

    [Fact]
    public void Read_only_run_picker_routes_the_labeled_item_by_its_original_ordinal()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int a = view.IndexOf("Workflows_RunPreviewStep_ComboBox", StringComparison.Ordinal);
        int b = view.IndexOf("previewControls.Children.Add(", a, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        string preview = view[a..b];
        Assert.Contains("choose.Items.Add(WorkflowStepEditor.RunPreviewStepLabel(reviewedSteps[i], i, UiText.IsItalian));", preview);
        Assert.Contains("if (!ownsPreview()) return;", preview);
        Assert.Contains("PreviewRunStep(workflow, choose.SelectedIndex, input.Text)", preview);
        Assert.DoesNotContain("WorkflowClient", preview);
    }

    [Fact]
    public void Explicit_role_search_is_local_and_tracks_the_requested_role_at_the_exact_ordinal()
    {
        var draft = WorkflowStepEditor.Copy(Saved().Steps);
        var match = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "  TEST  ", searchRoles: true));
        Assert.Equal(1, match.Index);
        Assert.Equal("testing", match.RequestedRole);
        Assert.True(match.IsCurrent(draft));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "TEST"));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "Report", searchRoles: true));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "Hidden matching phrase", searchRoles: true));
        Assert.Equal(string.Empty, WorkflowStepEditor.FindDraftSteps(draft, "", searchRoles: true)[3].RequestedRole);
        var title = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "#2"));
        draft[1].Role = "testing-extra";
        Assert.False(match.IsCurrent(draft));
        Assert.True(title.IsCurrent(draft));
        Assert.Equal("testing-extra", Assert.Single(
            WorkflowStepEditor.FindDraftSteps(draft, "TEST", searchRoles: true)).RequestedRole);
    }

    [Theory]
    [InlineData("review\ntesting")]
    [InlineData("review\u202etesting")]
    [InlineData("review\u2028testing")]
    public void Role_search_does_not_display_or_match_malformed_role_labels(string label)
    {
        var draft = Saved().Steps;
        draft[0].Role = label;
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "review", searchRoles: true));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, label, searchRoles: true));
        Assert.Equal(new[] { 1, 2, 3 },
            WorkflowStepEditor.FindDraftSteps(draft, "", searchRoles: true).Select(match => match.Index));
        Assert.Equal(0, Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "#1")).Index);
    }

    [Fact]
    public void Searches_only_current_titles_and_retains_original_ordinals_for_duplicate_titles()
    {
        var saved = Saved();
        var draft = WorkflowStepEditor.Copy(saved.Steps);
        var before = WorkflowStepEditor.Copy(draft);
        var results = WorkflowStepEditor.FindDraftSteps(draft, "  CAFÉ  ");
        Assert.Equal(new[] { 0, 2 }, results.Select(match => match.Index));
        Assert.Same(draft[0], results[0].Step);
        Assert.Same(draft[2], results[1].Step);
        Assert.All(results, result => Assert.True(result.IsCurrent(draft)));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "Hidden matching phrase"));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "testing"));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "cafe")); // Accents are significant.
        for (int i = 0; i < draft.Count; i++)
        {
            Assert.Equal(before[i].Name, draft[i].Name);
            Assert.Equal(before[i].Goal, draft[i].Goal);
            Assert.Equal(before[i].Role, draft[i].Role);
            Assert.Equal(before[i].DependsOnStepIndexes, draft[i].DependsOnStepIndexes);
        }
    }

    [Fact]
    public void Exact_number_finds_an_untitled_card_and_blank_query_lists_the_current_draft()
    {
        var draft = Saved().Steps;
        Assert.Equal(new[] { 0, 1, 2, 3 }, WorkflowStepEditor.FindDraftSteps(draft, " ").Select(match => match.Index));
        var match = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, " #4 "));
        Assert.Equal(3, match.Index);
        Assert.Empty(match.DisplayTitle);
        Assert.Same(draft[3], match.Step);
    }

    [Theory]
    [InlineData("#")]
    [InlineData("#0")]
    [InlineData("#5")]
    [InlineData("#1a")]
    [InlineData("# 1")]
    [InlineData("#１")]
    [InlineData("#0001")]
    public void Invalid_or_out_of_range_numbers_never_jump_to_another_card(string query) =>
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(Saved().Steps, query));

    [Theory]
    [InlineData("reordered")]
    [InlineData("renamed")]
    [InlineData("removed")]
    [InlineData("replaced")]
    [InlineData("aliased")]
    public void Previously_matched_step_never_resolves_after_its_ordinal_title_or_identity_changed(string change)
    {
        var draft = Saved().Steps;
        var match = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "Report"));
        switch (change)
        {
            case "reordered": (draft[1], draft[2]) = (draft[2], draft[1]); break;
            case "renamed": draft[1].Name = "A renamed step"; break;
            case "removed": draft.RemoveAt(1); break;
            case "replaced": draft[1] = WorkflowStepEditor.Copy([draft[1]])[0]; break;
            case "aliased": draft[3] = draft[1]; break;
        }
        Assert.False(match.IsCurrent(draft));
    }

    [Fact]
    public void Finder_refuses_invalid_or_oversized_text_and_bounds_the_visible_label_without_splitting_a_scalar()
    {
        var draft = Saved().Steps;
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, new string('x', 81)));
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, new string((char)0xd800, 1)));
        draft[0].Name = new string((char)0xd800, 1);
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "#1"));
        draft[0].Name = new string('x', 4097);
        Assert.Empty(WorkflowStepEditor.FindDraftSteps(draft, "#1"));
        draft[0].Name = new string('x', 99) + "📄\textra";
        var match = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "#1"));
        Assert.Equal(new string('x', 99) + "…", match.DisplayTitle);
    }

    [Theory]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    [InlineData("\u202e")]
    [InlineData("\u2067")]
    [InlineData("\u061c")]
    public void Finder_label_keeps_the_ordinal_and_role_on_one_row_without_changing_the_title(string control)
    {
        var draft = Saved().Steps;
        string original = "Note" + control + "Step #2";
        draft[0].Name = original;

        var byOrdinal = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "#1"));
        var byRole = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "review", searchRoles: true));

        Assert.Equal("Note Step #2", byOrdinal.DisplayTitle);
        Assert.Equal(byOrdinal.DisplayTitle, byRole.DisplayTitle);
        Assert.Equal(0, byRole.Index);
        Assert.Equal("review", byRole.RequestedRole);
        Assert.True(byOrdinal.IsCurrent(draft));
        Assert.True(byRole.IsCurrent(draft));
        Assert.Equal(original, draft[0].Name);
    }

    [Fact]
    public void Finder_preserves_ordinary_rtl_and_joining_characters_in_titles()
    {
        var draft = Saved().Steps;
        draft[0].Name = "مراجعة 👩‍💻";
        var match = Assert.Single(WorkflowStepEditor.FindDraftSteps(draft, "#1"));
        Assert.Equal(draft[0].Name, match.DisplayTitle);
    }

    [Fact]
    public void Jump_targets_the_existing_name_box_without_rendering_or_submitting_the_draft()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int a = view.IndexOf("finderGo.Click +=", StringComparison.Ordinal);
        Assert.True(a >= 0);
        string jump = view[a..view.IndexOf("void RenderSteps(", a, StringComparison.Ordinal)];
        Assert.Contains("!RangeVisitCurrent() || !stepFinder.IsExpanded", jump);
        Assert.Contains("!finderResults.Items.Contains(selected) || !match.IsCurrent(steps)", jump);
        Assert.Contains("ReferenceEquals(target.Step, match.Step)", jump);
        Assert.Contains("cards.Children.Contains(target.Card)", jump);
        Assert.Contains("target.NameBox.Focus(FocusState.Programmatic)", jump);
        Assert.DoesNotContain("RenderSteps(", jump);
        Assert.DoesNotContain("WorkflowClient", jump);
        Assert.DoesNotContain("await ", jump);
        Assert.Contains("stepFinder.IsEnabled = false;", view);
        Assert.Contains("draftTargets.Clear();", view);
        Assert.Contains("searchRoles: finderByRole.IsChecked == true", view);
        Assert.Contains("finderByRole.IsChecked = false;", view);
        string roleChange = view.Split("step.Role = selectedRoleName;", StringSplitOptions.None)[1]
            .Split("CheckInsertedDraft();", StringSplitOptions.None)[0];
        Assert.Contains("RefreshDraftFinder();", roleChange);
    }
}
