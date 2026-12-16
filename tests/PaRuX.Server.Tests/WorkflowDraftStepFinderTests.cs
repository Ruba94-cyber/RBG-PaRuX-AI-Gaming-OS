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
    }
}
