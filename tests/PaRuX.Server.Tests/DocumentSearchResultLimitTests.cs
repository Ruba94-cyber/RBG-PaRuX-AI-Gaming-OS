using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchResultLimitTests
{
    [Theory]
    [InlineData(0, 15)]
    [InlineData(1, 30)]
    [InlineData(2, 50)]
    [InlineData(-1, null)]
    [InlineData(3, null)]
    public void Only_listed_choices_resolve_to_a_bounded_result_count(int selected, int? expected) =>
        Assert.Equal(expected, DocumentSearchResultLimit.Resolve(selected));

    [Fact]
    public void Reaching_the_cap_does_not_claim_that_more_matches_exist()
    {
        Assert.Equal("5 results returned", DocumentSearchResultLimit.Describe(5, 15, false));
        Assert.Equal("Showing up to 30 results. There may be more.", DocumentSearchResultLimit.Describe(30, 30, false));
        Assert.Equal("Visualizzati fino a 50 risultati. Potrebbero essercene altri.", DocumentSearchResultLimit.Describe(50, 50, true));
    }

    [Fact]
    public void Windows_uses_the_explicit_bound_on_the_existing_scoped_search_only()
    {
        const string relative = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("_resultLimit.SelectedIndex = 0;", view);
        Assert.Contains("_resultLimit.SelectionChanged += (_, _) => InvalidateEditedSearch();", view);
        string search = view[view.IndexOf("private async Task SearchAsync()", StringComparison.Ordinal)..];
        Assert.Contains("DocumentSearchResultLimit.Resolve(_resultLimit.SelectedIndex)", search);
        Assert.Contains("string? sourceId = _selectedSearchSource?.Id;", search);
        Assert.Contains("SearchAsync(q, mode, requested, search.Token, sourceId)", search);
        Assert.Contains("!ReferenceEquals(_activeSearch, search)", search);
        Assert.Contains("hits.Take(requested)", search);
        Assert.Contains("DocumentSearchResultLimit.Describe(displayedCount, requested", search);
    }
}
