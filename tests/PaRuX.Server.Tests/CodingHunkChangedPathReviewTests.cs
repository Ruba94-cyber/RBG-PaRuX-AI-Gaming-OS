using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingHunkChangedPathReviewTests
{
    [Fact]
    public void Full_file_only_count_does_not_count_an_eligible_path_twice_or_expose_omitted_names()
    {
        var listed = Assert.IsType<CodingHunkReviewDiffReader.ChangedPathReview>(
            CodingHunkReviewDiffReader.InspectPathList("src/Parser.cs\0My Project/notes.cs\0docs/review notes.md\0tests/ParserTests.cs\0"));
        Assert.Equal(2, listed.FullFileOnlyCount);
        Assert.Equal(new[] { "src/Parser.cs", "tests/ParserTests.cs" }, listed.Paths);
        var onlyFull = Assert.IsType<CodingHunkReviewDiffReader.ChangedPathReview>(
            CodingHunkReviewDiffReader.InspectPathList("My Project/notes.cs\0"));
        Assert.Equal(1, onlyFull.FullFileOnlyCount);
        Assert.Empty(onlyFull.Paths);
        Assert.Equal(0, CodingHunkReviewDiffReader.InspectPathList("")!.FullFileOnlyCount);
        Assert.Null(CodingHunkReviewDiffReader.InspectPathList("src/Parser.cs\0My Project/notes.cs\0../other.cs\0"));
    }

    [Fact]
    public void Selective_picker_describes_its_partial_view_without_narrowing_task_authority()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        int before = view.IndexOf("string? initialFingerprint = await FingerprintReviewedTaskDiffAsync(", StringComparison.Ordinal);
        int listing = view.IndexOf(".InspectChangedPathsAsync(worktree, CancellationToken.None)", StringComparison.Ordinal);
        int after = view.IndexOf("string? newFingerprint = await FingerprintReviewedTaskDiffAsync(", StringComparison.Ordinal);
        Assert.True(before >= 0 && before < listing && listing < after);
        Assert.Contains("IReadOnlyList<string> changed = changedReview.Paths;", view);
        Assert.Contains("tracked files are not offered here ({changedReview.FullFileOnlyCount})", view);
        Assert.Contains("Use full-file review for names with spaces.", view);
        Assert.Contains("CodingSelectiveHunkAdmissionPolicy.Allows(", view);
    }
}
