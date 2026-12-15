using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingFindingDiffViewportTests
{
    [Theory]
    [InlineData(1200, 460)]
    [InlineData(460, 299)]
    [InlineData(240, 156)]
    [InlineData(0, 460)]
    [InlineData(double.NaN, 460)]
    public void The_diff_dialog_uses_a_bounded_root_relative_height(double rootHeight, double expected)
    {
        Assert.Equal(expected, CodingFindingDiffViewport.HeightFor(rootHeight), precision: 4);
        Assert.True(CodingFindingDiffViewport.ControlsWeight > 0);
        Assert.True(CodingFindingDiffViewport.SnapshotWeight > CodingFindingDiffViewport.ControlsWeight);
    }

    [Theory]
    [InlineData("1", 0, 1)]
    [InlineData("4", 3, 2)]
    [InlineData("7", 6, 3)]
    [InlineData("2", -1, -1)]
    [InlineData("99", -1, -1)]
    [InlineData(" 4", -1, -1)]
    [InlineData("٤", -1, -1)]
    public void Direct_jump_uses_original_block_number_and_respects_filtered_snapshot(string number, int index, int position)
    {
        var block = CodingHunkReviewPlanner.LocateSnapshotBlockNumber([0, 3, 6], 8, number);
        if (index < 0) { Assert.Null(block); return; }
        Assert.Equal(new CodingHunkReviewPlanner.SnapshotBlock(index, position, 3), block);
    }

    [Fact]
    public void Direct_jump_rejects_corrupt_snapshot_index_even_after_a_match()
    {
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotBlockNumber([0, 3, 3], 8, "1"));
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotBlockNumber([0, 8], 8, "1"));
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotBlockNumber([-1, 0], 8, "1"));
    }

    [Fact]
    public void Read_only_review_wires_two_named_keyboard_scroll_regions_before_rendering_verified_hunks()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int method = view.IndexOf("private async Task ViewPublishedFindingFileDiffAsync", StringComparison.Ordinal);
        Assert.True(method >= 0);
        int start = view.IndexOf("var diffBlocks = new StackPanel", method, StringComparison.Ordinal);
        int end = view.IndexOf("var rows = new List", start, StringComparison.Ordinal);
        var layout = view[start..end];
        Assert.Contains("HeightFor(anchor.Size.Height)", layout);
        Assert.Contains("CodingFindingDiffViewport.ControlsWeight, GridUnitType.Star", layout);
        Assert.Contains("CodingFindingDiffViewport.SnapshotWeight, GridUnitType.Star", layout);
        Assert.Contains("reviewedContent.Children.Add(filterScroll)", layout);
        Assert.Contains("Grid.SetRow(diffScroll, 1)", layout);

        int split = layout.IndexOf("var diffScroll = new ScrollViewer", StringComparison.Ordinal);
        string filters = layout[..split];
        string snapshot = layout[split..];
        Assert.Contains("Content = text", filters);
        Assert.Contains("Content = diffBlocks", snapshot);
        foreach (var region in new[] { filters, snapshot })
        {
            Assert.Contains("VerticalScrollBarVisibility = ScrollBarVisibility.Auto", region);
            Assert.Contains("IsTabStop = true", region);
            Assert.Contains("AutomationProperties.SetName", region);
        }
        Assert.Contains("HorizontalScrollBarVisibility = ScrollBarVisibility.Auto", snapshot);
        Assert.Contains("finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint)", view[method..start]);
        Assert.Contains("Content = reviewedContent", view[end..]);
        int jumpStart = view.IndexOf("jumpToBlock.Click +=", end, StringComparison.Ordinal);
        Assert.True(jumpStart >= 0);
        string jump = view[jumpStart..view.IndexOf("locateLine.TextChanged", jumpStart, StringComparison.Ordinal)];
        Assert.Contains("!isCurrent() || oneBlock.IsChecked != true", jump);
        Assert.Contains("LocateSnapshotBlockNumber(matchingRows, rows.Count", jump);
        Assert.Contains("selectedBlock = found.OriginalIndex;", jump);
        Assert.DoesNotContain("await", jump);
    }
}
