using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoSymbolLocationCopyTests
{
    [Fact]
    public void Copies_exact_relative_path_and_positive_saved_line_only()
    {
        var row = new SavedRepoSymbol("Prüfen", "src/file name.cs", 27);
        var visible = Result(row);
        Assert.Equal("src/file name.cs:27", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Fact]
    public void Cleared_replaced_or_foreign_rows_cannot_supply_a_copy()
    {
        var row = new SavedRepoSymbol("Prüfen", "src/a.cs", 4);
        var visible = Result(row);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(null, visible, row));
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(Result(row), visible, row));
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row with { }));
        var wrongOutline = visible with { FileScope = "src/b.cs" };
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(wrongOutline, wrongOutline, row));
        var exactOutline = visible with { FileScope = "src/a.cs" };
        Assert.Equal("src/a.cs:4", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(exactOutline, exactOutline, row));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(SavedRepoSymbolSearchPolicy.MaximumIndexedLine + 1)]
    public void Unknown_or_invalid_saved_line_is_not_formatted(int? line)
    {
        var row = new SavedRepoSymbol("Sample", "src/a.cs", line);
        var visible = Result(row);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Theory]
    [InlineData("/rooted.cs")]
    [InlineData("src/../file.cs")]
    [InlineData("src\\file.cs")]
    [InlineData("src/file.cs:123")]
    [InlineData("src/a\u2028b.cs")]
    public void Ambiguous_or_unsafe_paths_are_not_formatted(string path)
    {
        var row = new SavedRepoSymbol("Sample", path, 4);
        var visible = Result(row);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    [Theory]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void Unicode_line_breaks_are_not_admitted_as_saved_query_name_or_file_text(string separator)
    {
        const string key = "fixture";
        string scope = SavedRepoSymbolSearchPolicy.ScopeTag(key);
        string name = "Sample" + separator + "Other";
        string path = "src/first" + separator + "second.cs";
        Assert.Null(SavedRepoSymbolSearchPolicy.NormalizeQuery(name));
        Assert.False(SavedRepoSymbolSearchPolicy.IsSafeName(name));
        Assert.False(SavedRepoSymbolSearchPolicy.IsExactFileOutline(string.Empty, path));
        var ambiguousName = new SavedRepoSymbolSearchResult(scope, "indexed", [new(name, "src/a.cs", 1)], false);
        var ambiguousPath = new SavedRepoSymbolSearchResult(scope, "indexed", [new("Sample", path, 1)], false);
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(ambiguousName, key, "Sample"));
        Assert.False(SavedRepoSymbolSearchPolicy.ConfirmsResult(ambiguousPath, key, "Sample"));
    }

    [Fact]
    public void Non_ascii_single_line_symbols_still_confirm_without_normalization()
    {
        const string name = "Prüfen Résumé";
        const string path = "utf8/漢字.cs";
        const string key = "fixture";
        var row = new SavedRepoSymbol(name, path, 7);
        var visible = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(key),
            "indexed", [row], false, path);
        Assert.Equal(name, SavedRepoSymbolSearchPolicy.NormalizeQuery(name));
        Assert.True(SavedRepoSymbolSearchPolicy.ConfirmsResult(visible, key, string.Empty, path));
        Assert.Equal(path + ":7", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(visible, visible, row));
    }

    private static SavedRepoSymbolSearchResult Result(SavedRepoSymbol row) => new("scope", "indexed", [row], false);
}
