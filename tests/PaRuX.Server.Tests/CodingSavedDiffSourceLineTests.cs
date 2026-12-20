using System.Reflection;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffSourceLineTests
{
    private static string File(string path, string body) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n" + body;
    private const string Shift = "@@ -0,0 +1,2 @@\n+prefix one\n+prefix two\n@@ -10,3 +12,4 @@\n before\n-old\n+new one\n+new two\n after\n";

    [Theory]
    [InlineData(true, "11", "-old", 11, null)]
    [InlineData(false, "13", "+new one", null, 13)]
    [InlineData(false, "14", "+new two", null, 14)]
    [InlineData(true, "12", " after", 12, 15)]
    [InlineData(false, "12", " before", 10, 12)]
    public void Reads_the_exact_old_or_new_row_and_context_from_a_single_saved_file(
        bool old, string line, string text, int? before, int? after)
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("a.cs", Shift))!;
        var result = Locate(snapshot, line, 0, old);
        Assert.NotNull(result);
        var match = Assert.Single(result.Value.Context, row => row.IsMatch);
        Assert.Equal(text, match.EscapedRecord);
        Assert.Equal(before, match.OldLine);
        Assert.Equal(after, match.NewLine);
        Assert.InRange(result.Value.Context.Count, 3, 5);
    }

    [Fact]
    public void Multi_file_coordinate_requires_one_explicit_saved_path()
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(
            File("one.cs", Shift)
            + "diff --git a/folder/My file.cs b/folder/My file.cs\n"
            + "--- a/folder/My file.cs\t\n+++ b/folder/My file.cs\t\n"
            + Shift.Replace("+new one", "+other", StringComparison.Ordinal))!;
        Assert.Null(Locate(snapshot, "13", 0, false));
        Assert.Null(Locate(snapshot, "13", -1, false));
        Assert.Null(Locate(snapshot, "13", 3, false));
        Assert.Equal("+new one", Assert.Single(Locate(snapshot, "13", 1, false)!.Value.Context, row => row.IsMatch).EscapedRecord);
        Assert.Equal("+other", Assert.Single(Locate(snapshot, "13", 2, false)!.Value.Context, row => row.IsMatch).EscapedRecord);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData(" 12")]
    [InlineData("12.0")]
    [InlineData("9999999999")]
    [InlineData("١٢")]
    [InlineData("16")]
    public void Refuses_invalid_or_unrecorded_coordinates(string line)
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("a.cs", Shift))!;
        Assert.Null(Locate(snapshot, line, 0, false));
    }

    [Fact]
    public void Overlapping_hunks_are_not_admitted_as_a_saved_navigation_snapshot()
    {
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("a.cs",
            "@@ -5 +5 @@\n-old\n+one\n@@ -8 +5 @@\n-other\n+two\n")));
    }

    [Fact]
    public void An_insertion_anchor_is_not_an_old_line_and_eof_marker_is_not_another_line()
    {
        const string add = "diff --git a/new.cs b/new.cs\nnew file mode 100644\nindex 0000000..1ab2cd3\n--- /dev/null\n+++ b/new.cs\n@@ -0,0 +1 @@\n+new\n\\ No newline at end of file\n";
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(add)!;
        Assert.NotNull(snapshot);
        Assert.Null(Locate(snapshot, "1", 0, true));
        Assert.Null(Locate(snapshot, "2", 0, false));
        var match = Assert.Single(Locate(snapshot, "1", 0, false)!.Value.Context);
        Assert.True(match.HasNoFinalNewline);
        Assert.Null(match.OldLine);
        Assert.Equal(1, match.NewLine);
    }

    // Invoke the public workflow's snapshot method without forcing the base
    // comparison to fail compilation solely because that method is missing.
    private static (string FileLabel, IReadOnlyList<CodingHunkReviewPlanner.SavedDiffContextLine> Context)? Locate(
        CodingHunkReviewPlanner.SavedDiffSnapshot snapshot, string line, int index, bool old) =>
        typeof(CodingHunkReviewPlanner.SavedDiffSnapshot)
            .GetMethod("LocateSourceLine", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.Invoke(snapshot, [line, index, old])
            as ValueTuple<string, IReadOnlyList<CodingHunkReviewPlanner.SavedDiffContextLine>>?;
}
