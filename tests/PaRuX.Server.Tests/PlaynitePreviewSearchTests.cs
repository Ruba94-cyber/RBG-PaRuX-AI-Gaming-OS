using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlaynitePreviewSearchTests
{
    private static readonly PlayniteGamePreviewDto[] Rows =
    [
        new("a", "Moon Temple", "Windows", "program", true, "", false, 0, false),
        new("b", "Oasis", "Super Moon", "emulator", true, "", false, 0, false),
        new("c", "Road", "Windows", "store", false, "Moon", false, 0, false),
    ];

    [Fact]
    public void Literal_title_and_platform_search_preserve_both_kinds_and_review_order()
    {
        Assert.Equal(new[] { "a", "b" }, PlaynitePreviewSearch.Filter(Rows, " mOoN ").Select(row => row.Id));
        Assert.Equal(new[] { "a", "c" }, PlaynitePreviewSearch.Filter(Rows, "Windows").Select(row => row.Id));
        Assert.Equal(new[] { "a", "b", "c" }, Rows.Select(row => row.Id));
    }

    [Fact]
    public void Empty_query_restores_exact_review_and_invalid_query_never_exposes_unfiltered_rows()
    {
        Assert.Same(Rows, PlaynitePreviewSearch.Filter(Rows, "   "));
        Assert.False(PlaynitePreviewSearch.IsActive(""));
        foreach (string query in new[] { "missing", "Moon\nTemple", new('a', 129) })
        {
            Assert.True(PlaynitePreviewSearch.IsActive(query));
            Assert.Empty(PlaynitePreviewSearch.Filter(Rows, query));
        }
    }

    [Fact]
    public void Search_reaches_the_last_row_beyond_the_first_preview_page()
    {
        var review = Enumerable.Range(0, PlayniteReviewedLibraryPreview.MaximumGames)
            .Select(i => Rows[0] with { Name = $"Fixture game {i}" }).ToArray();
        Assert.Same(review[^1], Assert.Single(PlaynitePreviewSearch.Filter(review, "game 9999")));
    }

    [Fact]
    public void Canonically_equivalent_localized_titles_and_platforms_are_found_without_stripping_accents()
    {
        var review = new[]
        {
            Rows[0] with { Name = "Cafe\u0301 Racer" },
            Rows[1] with { Platform = "Coleccio\u0301n" },
            Rows[2] with { Name = "Cafe Racer" },
        };
        Assert.Same(review[0], Assert.Single(PlaynitePreviewSearch.Filter(review, "CAFÉ")));
        Assert.Same(review[1], Assert.Single(PlaynitePreviewSearch.Filter(review, "Colección")));
        Assert.Same(review[2], Assert.Single(PlaynitePreviewSearch.Filter(review, "Cafe")));
        Assert.Empty(PlaynitePreviewSearch.Filter(review, "\ud800"));
    }

    [Fact]
    public void The_bound_batch_is_not_offered_or_sent_on_a_filtered_view()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteImportPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int searchStart = view.IndexOf("private void ApplySearch()", StringComparison.Ordinal);
        int pageStart = view.IndexOf("private void RenderPage()", StringComparison.Ordinal);
        Assert.True(searchStart >= 0 && pageStart > searchStart);
        string search = view[searchStart..pageStart];
        Assert.Contains("PlaynitePreviewSearch.Filter(_previewRows, _search.Text)", search);
        Assert.Contains("_page = 0;", search);
        Assert.Contains("_reviewedReceipt is not null && !PlaynitePreviewSearch.IsActive(_search.Text)", search);
        Assert.DoesNotContain("_reviewedReceipt =", search);
        string import = view[view.IndexOf("private async Task ImportAsync()", StringComparison.Ordinal)..];
        int guard = import.IndexOf("PlaynitePreviewSearch.IsActive(_search.Text)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < import.IndexOf("ImportReviewedPlayniteLibraryAsync(receipt)", StringComparison.Ordinal));
    }
}
