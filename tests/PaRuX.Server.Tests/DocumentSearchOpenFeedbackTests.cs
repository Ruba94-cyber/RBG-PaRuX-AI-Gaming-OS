using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchOpenFeedbackTests
{
    [Theory]
    [InlineData("  REPaIr  ", true, true, false)]
    [InlineData("Sheet 2", false, true, false)]
    [InlineData("report.pdf", false, false, true)]
    [InlineData("", true, true, true)]
    [InlineData("unknown", false, false, false)]
    public void Returned_filter_uses_only_displayed_filename_or_citation(string filter,
        bool first, bool second, bool third)
    {
        Assert.Equal(first, DocumentSearchResultFilter.Matches("repair manual.pdf", "page 1", filter));
        Assert.Equal(second, DocumentSearchResultFilter.Matches("notes.xlsx", "Repairs, Sheet 2", filter));
        Assert.Equal(third, DocumentSearchResultFilter.Matches("report.pdf", "page 1", filter));
    }

    [Fact]
    public void Returned_filter_refuses_an_over_limit_label_query()
    {
        string query = new('a', DocumentSearchResultFilter.MaximumLength + 1);
        Assert.False(DocumentSearchResultFilter.Matches(query, "", query));
        Assert.False(DocumentSearchResultFilter.Matches(null, null, "match"));
    }

    [Fact]
    public void Windows_result_filter_wiring_reuses_only_received_rows_and_retires_them_before_a_new_search()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int start = view.IndexOf("private void ApplyReturnedResultFilter()", StringComparison.Ordinal);
        int end = view.IndexOf("private void CancelPendingSearch()", start, StringComparison.Ordinal);
        string filter = view[start..end];
        Assert.Contains("row.FileName, row.Citation", filter);
        Assert.Contains("None of the", filter);
        Assert.Contains("_openFeedback.RetirePendingOpen()", filter);
        Assert.DoesNotContain("SearchAsync(", filter);
        Assert.DoesNotContain("DocumentOpener", filter);
        Assert.DoesNotContain("_query", filter);

        string search = view[view.IndexOf("private async Task SearchAsync()", StringComparison.Ordinal)..];
        Assert.True(search.IndexOf("RetireDisplayedResults();", StringComparison.Ordinal) <
            search.IndexOf("KnowledgeClient.Current.SearchAsync(", StringComparison.Ordinal));
        Assert.Contains("card.Visibility == Visibility.Visible", search);
        Assert.Contains("CanUseRow() && isCurrent()", search);
        Assert.Contains("DocSearch_ClearResultFilter_Button", view);
    }

    [Fact]
    public async Task Returned_filter_retires_pending_review_feedback_without_replacing_the_result_list()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var displayed = feedback.BeginResults();
        var release = new TaskCompletionSource<bool>();
        var status = new List<string>();
        bool couldContinue = true;
        Task previous = feedback.OpenReviewedAsync(displayed, async isCurrent =>
        {
            await release.Task;
            couldContinue = isCurrent();
            return "retired feedback";
        }, status.Add);

        feedback.RetirePendingOpen();
        release.SetResult(true);
        await previous;

        Assert.False(couldContinue);
        Assert.Empty(status);
        Assert.True(feedback.IsDisplayed(displayed));
        await feedback.OpenAsync(displayed, () => Task.FromResult("new click"), status.Add);
        Assert.Equal(new[] { "new click" }, status);
    }

    [Fact]
    public async Task Retiring_results_ignores_pending_feedback_and_rejects_late_clicks()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var retired = feedback.BeginResults();
        var old = new TaskCompletionSource<string>();
        var status = new List<string>();
        int opens = 0;
        Task opening = feedback.OpenAsync(retired, () => { opens++; return old.Task; }, status.Add);

        feedback.RetireResults();
        await feedback.OpenAsync(retired, () => { opens++; return Task.FromResult("stale click"); }, status.Add);
        old.SetResult("old completion");
        await opening;

        Assert.Equal(1, opens);
        Assert.Empty(status);
    }

    [Fact]
    public async Task Replacing_results_cannot_publish_feedback_from_the_previous_list()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var previous = feedback.BeginResults();
        var old = new TaskCompletionSource<string>();
        var status = new List<string>();
        Task opening = feedback.OpenAsync(previous, () => old.Task, status.Add);

        var current = feedback.BeginResults();
        await feedback.OpenAsync(current, () => Task.FromResult("current list"), status.Add);
        old.SetResult("previous list");
        await opening;

        Assert.Equal(new[] { "current list" }, status);
    }

    [Fact]
    public async Task Hiding_suspends_retained_rows_without_reviving_the_pending_click_on_return()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var list = feedback.BeginResults();
        var pending = new TaskCompletionSource<string>();
        var status = new List<string>();
        int opens = 0;
        Task opening = feedback.OpenAsync(list, () => { opens++; return pending.Task; }, status.Add);

        feedback.Suspend();
        await feedback.OpenAsync(list, () => { opens++; return Task.FromResult("hidden click"); }, status.Add);
        feedback.Resume();
        pending.SetResult("completion from before hiding");
        await opening;

        Assert.Equal(1, opens);
        Assert.Empty(status);
        await feedback.OpenAsync(list, () => { opens++; return Task.FromResult("click after reshow"); }, status.Add);
        Assert.Equal(2, opens);
        Assert.Equal(new[] { "click after reshow" }, status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_latest_admitted_click_can_publish_in_either_completion_order(bool newerFinishesFirst)
    {
        var feedback = new DocumentSearchOpenFeedback();
        var list = feedback.BeginResults();
        var earlier = new TaskCompletionSource<string>();
        var newer = new TaskCompletionSource<string>();
        var status = new List<string>();
        Task first = feedback.OpenAsync(list, () => earlier.Task, status.Add);
        Task second = feedback.OpenAsync(list, () => newer.Task, status.Add);

        if (newerFinishesFirst)
        {
            newer.SetResult("latest click");
            await second;
        }

        earlier.SetResult("earlier click");
        await first;

        if (!newerFinishesFirst)
        {
            Assert.Empty(status);
            newer.SetResult("latest click");
            await second;
        }

        Assert.Equal(new[] { "latest click" }, status);
    }
}
