using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchExcerptComparisonTests
{
    [Fact]
    public void Two_distinct_returned_cards_can_be_compared_without_replacing_exact_evidence()
    {
        var displayed = new DocumentSearchOpenFeedback.ResultList();
        var first = Item(displayed, "First part", "same indexed citation");
        var second = Item(displayed, "Different retained part", "same indexed citation", prior: true);
        var comparison = new DocumentSearchExcerptComparison();
        Assert.True(comparison.TryAdd(displayed, first, _ => true));
        Assert.False(comparison.TryAdd(displayed, first with { }, _ => true));
        Assert.True(comparison.TryAdd(displayed, second, _ => true));
        Assert.False(comparison.TryAdd(displayed, Item(displayed, "Third", "different"), _ => true));
        var reviewed = comparison.RetainVisible(displayed, _ => true);
        Assert.Same(first, reviewed.First);
        Assert.Same(second, reviewed.Second);
        Assert.Equal("Different retained part", reviewed.Second!.Excerpt.Summary);
        Assert.True(reviewed.Second.Previous);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_hidden_selected_card_retires_the_pair_without_resurrecting_it(bool hideFirst)
    {
        var displayed = new DocumentSearchOpenFeedback.ResultList();
        var first = Item(displayed, "First", "one");
        var second = Item(displayed, "Second", "two");
        var comparison = new DocumentSearchExcerptComparison();
        Assert.True(comparison.TryAdd(displayed, first, _ => true));
        Assert.True(comparison.TryAdd(displayed, second, _ => true));
        object hidden = hideFirst ? first.Card : second.Card;
        Assert.Equal((null, null), comparison.RetainVisible(displayed, card => !ReferenceEquals(card, hidden)));
        Assert.Equal((null, null), comparison.RetainVisible(displayed, _ => true));
    }

    [Fact]
    public void Results_from_retired_or_hidden_lists_cannot_supply_a_comparison()
    {
        var retired = new DocumentSearchOpenFeedback.ResultList();
        var active = new DocumentSearchOpenFeedback.ResultList();
        var first = Item(retired, "Retired", "one");
        var comparison = new DocumentSearchExcerptComparison();
        Assert.True(comparison.TryAdd(retired, first, _ => true));
        Assert.False(comparison.TryAdd(active, first, _ => true));
        Assert.False(comparison.TryAdd(active, Item(active, "Hidden", "two"), _ => false));
        Assert.False(comparison.TryAdd(active, Item(active, "", "two"), _ => true));
        Assert.Equal((null, null), comparison.RetainVisible(active, _ => true));
        Assert.True(comparison.TryAdd(active, Item(active, "Current", "two"), _ => true));
        Assert.Null(comparison.RetainVisible(active, _ => true).Second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Removing_either_exact_excerpt_keeps_its_partner_and_accepts_a_replacement(bool removeFirst)
    {
        var active = new DocumentSearchOpenFeedback.ResultList();
        var first = Item(active, "one", "First", prior: true);
        var second = Item(active, "two", "Second", prior: true);
        var replacement = Item(active, "three", "Third");
        var comparison = new DocumentSearchExcerptComparison();
        Assert.True(comparison.TryAdd(active, first, _ => true));
        Assert.True(comparison.TryAdd(active, second, _ => true));
        var removed = removeFirst ? first : second;
        var kept = removeFirst ? second : first;
        Assert.True(comparison.TryRemove(active, removed, _ => true));
        Assert.Equal((kept, null), comparison.RetainVisible(active, _ => true));
        Assert.True(comparison.TryAdd(active, replacement, _ => true));
        Assert.False(comparison.TryRemove(active, removed, _ => true));
        Assert.Equal((kept, replacement), comparison.RetainVisible(active, _ => true));
        Assert.True(kept.Previous);
    }

    [Fact]
    public void Retired_or_value_equivalent_remove_cannot_change_the_current_selection()
    {
        var active = new DocumentSearchOpenFeedback.ResultList();
        var prior = new DocumentSearchOpenFeedback.ResultList();
        var first = Item(active, "one", "First");
        var comparison = new DocumentSearchExcerptComparison();
        Assert.True(comparison.TryAdd(active, first, _ => true));
        Assert.False(comparison.TryRemove(prior, first, _ => true));
        Assert.False(comparison.TryRemove(active, first with { }, _ => true));
        Assert.False(comparison.TryRemove(active, first, _ => false));
        Assert.Equal((first, null), comparison.RetainVisible(active, _ => true));
        Assert.True(comparison.TryRemove(active, first, _ => true));
        Assert.Equal((null, null), comparison.RetainVisible(active, _ => true));
    }

    [Fact]
    public void Locate_returns_the_exact_visible_compared_control_even_when_labels_match()
    {
        var active = new DocumentSearchOpenFeedback.ResultList();
        var stale = new DocumentSearchOpenFeedback.ResultList();
        var first = Item(active, "First", "same") with { ResultControl = new object() };
        var second = Item(active, "Second", "same", prior: true) with { ResultControl = new object() };
        var comparison = new DocumentSearchExcerptComparison();
        Assert.True(comparison.TryAdd(active, first, _ => true));
        Assert.True(comparison.TryAdd(active, second, _ => true));
        Assert.Same(first.ResultControl, comparison.FindVisibleResultControl(active, first, _ => true));
        Assert.Same(second.ResultControl, comparison.FindVisibleResultControl(active, second, _ => true));
        Assert.Null(comparison.FindVisibleResultControl(active, first with { }, _ => true));
        Assert.Null(comparison.FindVisibleResultControl(stale, first, _ => true));
        Assert.Null(comparison.FindVisibleResultControl(active, first, card => !ReferenceEquals(card, second.Card)));
        Assert.True(comparison.TryRemove(active, first, _ => true));
        Assert.Null(comparison.FindVisibleResultControl(active, first, _ => true));
        Assert.Same(second.ResultControl, comparison.FindVisibleResultControl(active, second, _ => true));
    }

    [Fact]
    public void Windows_comparison_uses_only_displayed_rows_without_files_search_or_clipboard()
    {
        const string file = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        int start = view.IndexOf("private void RefreshExcerptComparison(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string review = view[start..view.IndexOf("private void CancelPendingSearch(", start, StringComparison.Ordinal)];
        Assert.Contains("_openFeedback.IsDisplayed(displayed)", review);
        Assert.Contains("_comparison.RetainVisible(current, IsVisibleComparisonCard)", review);
        Assert.Contains("row.Excerpt.Expanded ?? row.Excerpt.Summary", review);
        Assert.Contains("if (row.Previous)", review);
        Assert.Contains("_comparisonRows.Children.Contains(remove)", review);
        Assert.Contains("_comparison.TryRemove(shown, row, IsVisibleComparisonCard)", review);
        Assert.Contains("_comparisonRows.Children.Contains(locate)", review);
        Assert.Contains("_comparison.FindVisibleResultControl(shown, row, IsVisibleComparisonCard) is not Button target", review);
        Assert.Contains("!resultCard.Children.Contains(target)", review);
        Assert.Contains("!target.IsLoaded || !target.IsEnabled", review);
        Assert.Contains("FocusDocumentControl(target);", review);
        Assert.Contains("{ ResultControl = compare };", view);
        Assert.DoesNotContain("KnowledgeClient", review);
        Assert.DoesNotContain("DocumentOpener", review);
        Assert.DoesNotContain("Clipboard", review);
        Assert.Contains("if (changedSubset) RefreshExcerptComparison();", view);
        Assert.Contains("!CanUseRow() || !item.Children.Contains(compare)", view);
    }

    [Fact]
    public void Excerpt_remove_preserves_keyboard_focus_before_rebuilding_only_the_current_comparison()
    {
        const string file = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, file));
        int a = view.IndexOf("private void RemoveComparedExcerpt(", StringComparison.Ordinal);
        Assert.True(a >= 0);
        string remove = view[a..view.IndexOf("private void CancelPendingSearch(", a, StringComparison.Ordinal)];
        Assert.Contains("ReferenceEquals(XamlRoot, root) && ReferenceEquals(_displayedResults, shown)", remove);
        Assert.Contains("remove.FocusState == FocusState.Keyboard", remove);
        Assert.Contains("ReferenceEquals(FocusManager.GetFocusedElement(root), remove)", remove);
        Assert.Contains("remaining is null ? _resultFilter : _clearExcerptComparison", remove);
        int focus = remove.IndexOf("target.Focus(FocusState.Keyboard)", StringComparison.Ordinal);
        int refresh = remove.IndexOf("if (OwnsRemove()) RefreshExcerptComparison();", StringComparison.Ordinal);
        Assert.True(focus >= 0 && refresh > focus);
    }

    private static DocumentSearchExcerptComparison.Row Item(DocumentSearchOpenFeedback.ResultList displayed,
        string text, string citation, bool prior = false) =>
        new(displayed, new object(), citation, DocumentSearchExcerpt.FromReturnedText(text), prior);
}
