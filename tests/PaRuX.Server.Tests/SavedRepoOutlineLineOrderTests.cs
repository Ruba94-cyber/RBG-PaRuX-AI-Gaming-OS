using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoOutlineLineOrderTests
{
    private const string Key = "test-repo";
    private const string File = "src/Fixture.cs";

    [Fact]
    public void Orders_only_returned_declarations_preserving_rows_and_ties()
    {
        var response = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(Key), "indexed",
            [new("Abrupt", File, 18), new("Before", File, null), new("Class", File, 3), new("Ctor", File, 3),
             new("Distant", File, 119), new("Unknown", File, null)], false, File);

        var ordered = SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(response, response, Key, File);
        Assert.NotNull(ordered);
        Assert.Equal(new[] { "Class", "Ctor", "Abrupt", "Distant", "Before", "Unknown" },
            ordered.Select(row => row.Name));
        Assert.Same(response.Symbols[0], ordered[2]);
        Assert.Equal("Abrupt", response.Symbols[0].Name);
        Assert.False(response.Truncated);
        Assert.Equal(File + ":18", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(response, response, ordered[2]));
    }

    [Fact]
    public void Refuses_stale_filtered_foreign_or_unverified_results()
    {
        var exact = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(Key), "indexed",
            [new("Fixture", File, 3)], false, File);
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(exact with { }, exact, Key, File));
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(exact, exact, Key, "src/Other.cs"));
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(exact, exact, "other", File));
        var filtered = exact with { FileQuery = "Fixture" };
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(filtered, filtered, Key, File));
        var unverified = exact with { Symbols = [new("Fixture", "src/Other.cs", 3)] };
        Assert.Null(SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(unverified, unverified, Key, File));
    }

    [Fact]
    public void Truncated_outline_reorders_only_the_returned_subset()
    {
        var rows = Enumerable.Range(1, SavedRepoSymbolSearchPolicy.MaximumResults)
            .Select(index => new SavedRepoSymbol("Declaration" + index, File, 500 - index)).ToArray();
        var outline = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(Key), "indexed",
            rows, true, File);
        var ordered = SavedRepoSymbolSearchPolicy.OutlineInIndexedLineOrder(outline, outline, Key, File);
        Assert.NotNull(ordered);
        Assert.Equal(rows.Reverse(), ordered);
        Assert.True(outline.Truncated);
    }

    [Fact]
    public void WinUI_changes_only_the_current_outline_presentation()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.SavedRepoSymbols.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !System.IO.File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = System.IO.File.ReadAllText(Environment.GetEnvironmentVariable("SYMBOL_VIEW")
            ?? Path.Combine(root.FullName, relative));
        int start = view.IndexOf("orderOutline.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("void PublishResult(", start, StringComparison.Ordinal)];
        Assert.Contains("currentRead is not null", handler);
        Assert.Contains("OutlineInIndexedLineOrder(visibleResult, current, key, activeFile)", handler);
        Assert.Contains("PublishResult(current with { }", handler);
        Assert.DoesNotContain("ReadSavedAsync", handler);
        Assert.DoesNotContain("Clipboard", handler);
        Assert.Contains("This is only the returned subset.", view);
    }
}
