using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedRepoFileOutlineReturnTests
{
    private const string Key = "repository";
    private const string Path = "src/Example.cs";

    [Fact]
    public void SameOutlineRestoresWithFreshDisplayIdentityAndNoLiveLocationClaim()
    {
        var outline = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(Key), "indexed",
            [new("Example", Path, 12), new("Other", Path, null)], false, Path);
        var restored = Restore(outline, Key, Path);
        Assert.NotNull(restored);
        Assert.NotSame(outline, restored);
        Assert.Same(outline.Symbols, restored.Symbols);
        Assert.Null(SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(restored, outline, outline.Symbols[0]));
        Assert.Equal(Path + ":12", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(restored, restored, restored.Symbols[0]));
    }

    [Fact]
    public void EmptyVerifiedOutlineCanReturnWithoutStartingAnIndex()
    {
        var outline = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(Key), "indexed", [], false, Path);
        Assert.NotNull(Restore(outline, Key, Path));
    }

    [Theory]
    [InlineData("repository", "src/example.cs", "indexed", "src/Example.cs", null)]
    [InlineData("foreign", Path, "indexed", Path, null)]
    [InlineData(Key, Path, "not_indexed", Path, null)]
    [InlineData(Key, Path, "unavailable", Path, null)]
    [InlineData(Key, Path, "indexed", null, null)]
    [InlineData(Key, Path, "indexed", Path, "Example")]
    [InlineData(Key, Path, "indexed", "src/Other.cs", null)]
    [InlineData(Key, "../Example.cs", "indexed", "../Example.cs", null)]
    public void OtherScopesAndEvidenceDoNotBecomeAnOutline(string key, string path, string status, string? scope, string? query)
    {
        var candidate = new SavedRepoSymbolSearchResult(SavedRepoSymbolSearchPolicy.ScopeTag(Key), status, [], false, scope)
            { FileQuery = query };
        Assert.Null(Restore(candidate, key, path));
    }

    [Fact]
    public void ReturnIsLocalBoundToOriginalSelectionAndWithdrawnWhenOutlineIsRetired()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(System.IO.Path.Combine(directory, "PaRuX.sln")))
            directory = Directory.GetParent(directory)?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        string view = File.ReadAllText(System.IO.Path.Combine(directory, "src", "PaRuX.App", "Views", "ChatView.SavedRepoSymbols.cs"));
        int begin = view.IndexOf("backToOutline.Click +=", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string callback = view[begin..view.IndexOf("async Task ReadSavedAsync(", begin, StringComparison.Ordinal)];
        Assert.Contains("!IsCurrent()", callback);
        Assert.Contains("currentRead is not null", callback);
        Assert.Contains("prior.SelectedFile != path", callback);
        Assert.Contains("!= prior.Query", callback);
        Assert.Contains("RestoreFileOutline(previousOutline, key, path)", callback);
        Assert.Contains("PublishResult(restored, path)", callback);
        Assert.DoesNotContain("ReadSavedAsync", callback);
        Assert.DoesNotContain("Clipboard", callback);
        Assert.Contains("previousOutline = null;", view[view.IndexOf("void RetireFileSearch()", StringComparison.Ordinal)..]);
        Assert.Contains("else if (filterFile) RetireFileSearch();", view);
    }

    private static SavedRepoSymbolSearchResult? Restore(SavedRepoSymbolSearchResult captured, string key, string path)
    {
        var restore = typeof(SavedRepoSymbolSearchPolicy).GetMethod("RestoreFileOutline");
        return restore?.Invoke(null, [captured, key, path]) as SavedRepoSymbolSearchResult;
    }
}
