using System.Reflection;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedExecutableBitDiffTests
{
    // Exact Git output from disposable tracked ordinary-file fixtures.
    private const string Added = """
diff --git a/tools/demo.sh b/tools/demo.sh
old mode 100644
new mode 100755
index 2c82e69..52754e4
--- a/tools/demo.sh
+++ b/tools/demo.sh
@@ -1,2 +1,2 @@
 #!/bin/sh
-echo before
+echo after
""" + "\n";
    private const string Removed = """
diff --git a/tools/demo.sh b/tools/demo.sh
old mode 100755
new mode 100644
index 52754e4..2c82e69
--- a/tools/demo.sh
+++ b/tools/demo.sh
@@ -1,2 +1,2 @@
 #!/bin/sh
-echo after
+echo before
""" + "\n";

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Text_and_executable_bit_enable_only_the_saved_read_only_projection(bool nowExecutable, bool multiFile)
    {
        string changed = nowExecutable ? Added : Removed;
        string other = CodingSavedDiffFileOverviewTests.Section("ordinary.cs", "@@ -10 +10 @@\n-previous\n+replacement\n");
        string exact = multiFile ? other + changed : changed;
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(exact));
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact));
        var overview = Assert.IsType<CodingHunkReviewPlanner.SavedDiffFileOverview>(snapshot.ReadFileOverview());
        int scope = multiFile ? 2 : 0;
        var mode = Assert.Single(overview.Files.Where(file => file.Label == "tools/demo.sh"));
        Assert.Equal((1, 1, 1), (mode.Hunks, mode.Additions, mode.Removals));
        Assert.Equal(nowExecutable, SavedExecutableAfterChange(mode));
        if (multiFile)
        {
            Assert.Null(SavedExecutableAfterChange(overview.Files[0]));
            Assert.Equal(1, snapshot.SearchChangedLines("replacement", fileScopeIndex: 1)!.Total);
        }
        var file = Assert.IsType<CodingHunkReviewPlanner.SavedFindingDiff>(snapshot.ReadFindingFile("tools/demo.sh", 2, 2));
        Assert.Equal(changed, file.ExactFileDiff);
        var page = Assert.IsType<CodingHunkReviewPlanner.SavedDiffHunkReviewPage>(
            snapshot.OpenContainingSourceHunk("2", scope, oldSide: false));
        var comparison = Assert.IsType<CodingHunkReviewPlanner.SavedDiffHunkComparison>(snapshot.CompareHunk(page, scope));
        string selected = nowExecutable ? "echo after" : "echo before";
        Assert.Contains(comparison.After, row => row.Line == 2 && row.EscapedSource == selected);
        Assert.Equal(1, snapshot.SearchChangedLines(selected, CodingHunkReviewPlanner.SavedDiffSearchSide.Added, scope)!.Total);
        Assert.Null(snapshot.SearchChangedLines("new mode", fileScopeIndex: scope)?.Results.FirstOrDefault());
    }

    [Theory]
    [InlineData("old mode 100644", "old mode 120000")]
    [InlineData("new mode 100755", "new mode 160000")]
    [InlineData("new mode 100755", "new mode 100644")]
    [InlineData("new mode 100755\n", "")]
    [InlineData("old mode 100644", "old mode 100644\nnew mode 100755")]
    [InlineData("old mode 100644\nnew mode 100755", "new mode 100755\nold mode 100644")]
    [InlineData("old mode 100644\nnew mode 100755", "old mode 100644\n\nnew mode 100755")]
    [InlineData("old mode 100644", "new file mode 100644\nold mode 100644")]
    [InlineData("2c82e69..52754e4", "0000000..52754e4")]
    [InlineData("2c82e69..52754e4", "2c82e69..0000000")]
    [InlineData("2c82e69..52754e4", "2c82e69..52754e4 100755")]
    [InlineData("+++ b/tools/demo.sh", "+++ b/tools/other.sh")]
    [InlineData("@@ -1,2 +1,2 @@", "@@ -1,3 +1,2 @@")]
    [InlineData("@@ -1,2 +1,2 @@\n #!/bin/sh\n-echo before\n+echo after\n", "")]
    [InlineData("-echo before\n+echo after", " echo before")]
    public void Incomplete_nonordinary_or_mismatched_mode_records_preserve_whole_diff_only(string original, string replacement)
    {
        string bad = Added.Replace(original, replacement, StringComparison.Ordinal);
        string previous = CodingSavedDiffFileOverviewTests.Section("ordinary.cs", "@@ -1 +1 @@\n-old\n+new\n");
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(bad));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(previous + bad));
    }

    private static bool? SavedExecutableAfterChange(CodingHunkReviewPlanner.SavedDiffFileChange file) =>
        typeof(CodingHunkReviewPlanner.SavedDiffFileChange)
            .GetProperty("SavedExecutableAfterChange", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(file) as bool?;
}
