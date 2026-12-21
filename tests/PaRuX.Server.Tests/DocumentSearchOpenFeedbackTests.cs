using System.Linq;
using System.IO;
using System;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchOpenFeedbackTests
{
    [Fact]
    public void Navigation_uses_visible_response_order_and_skips_other_files_and_versions()
    {
        const string group = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        object start = new(), anchor = new(), finish = new();
        DocumentSearchReturnedNavigation.Row[] rows =
        [
            new(start, group, false, true), new(new object(), other, false, true),
            new(new object(), group, false, false), new(anchor, group, false, true),
            new(new object(), group, true, true), new(finish, group, false, true)
        ];

        var neighbors = DocumentSearchReturnedNavigation.Neighbors(rows, anchor, group);
        Assert.Same(start, neighbors.Previous);
        Assert.Same(finish, neighbors.Next);
        Assert.Null(DocumentSearchReturnedNavigation.Neighbors(rows, start, group).Previous);
        Assert.Null(DocumentSearchReturnedNavigation.Neighbors(rows, finish, group).Next);
        var reordered = DocumentSearchReturnedNavigation.Neighbors(rows.Reverse().ToArray(), anchor, group);
        Assert.Same(finish, reordered.Previous);
        Assert.Same(start, reordered.Next);
    }

    [Fact]
    public void Navigation_refuses_hidden_replaced_duplicate_or_unscoped_cards()
    {
        const string group = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        object current = new(), other = new();
        var target = new DocumentSearchReturnedNavigation.Row(current, group, false, true);
        var neighbor = new DocumentSearchReturnedNavigation.Row(other, group, false, true);
        Assert.Equal(default, DocumentSearchReturnedNavigation.Neighbors([target, neighbor], current, null));
        Assert.Equal(default, DocumentSearchReturnedNavigation.Neighbors([target, neighbor], current, "not-a-group"));
        Assert.Equal(default, DocumentSearchReturnedNavigation.Neighbors([target, neighbor], new object(), group));
        Assert.Equal(default, DocumentSearchReturnedNavigation.Neighbors([target with { Visible = false }, neighbor], current, group));
        Assert.Equal(default, DocumentSearchReturnedNavigation.Neighbors([target, neighbor, target], current, group));
    }

    [Fact]
    public void Same_document_navigation_only_focuses_the_exact_visible_response_card()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int begin = view.IndexOf("private void AddReturnedExcerptNavigation(", StringComparison.Ordinal);
        int end = view.IndexOf("private void ApplyReturnedResultFilter()", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string navigation = view[begin..end];
        Assert.Contains("ReferenceEquals(_displayedResults, displayed) && _openFeedback.IsDisplayed(displayed)", navigation);
        Assert.Contains("_selectedDocumentGroup == group", navigation);
        Assert.Contains("Neighbors(CaptureReturnedExcerptOrder(), card, group)", navigation);
        Assert.Contains("neighbor.Panel.Children.Contains(target)", navigation);
        Assert.Contains("FocusDocumentControl(target)", navigation);
        Assert.DoesNotContain("DocumentOpener", navigation);
        Assert.DoesNotContain("SearchAsync", navigation);
        Assert.DoesNotContain("Clipboard", navigation);
    }

    [Theory]
    [InlineData(false, false, "Report.pdf, page 7")]
    [InlineData(true, false, "Report.pdf, page 7\nPrevious indexed version.")]
    [InlineData(true, true, "Report.pdf, page 7\nVersione indicizzata precedente.")]
    public void Copied_citation_preserves_its_displayed_label_and_previous_version_warning(bool previous, bool italian, string expected) =>
        Assert.Equal(expected, DocumentSearchCitationCopy.ReadDisplayedLabel("Report.pdf, page 7", previous, italian));

    [Fact]
    public void Returned_results_can_sort_by_file_name_without_changing_original_order_or_ties()
    {
        (string? FileName, int Ordinal)[] returned =
            [("zeta", 0), ("Alpha", 1), (null, 2), ("alpha", 3), ("Beta", 4)];
        var byName = DocumentSearchResultOrder.Project(returned, row => row.FileName, true);

        Assert.Collection(byName, row => Assert.Equal(1, row.Ordinal), row => Assert.Equal(3, row.Ordinal),
            row => Assert.Equal(4, row.Ordinal), row => Assert.Equal(0, row.Ordinal), row => Assert.Equal(2, row.Ordinal));
        var asReturned = DocumentSearchResultOrder.Project(returned,
            _ => throw new InvalidOperationException("The default order must not read names."), false);
        Assert.Same(returned, asReturned);
        Assert.Collection(returned, row => Assert.Equal(0, row.Ordinal), row => Assert.Equal(1, row.Ordinal),
            row => Assert.Equal(2, row.Ordinal), row => Assert.Equal(3, row.Ordinal), row => Assert.Equal(4, row.Ordinal));
    }

    [Fact]
    public void Result_order_changes_only_the_displayed_cards_and_resets_on_new_results()
    {
        const string relative = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int retire = view.IndexOf("private void RetireDisplayedResults()", StringComparison.Ordinal);
        int start = view.IndexOf("private void ApplyReturnedResultOrder()", StringComparison.Ordinal);
        int after = view.IndexOf("private void ApplyReturnedResultFilter()", StringComparison.Ordinal);
        Assert.True(retire >= 0 && start > retire && after > start);
        string order = view[start..after];
        Assert.Contains("_openFeedback.IsDisplayed(displayed)", order);
        Assert.Contains("_openFeedback.RetirePendingOpen()", order);
        Assert.Contains("DocumentSearchResultOrder.Project(_resultRows, row => row.FileName", order);
        Assert.Contains("_results.Children.Remove(card)", order);
        Assert.Contains("_results.Children.Insert(i, card)", order);
        Assert.DoesNotContain("SearchAsync", order);
        Assert.DoesNotContain("_comparison", order);
        Assert.Contains("_returnedResultOrder.SelectedIndex = 0", view[retire..start]);
    }

    [Fact]
    public void Citation_copy_rejects_empty_multiline_malformed_or_oversized_labels_without_rewriting_them()
    {
        Assert.Null(DocumentSearchCitationCopy.ReadDisplayedLabel(null, false, false));
        Assert.Null(DocumentSearchCitationCopy.ReadDisplayedLabel(" ", false, false));
        Assert.Null(DocumentSearchCitationCopy.ReadDisplayedLabel("p. 7\nother label", true, false));
        Assert.Null(DocumentSearchCitationCopy.ReadDisplayedLabel("p. 7\u2028other label", false, false));
        Assert.Null(DocumentSearchCitationCopy.ReadDisplayedLabel(new string((char)0xd800, 1), false, false));
        Assert.Null(DocumentSearchCitationCopy.ReadDisplayedLabel(new string('x', 513), false, false));
        Assert.Equal(new string('x', 512), DocumentSearchCitationCopy.ReadDisplayedLabel(new string('x', 512), false, false));
        const string displayed = "Caffe\u0300 🌿.pdf, p. 7";
        Assert.Equal(displayed, DocumentSearchCitationCopy.ReadDisplayedLabel(displayed, false, false));
    }

    [Fact]
    public void Citation_copy_uses_its_visible_result_and_never_opens_searches_or_copies_other_metadata()
    {
        const string relative = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("private void AddCitationCopyAction(", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string action = view[begin..view.IndexOf("private void AddOpenAction(", begin, StringComparison.Ordinal)];
        Assert.Contains("canUseRow() && IsLoaded && item.IsLoaded && item.Children.Contains(copy)", action);
        Assert.Contains("ReferenceEquals(XamlRoot, root) && ReferenceEquals(item.XamlRoot, root)", action);
        Assert.Contains("package.SetText(text);", action);
        Assert.Contains("if (!OwnsCopy()) return;\n                    copied = Clipboard.SetContentWithOptions(", action.Replace("\r\n", "\n"));
        Assert.Contains("IsAllowedInHistory = false", action);
        Assert.Contains("IsRoamable = false", action);
        Assert.DoesNotContain("Clipboard.SetContent(", action);
        Assert.DoesNotContain("FilePath", action);
        Assert.DoesNotContain("SearchAsync", action);
        Assert.DoesNotContain("DocumentOpener", action);
        Assert.Contains("AddCitationCopyAction(item, hit.Citation, hit.IsPreviousIndexedVersion, CanUseRow);", view);
    }

    [Theory]
    [InlineData("Caffè.pdf", "CAFFE\u0300", true)]
    [InlineData("Caffe\u0300.pdf", "CAFFÈ", true)]
    [InlineData("Caffe\u0300.pdf", "CAFFE", false)]
    [InlineData("Caffè.pdf", "CAFFE", false)]
    [InlineData("Ofﬁce file.pdf", "office", false)]
    public void Returned_file_filter_matches_only_canonical_forms(string file, string filter, bool expected) =>
        Assert.Equal(expected, DocumentSearchResultFilter.Matches(file, "page 1", filter));

    [Fact]
    public void Canonical_citation_filter_keeps_fields_independent_and_refuses_malformed_unicode()
    {
        string malformed = new string(['x', (char)0xd800]);
        Assert.True(DocumentSearchResultFilter.Matches(malformed, "Entrée — p. 5", "  e\u0301e — p. 5 "));
        Assert.False(DocumentSearchResultFilter.Matches("Entrée", "p. 5", malformed));
        Assert.False(DocumentSearchResultFilter.Matches("Entrée", "p. 5", "Entrée p. 5"));
        Assert.False(DocumentSearchResultFilter.Matches("Report.pdf", "Caffe\u0300", "Caffe"));
    }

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

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public void Version_filter_hides_only_explicitly_previous_copies(bool previous, bool hidePrevious, bool visible) =>
        Assert.Equal(visible, DocumentSearchResultFilter.MatchesVersion(previous, hidePrevious));

    [Fact]
    public void Version_filter_preserves_text_and_document_scope_and_can_restore_an_empty_group()
    {
        const string previousGroup = "d772353755534d44b2c27ed3b7a24ddd";
        const string indexedGroup = "d772353755534d44b2c27ed3b7a24ddf";
        var rows = new[] {
            (Citation: "p. 7", Group: previousGroup, Previous: true),
            (Citation: "p. 7", Group: indexedGroup, Previous: false),
            (Citation: "p. 8", Group: previousGroup, Previous: true)
        };
        int CountMatches(string? active, string filter, bool hidePrevious) => rows.Count(row =>
            DocumentSearchResultFilter.Matches("manual.pdf", row.Citation, filter)
            && DocumentSearchResultFilter.MatchesDocumentGroup(active, row.Group)
            && DocumentSearchResultFilter.MatchesVersion(row.Previous, hidePrevious));
        Assert.Equal(0, CountMatches(previousGroup, "p. 7", true));
        Assert.Equal(1, CountMatches(previousGroup, "p. 7", false));
        Assert.Equal(1, CountMatches(indexedGroup, "p. 7", true));
        Assert.Equal(2, CountMatches(null, "p. 7", false));
        Assert.Equal(1, CountMatches(null, "p. 7", true));
        Assert.Equal(0, CountMatches(indexedGroup, "p. 8", false));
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
        Assert.Contains("AddOpenAction(item, hit, displayed, CanUseRow, reviewedCore);", search);
        int openStart = view.IndexOf("private void AddOpenAction(", StringComparison.Ordinal);
        Assert.True(openStart >= 0);
        Assert.Contains("canUseRow() && isCurrent()", view[openStart..view.IndexOf("private async Task SearchAsync()", openStart, StringComparison.Ordinal)]);
        Assert.Contains("DocSearch_ClearResultFilter_Button", view);
    }

    [Fact]
    public void Windows_excerpt_filter_is_opt_in_and_only_uses_the_returned_card_projection()
    {
        const string file = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        int retire = view.IndexOf("private void RetireDisplayedResults()", StringComparison.Ordinal);
        int apply = view.IndexOf("private void ApplyReturnedResultFilter()", retire, StringComparison.Ordinal);
        int end = view.IndexOf("private void CancelPendingSearch()", apply, StringComparison.Ordinal);
        string body = view[apply..end];
        Assert.Contains("_filterByExcerpt.IsChecked = false;", view[retire..apply]);
        Assert.Contains("_filterByExcerpt.IsChecked == true", body);
        Assert.Contains("excerptQuery.Matches(row.Excerpt)", body);
        Assert.Contains("MatchesDocumentGroup(_selectedDocumentGroup, row.Group)", body);
        Assert.Contains("MatchesVersion(row.Previous, filteringVersions)", body);
        Assert.Contains("RetirePendingOpen", body);
        Assert.DoesNotContain("SearchAsync", body);
        Assert.DoesNotContain("DocumentOpener", body);
        Assert.Contains("_resultRows.Add((hit.FileName, hit.Citation, new DocumentSearchResultFilter.SearchableExcerpt(excerpt)", view);
    }

    [Fact]
    public void Windows_version_filter_is_scoped_to_displayed_hits_and_resets_without_requerying()
    {
        const string file = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/KnowledgeClient.cs"));
        Assert.Contains("previous.ValueKind == JsonValueKind.True", client);
        Assert.Contains("_hidePreviousVersions.Checked += (_, _) => ApplyReturnedResultFilter();", view);
        Assert.Contains("_hidePreviousVersions.Unchecked += (_, _) => ApplyReturnedResultFilter();", view);
        int start = view.IndexOf("private void RetireDisplayedResults()", StringComparison.Ordinal);
        int filterStart = view.IndexOf("private void ApplyReturnedResultFilter()", start, StringComparison.Ordinal);
        int end = view.IndexOf("private void CancelPendingSearch()", filterStart, StringComparison.Ordinal);
        Assert.Contains("_displayedResults = null;", view[start..filterStart]);
        Assert.Contains("_hidePreviousVersions.IsChecked = false;", view[start..filterStart]);
        string filter = view[filterStart..end];
        Assert.Contains("_openFeedback.IsDisplayed(displayed)", filter);
        Assert.Contains("_resultRows.Any(row => row.Previous)", filter);
        Assert.Contains("MatchesVersion(row.Previous, filteringVersions)", filter);
        Assert.Contains("if (changedSubset) _openFeedback.RetirePendingOpen();", filter);
        Assert.Contains("The current files were not checked.", filter);
        Assert.DoesNotContain("SearchAsync", filter);
        Assert.DoesNotContain("DocumentOpener", filter);
        Assert.DoesNotContain("SetSearchScope(", filter);
        Assert.DoesNotContain("_selectedDocumentGroup = null;", filter);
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

    [Fact]
    public void Retained_citation_uses_current_file_review_never_the_positioned_route()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int review = view.IndexOf("private async Task<string?> ReviewOriginalAsync", StringComparison.Ordinal);
        int action = view.IndexOf("private void AddOpenAction", StringComparison.Ordinal);
        int search = view.IndexOf("private async Task SearchAsync", StringComparison.Ordinal);
        Assert.True(review >= 0 && action > review && search > action);
        string dialog = view[review..action];
        Assert.Contains("previous indexed version", dialog);
        Assert.Contains("not jump to the old citation", dialog);
        Assert.Contains("ContentDialogResult.Primary || !isCurrent()", dialog);
        Assert.Contains("OpenReviewedCorporateOriginal(reviewed", dialog);
        Assert.DoesNotContain("DocumentOpener.OpenAsync(", dialog);

        string open = view[action..search];
        Assert.Contains("bool previous = hit.IsPreviousIndexedVersion;", open);
        Assert.Contains("bool reviewOriginal = previous || corporate || positionUnconfirmed;", open);
        Assert.Contains("bool canVerifyPosition = !previous && !corporate", open);
        Assert.Contains("verified.OpenCurrentAsync(Current,", open);
        Assert.Contains("!reviewOriginal || CorporateDocumentHandoff.CanReview(hit.FilePath)", open);
        int guarded = open.IndexOf("if (reviewOriginal)", StringComparison.Ordinal);
        int fallback = open.IndexOf("else", guarded, StringComparison.Ordinal);
        Assert.True(guarded >= 0 && fallback > guarded);
        Assert.Contains("OpenReviewedAsync", open[guarded..fallback]);
        Assert.DoesNotContain("DocumentOpener.OpenAsync(", open[guarded..fallback]);
        Assert.Contains("captured.CellRange, captured.Slide, captured.Heading", open[fallback..]);

        Assert.Contains("string displayCitation = hit.Citation;", view[search..]);
        Assert.Contains("Text = displayCitation", view[search..]);
        Assert.Contains("DocumentSearchExcerpt.FromReturnedText(hit.Text)", view[search..]);
    }
    [Fact]
    public void Retired_core_at_click_or_after_file_verification_has_status_but_no_launch()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int status = view.IndexOf("string? NoLongerVerified() => !OwnsClick() ? null", StringComparison.Ordinal);
        int before = view.IndexOf("if (!Current()) return NoLongerVerified();", status, StringComparison.Ordinal);
        int verify = view.IndexOf("await DocumentPositionHandoff.VerifyAsync", before, StringComparison.Ordinal);
        int after = view.IndexOf("if (!Current()) return NoLongerVerified();", verify, StringComparison.Ordinal);
        int launch = view.IndexOf("await verified.OpenCurrentAsync(Current,", after, StringComparison.Ordinal);
        int beforeReview = view.IndexOf("if (!Current()) return NoLongerVerified();", launch, StringComparison.Ordinal);
        int review = view.IndexOf("await ReviewOriginalAsync(captured.FilePath, Current,", beforeReview, StringComparison.Ordinal);
        Assert.True(0 <= status && status < before && before < verify && verify < after
            && after < launch && launch < beforeReview && beforeReview < review);
        Assert.Contains("citation position is unconfirmed and no file was opened", view[status..before]);
        Assert.Contains("The external app may allow edits or use the network", view[
            view.IndexOf("PaRuX could not verify the current file against the indexed citation", StringComparison.Ordinal)..][..260]);
        Assert.Contains("return review ?? (Current() ? null : NoLongerVerified());", view[review..]);
    }

}
