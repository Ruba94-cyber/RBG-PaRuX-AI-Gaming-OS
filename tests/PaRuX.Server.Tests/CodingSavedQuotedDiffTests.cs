using PaRuX.Services;
using Xunit;
using static PaRuX.Services.CodingHunkReviewPlanner;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedQuotedDiffTests
{
    private const string Encoded = @"src/\303\234berblick.cs";
    private const string Decoded = "src/Überblick.cs";
    private const string Label = @"src/\u00DCberblick.cs";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Native_saved_navigation_keeps_exact_quoted_records_and_review_coordinates(bool quoteFirst)
    {
        string unicode = Quoted(Encoded, removed: "old special", added: "new special", eol: "\r\n");
        string ordinary = Unquoted("docs/Notes file.cs", spaced: true);
        string exact = quoteFirst ? unicode + ordinary : ordinary + unicode;
        var snapshot = Assert.IsType<SavedDiffSnapshot>(ReadSavedDiffSnapshot(exact));
        var files = Assert.IsAssignableFrom<IReadOnlyList<SavedDiffFile>>(snapshot.NavigationFiles);
        Assert.Equal(2, files.Count);
        int pickerIndex = quoteFirst ? 1 : 2;
        var chosen = files[pickerIndex - 1];
        Assert.Equal(Decoded, chosen.Path);
        Assert.Equal(Label, chosen.Label);
        Assert.Equal(quoteFirst ? 0 : ordinary.Length, chosen.Offset);
        Assert.Equal(unicode, exact.Substring(chosen.Offset, chosen.Length));
        Assert.Equal(exact, string.Concat(files.Select(file => exact.Substring(file.Offset, file.Length))));
        var match = Assert.Single(snapshot.SearchChangedLines("special", fileScopeIndex: pickerIndex)!.Results.Where(row => row.IsAddition));
        Assert.Equal(Label, match.FileLabel);
        Assert.Equal(1, match.Line);
        Assert.Null(snapshot.LocateSourceLine("1", 0, oldSide: false));
        Assert.Equal(Label, snapshot.LocateSourceLine("1", pickerIndex, oldSide: true)?.FileLabel);
        var hunk = Assert.IsType<SavedDiffHunkReviewPage>(snapshot.BeginHunkReview(pickerIndex));
        Assert.Null(snapshot.CompareHunk(hunk, 3 - pickerIndex));
        Assert.NotNull(snapshot.CompareHunk(hunk, pickerIndex));
        Assert.Null(snapshot.ReadFindingFile(@"src/\303\234berblick.cs", 1, 1));
        Assert.Throws<FormatException>(() => Parse(unicode)); // Not a selective Apply format.
    }

    [Fact]
    public void Quoted_spaces_require_the_exact_git_tab_and_lifecycle_absence_stays_read_only()
    {
        string spaced = Quoted(@"src/\303\234ber blick.cs");
        Assert.NotNull(ReadSavedDiffSnapshot(spaced));
        Assert.Null(ReadSavedDiffSnapshot(spaced.Replace("\"\t\n", "\"\n", StringComparison.Ordinal)));
        string added = $"diff --git \"a/{Encoded}\" \"b/{Encoded}\"\nnew file mode 100644\nindex 0000000..8912345\n"
            + $"--- /dev/null\n+++ \"b/{Encoded}\"\n@@ -0,0 +1 @@\n+only on the new side\n";
        var snapshot = Assert.IsType<SavedDiffSnapshot>(ReadSavedDiffSnapshot(added));
        Assert.Null(snapshot.LocateSourceLine("1", 0, oldSide: true));
        Assert.Equal(Label, snapshot.LocateSourceLine("1", 0, oldSide: false)?.FileLabel);
        Assert.Throws<FormatException>(() => Parse(added));
    }

    [Theory]
    [InlineData(@"src/\303\234berblick.cs", @"src/\303\234berblick.cs", "duplicate-quoted")]
    [InlineData(@"src/\303\234berblick.cs", "src/ÜBERBLICK.cs", "quoted-unquoted-case")]
    [InlineData(@"src/\303\234berblick.cs", "src/U\u0308berblick.cs", "noncanonical-unquoted")]
    [InlineData(@"src/\357\274\241.cs", "src/A.cs", "compatibility-alias")]
    [InlineData(@"src/\303\234berblick.cs", @"src/\303\274berblick.cs", "quoted-case-alias")]
    public void Alternate_spellings_cannot_create_a_partial_browser(string first, string other, string scenario)
    {
        string trailing = scenario is "duplicate-quoted" or "quoted-case-alias" ? Quoted(other) : Unquoted(other);
        Assert.Null(ReadSavedDiffSnapshot(Quoted(first) + trailing));
        Assert.Null(ReadSavedDiffSnapshot(trailing + Quoted(first)));
    }

    [Theory]
    [InlineData(@"src/\056\056/\303\234berblick.cs")]
    [InlineData(@"src/../\303\234berblick.cs")]
    [InlineData(@"src/\303\050broken.cs")]
    [InlineData(@"src/\300\257overlong.cs")]
    [InlineData(@"src/\355\240\200surrogate.cs")]
    [InlineData(@"src/\377invalid.cs")]
    [InlineData(@"src/\303incomplete.cs")]
    [InlineData(@"src/\303\234\ncontrol.cs")]
    [InlineData(@"src/\303\234\134separator.cs")]
    [InlineData(@"src/\303\234\042quote.cs")]
    [InlineData(@"src/\303\234\000nul.cs")]
    [InlineData(@"src/\342\200\256bidi.cs")]
    [InlineData(@"src/U\314\210berblick.cs")]
    [InlineData(@"CON/\303\234berblick.cs")]
    [InlineData(@"src/\357\274\243\357\274\257\357\274\256.cs")]
    [InlineData(@"src/.git/\303\234berblick.cs")]
    [InlineData(@"src/\303\234berblick.cs.")]
    [InlineData(@"src/\303\234berblick.cs ")]
    [InlineData("src/ordinary.cs")]
    [InlineData("src/Übersichtlich.cs")]
    public void Malformed_or_unsafe_quote_bytes_fall_back_to_the_unfiltered_snapshot(string path)
    {
        Assert.Null(ReadSavedDiffSnapshot(Unquoted("ordinary.cs") + Quoted(path)));
    }

    [Theory]
    [InlineData("header-sides")]
    [InlineData("marker-side")]
    [InlineData("marker-alias")]
    [InlineData("extra-tab")]
    [InlineData("truncated")]
    public void Exact_raw_headers_and_markers_are_required_for_every_file(string scenario)
    {
        string exact = Quoted(Encoded);
        exact = scenario switch
        {
            "header-sides" => exact.Replace($"diff --git \"a/{Encoded}\" \"b/{Encoded}\"", $"diff --git \"a/{Encoded}\" \"b/src/\u00DCberblick.cs\"", StringComparison.Ordinal),
            "marker-side" => exact.Replace($"+++ \"b/{Encoded}\"", $"+++ \"b/{Encoded}.cs\"", StringComparison.Ordinal),
            "marker-alias" => exact.Replace($"--- \"a/{Encoded}\"", "--- a/" + Decoded, StringComparison.Ordinal),
            "extra-tab" => exact.Replace($"+++ \"b/{Encoded}\"", $"+++ \"b/{Encoded}\"\t", StringComparison.Ordinal),
            _ => exact[..^1]
        };
        Assert.Null(ReadSavedDiffSnapshot(Unquoted("ordinary.cs") + exact));
    }

    private static string Quoted(string path, string removed = "old", string added = "new", string eol = "\n")
    {
        string delimiter = path.Contains(' ') ? "\t" : string.Empty;
        return $"diff --git \"a/{path}\" \"b/{path}\"\nindex 1234567..8912345 100644\n"
            + $"--- \"a/{path}\"{delimiter}\n+++ \"b/{path}\"{delimiter}\n@@ -1 +1 @@\n-{removed}{eol}+{added}{eol}";
    }

    private static string Unquoted(string path, bool spaced = false)
    {
        string delimiter = spaced ? "\t" : string.Empty;
        return $"diff --git a/{path} b/{path}\nindex 1234567..8912345 100644\n"
            + $"--- a/{path}{delimiter}\n+++ b/{path}{delimiter}\n@@ -1 +1 @@\n-old\n+new\n";
    }
}
