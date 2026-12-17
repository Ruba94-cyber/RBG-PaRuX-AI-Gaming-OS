using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffFileNavigationTests
{
    private static string File(string path, string removed = "old", string added = "new", string eol = "\n") =>
        $"diff --git a/{path} b/{path}\nindex 1234567..8912345 100644\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n"
        + "-" + removed + eol + "+" + added + eol;

    [Fact]
    public void One_file_projection_retains_exact_original_receipt_records_and_full_view_recombines()
    {
        string first = File("one/config.cs", "\told  ", "new  ", "\r\n");
        string second = File("two/config.cs", "old", "diff --git a/pretend b/pretend")
            + CodingHunkReviewPlanner.NoFinalNewline + "\n";
        string exact = first + second;
        var files = Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.SavedDiffFile>>(
            CodingHunkReviewPlanner.ReadSavedDiffFiles(exact));
        Assert.Collection(files,
            file =>
            {
                Assert.Equal("one/config.cs", file.Path);
                Assert.Equal("one/config.cs", file.Label);
                Assert.Equal(0, file.Offset);
                Assert.Equal(first, exact.Substring(file.Offset, file.Length));
            },
            file =>
            {
                Assert.Equal("two/config.cs", file.Path);
                Assert.Equal(first.Length, file.Offset);
                Assert.Equal(second, exact.Substring(file.Offset, file.Length));
            });
        Assert.Equal(exact, string.Concat(files.Select(file => exact.Substring(file.Offset, file.Length))));
        Assert.Contains(@"\r\n", CodingHunkReviewPlanner.FormatSavedDiffWhitespace(first));
        Assert.Contains(CodingHunkReviewPlanner.NoFinalNewline,
            exact.Substring(files[1].Offset, files[1].Length));
    }

    [Theory]
    [InlineData("notes.cs", "notes.cs")]
    [InlineData("notes.cs", "NOTES.cs")]
    [InlineData("a/cs.cs", "a./cs.cs")]
    [InlineData("notes.cs", "docs/my notes.cs")]
    public void Repeated_alias_or_unsupported_paths_have_no_file_picker(string first, string second)
    {
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffFiles(File(first) + File(second)));
    }

    [Theory]
    [InlineData("diff --git a/b.cs b/b.cs\nBinary files a/b.cs and b/b.cs differ\n")]
    [InlineData("diff --git a/b.cs b/b.cs\nnew file mode 100644\n--- /dev/null\n+++ b/b.cs\n@@ -0,0 +1 @@\n+new\n")]
    [InlineData("diff --git a/b.cs b/b.cs\n--- a/other.cs\n+++ b/b.cs\n@@ -1 +1 @@\n-old\n+new\n")]
    [InlineData("diff --git a/b.cs b/b.cs\n--- a/b.cs\n+++ b/b.cs\n@@ -1 +1 @@\n-old\n+new")]
    [InlineData("diff --git a/b.cs b/b.cs\n--- a/b.cs\n+++ b/b.cs\n@@ -1 +1,2 @@\n-old\n+new\n")]
    public void Unsupported_or_malformed_tail_does_not_hide_records_behind_a_partial_picker(string tail)
    {
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffFiles(File("a.cs") + tail));
    }

    [Fact]
    public void Picker_requires_multiple_whole_files_within_the_existing_saved_diff_budgets()
    {
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffFiles(File("a.cs")));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffFiles("\n" + File("a.cs") + File("b.cs")));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffFiles(File("a.cs", new string('x', 12000)) + File("b.cs")));

        Assert.Equal(64, CodingHunkReviewPlanner.ReadSavedDiffFiles(
            string.Concat(Enumerable.Range(1, 64).Select(index => File($"file{index}.cs"))))?.Count);
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffFiles(
            string.Concat(Enumerable.Range(1, 65).Select(index => File($"file{index}.cs")))));
    }
}
