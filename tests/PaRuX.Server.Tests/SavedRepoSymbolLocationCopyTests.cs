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

    private static SavedRepoSymbolSearchResult Result(SavedRepoSymbol row) => new("scope", "indexed", [row], false);
}
