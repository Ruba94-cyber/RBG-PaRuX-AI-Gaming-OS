using System.Globalization;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchSavedCollectionPresenterTests
{
    private static readonly Guid Previous = new("77777777-8888-9999-aaaa-bbbbbbbbbbbb");
    private static readonly Guid Latest = new("11111111-2222-3333-4444-555555555555");
    private static readonly DateTimeOffset When = new(2026, 12, 5, 12, 15, 0, TimeSpan.Zero);

    private static GoalResearchScheduleDetails Details(Guid? latest, Guid? saved, string? outcome, DateTimeOffset time) =>
        new(new(new("s", new("synthetic", ["fixture.example"], 1), 60, When), true, null, false, outcome,
                LastSettledRunId: latest),
            saved is { } id ? new GoalResearchSavedCollection(id, time, new([], 0, 0, 0, 0)) : null);

    [Theory]
    [InlineData("collected")]
    [InlineData("draft_ready")]
    [InlineData("failed")]
    [InlineData("interrupted")]
    public void Nonempty_equal_ids_identify_latest_without_reinterpreting_outcome(string outcome)
    {
        var details = Details(Latest, Latest, outcome, When);
        var view = GoalResearchSavedCollectionPresenter.Present(details, false, CultureInfo.InvariantCulture)!.Value;
        Assert.Equal("Saved sources from the latest settled run.", view.Heading);
        Assert.Equal("Collection saved: " + When.ToLocalTime().ToString("g", CultureInfo.InvariantCulture), view.SavedTime);
        Assert.DoesNotContain(Latest.ToString(), view.Heading, StringComparison.Ordinal);
        Assert.DoesNotContain(outcome, view.Heading, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("interrupted")]
    public void New_failure_or_interrupt_does_not_attribute_retained_sources_to_it(string outcome)
    {
        var details = Details(Latest, Previous, outcome, When);
        var en = GoalResearchSavedCollectionPresenter.Present(details, false)!.Value;
        var it = GoalResearchSavedCollectionPresenter.Present(details, true)!.Value;
        Assert.Equal("Sources retained from a previous run.", en.Heading);
        Assert.Equal("Fonti conservate da un’esecuzione precedente.", it.Heading);
        Assert.StartsWith("Raccolta salvata il: ", it.SavedTime);
        Assert.DoesNotContain(Previous.ToString(), it.Heading, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_or_empty_identity_remains_unverified_and_missing_collection_has_no_header()
    {
        foreach ((Guid? latest, Guid saved) in new (Guid?, Guid)[] { (null, Previous), (Guid.Empty, Previous), (Latest, Guid.Empty), (Guid.Empty, Guid.Empty) })
        {
            var details = Details(latest, saved, "failed", default);
            var view = GoalResearchSavedCollectionPresenter.Present(details, true)!.Value;
            Assert.Equal("Origine della raccolta di fonti salvata non verificata.", view.Heading);
            Assert.Null(view.SavedTime);
        }
        Assert.Null(GoalResearchSavedCollectionPresenter.Present(Details(Latest, null, null, When), false));
    }

    [Fact]
    public void Desktop_labels_only_existing_collection_and_retains_the_exact_draft_and_outcome_checks()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("if (settledOpening is null && overview.LastOutcome is { } outcome)", source, StringComparison.Ordinal);
        Assert.Contains("if (details.LastCollection is { } previousCollection && previousCollection.RunId != settledOpening?.RunId)", source, StringComparison.Ordinal);
        Assert.Contains("GoalResearchSavedCollectionPresenter.Present(details", source, StringComparison.Ordinal);
        Assert.Contains("if (savedSources.SavedTime is { } savedTime) AddResultLine(savedTime);", source, StringComparison.Ordinal);
        Assert.Contains("GoalResearchSavedCollectionPresenter.HasReviewableSavedSources(previousCollection, approval.Scope, allowEmpty: true)", source,
            StringComparison.Ordinal);
        Assert.Contains("GoalResearchSavedCollectionPresenter.ReviewSavedDraft(savedDraft, previousCollection, approval.Scope)", source,
            StringComparison.Ordinal);
        Assert.Contains("RenderResultContent(previousCollection, reviewableDraft)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Desktop_keeps_the_opening_saved_evidence_separate_from_current_run_checks()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("checkRun.Click +=", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int next = view.IndexOf("stop.Click +=", begin, StringComparison.Ordinal);
        Assert.True(next > begin);
        string statusCheck = view[begin..next];
        Assert.Contains("Workflows_ResearchSchedules_SavedAtOpening", view);
        Assert.Contains("Saved when this review opened (not a live result).", view);
        Assert.Contains("RenderExactRunResult(result, bringIntoView: true);", statusCheck);
        int exactRender = view.IndexOf("void RenderExactRunResult", StringComparison.Ordinal);
        int settledRender = view.IndexOf("if (settledOpening is { } settled)", exactRender, StringComparison.Ordinal);
        Assert.True(exactRender >= 0 && settledRender > exactRender);
        string exactPanel = view[exactRender..settledRender];
        Assert.Contains("RenderResultContent(collection, result.Draft, resultPanel)", exactPanel);
        Assert.DoesNotContain("savedAtOpeningPanel", exactPanel);
        Assert.Contains("resultPanel.Children.Clear();", statusCheck);
        Assert.DoesNotContain("savedAtOpeningPanel", statusCheck);
        Assert.DoesNotContain("AddResultLine(", statusCheck);
    }

    [Fact]
    public void Missing_timestamp_is_not_manufactured_even_for_latest_age()
    {
        var view = GoalResearchSavedCollectionPresenter.Present(Details(Latest, Latest, null, default), true)!.Value;
        Assert.Equal("Fonti salvate dall’ultima esecuzione conclusa.", view.Heading);
        Assert.Null(view.SavedTime);
    }
}
