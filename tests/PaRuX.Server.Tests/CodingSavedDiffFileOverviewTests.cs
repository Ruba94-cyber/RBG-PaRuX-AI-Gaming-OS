using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffFileOverviewTests
{
    internal static string Section(string path, string hunks)
    {
        string delimiter = path.Contains(' ') ? "\t" : string.Empty;
        return $"diff --git a/{path} b/{path}\nindex 1234567..8912345 100644\n--- a/{path}{delimiter}\n+++ b/{path}{delimiter}\n{hunks}";
    }

    [Fact]
    public void Complete_multi_file_summary_reports_exact_saved_rows_in_picker_order()
    {
        string diff = Section("dir/with space.cs", "@@ -1,3 +1,4 @@\n keep\n-old\n+one\n+two\n untouched\n"
            + "@@ -10 +11 @@\n-last\n+different\n\\ No newline at end of file\n")
            + Section("other/path.cs", "@@ -3,2 +3 @@\n-gone\n other\n");
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff));
        var overview = Assert.IsType<CodingHunkReviewPlanner.SavedDiffFileOverview>(snapshot.ReadFileOverview());
        Assert.Equal(3, overview.Hunks);
        Assert.Equal(3, overview.Additions);
        Assert.Equal(3, overview.Removals);
        Assert.NotNull(snapshot.NavigationFiles);
        Assert.Equal(snapshot.NavigationFiles.Select(file => file.Label), overview.Files.Select(file => file.Label));
        Assert.Equal(new CodingHunkReviewPlanner.SavedDiffFileChange("dir/with space.cs", 2, 3, 2), overview.Files[0]);
        Assert.Equal(new CodingHunkReviewPlanner.SavedDiffFileChange("other/path.cs", 1, 0, 1), overview.Files[1]);
    }

    [Fact]
    public void Lifecycle_text_addition_and_deletion_report_only_present_lines()
    {
        const string add = "diff --git a/new.cs b/new.cs\nnew file mode 100644\nindex 0000000..1111111\n--- /dev/null\n+++ b/new.cs\n@@ -0,0 +1,2 @@\n+first\n+second\n";
        const string delete = "diff --git a/old.cs b/old.cs\ndeleted file mode 100644\nindex 1111111..0000000\n--- a/old.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-old\n";
        var overview = Assert.IsType<CodingHunkReviewPlanner.SavedDiffFileOverview>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(add + delete)?.ReadFileOverview());
        Assert.Equal(2, overview.Additions);
        Assert.Equal(1, overview.Removals);
        Assert.Equal(2, overview.Files.Count);
    }

    [Fact]
    public void Overview_is_inside_the_exact_read_only_saved_dialog_and_only_changes_its_picker()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int admission = view.IndexOf("CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(fresh, taskId)", StringComparison.Ordinal);
        int snapshot = view.IndexOf("CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)", admission, StringComparison.Ordinal);
        int overview = view.IndexOf("BuildSavedDiffFileOverview(snapshot, fileScope, OwnsReview, RetireReview)", snapshot, StringComparison.Ordinal);
        int oath = view.IndexOf("if (OwnsReview()) await dialog.ShowAsync();", overview, StringComparison.Ordinal);
        Assert.True(admission >= 0 && snapshot > admission && overview > snapshot && oath > overview);
        int helper = view.IndexOf("private static Expander BuildSavedDiffFileOverview", StringComparison.Ordinal);
        int afterHelper = view.IndexOf("private static string FormatSavedHunkSide", helper, StringComparison.Ordinal);
        string block = view[helper..afterHelper];
        Assert.Contains("snapshot.ReadFileOverview()", block);
        Assert.Contains("fileScope.SelectedIndex = index + 1;", block);
        Assert.Contains("!Owns()) return;", block);
        Assert.DoesNotContain("ApplyAsync", block);
        Assert.DoesNotContain("ReadReviewedDispatchTaskAsync", block);
        Assert.DoesNotContain("File.Read", block);
    }

    [Theory]
    [InlineData("@@ -2,2 +2 @@\n-one\n+two\n")]
    [InlineData("@@ -4 +4 @@bad suffix\n-one\n+two\n")]
    [InlineData("@@ -2 +2 @@\n-one\n+two\n@@ -2 +4 @@\n-again\n+again\n")]
    [InlineData("@@ -1 +1 @@\n-one\n+two\n\\ No newline at end of file\n@@ -5 +5 @@\n-again\n+again\n")]
    public void Unaccounted_overlap_or_noncanonical_record_refuses_all_totals(string badHunks)
    {
        string diff = Section("first.cs", "@@ -1 +1 @@\n-old\n+new\n") + Section("later.cs", badHunks);
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)?.ReadFileOverview());
    }

    [Fact]
    public void Binary_case_aliased_or_over_budget_snapshot_is_not_counted()
    {
        string good = Section("first.cs", "@@ -1 +1 @@\n-old\n+new\n");
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(good
            + "diff --git a/pic.jpg b/pic.jpg\nBinary files a/pic.jpg and b/pic.jpg differ\n")?.ReadFileOverview());
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(good
            + Section("FIRST.cs", "@@ -3 +3 @@\n-old\n+new\n"))?.ReadFileOverview());
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(good
            + Section("large.cs", "@@ -1 +1 @@\n-" + new string('x', 12_000) + "\n+new\n"))?.ReadFileOverview());
        const int cap = 64;
        var sections = Enumerable.Range(0, cap).Select(i => Section($"f{i}.cs", "@@ -1 +1 @@\n-a\n+b\n"));
        Assert.Equal(cap, CodingHunkReviewPlanner.ReadSavedDiffSnapshot(string.Concat(sections))?.ReadFileOverview()?.Files.Count);
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(string.Concat(sections) + good)?.ReadFileOverview());
    }
}
