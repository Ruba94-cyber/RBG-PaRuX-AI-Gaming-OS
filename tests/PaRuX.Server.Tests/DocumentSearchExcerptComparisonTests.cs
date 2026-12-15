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
        Assert.DoesNotContain("KnowledgeClient", review);
        Assert.DoesNotContain("DocumentOpener", review);
        Assert.DoesNotContain("Clipboard", review);
        Assert.Contains("if (changedSubset) RefreshExcerptComparison();", view);
        Assert.Contains("!CanUseRow() || !item.Children.Contains(compare)", view);
    }

    private static DocumentSearchExcerptComparison.Row Item(DocumentSearchOpenFeedback.ResultList displayed,
        string text, string citation, bool prior = false) =>
        new(displayed, new object(), citation, DocumentSearchExcerpt.FromReturnedText(text), prior);
}
