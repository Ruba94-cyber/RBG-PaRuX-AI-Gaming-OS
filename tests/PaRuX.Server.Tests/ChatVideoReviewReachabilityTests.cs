using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoReviewReachabilityTests
{
    [Fact]
    public void Long_review_toolbar_uses_one_column_at_narrow_or_unknown_width()
    {
        double[] enlargedLocalizedWidths = [96, 88, 186];
        Assert.False(WorkflowActionLayout.FitsOneRow(385, enlargedLocalizedWidths));
        Assert.True(WorkflowActionLayout.FitsOneRow(386, enlargedLocalizedWidths));
        Assert.False(WorkflowActionLayout.FitsOneRow(double.PositiveInfinity, enlargedLocalizedWidths));
    }

    [Fact]
    public void Start_and_end_group_requires_the_combined_natural_input_widths()
    {
        double[] markGroupWidths = [145, 179];
        Assert.False(WorkflowActionLayout.FitsOneRow(331, markGroupWidths));
        Assert.True(WorkflowActionLayout.FitsOneRow(332, markGroupWidths));
    }

    [Fact]
    public void Preview_only_video_can_seek_a_typed_frame_without_unlocking_save()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string opening = view.Split("player.MediaOpened +=")[1].Split("player.MediaFailed +=")[0];
        Assert.Contains("frameField.IsEnabled = supported;", opening);
        string seek = view.Split("void RefreshSeekButtons()")[1].Split("void SeekToPosition(")[0];
        Assert.Contains("previewFrame.IsEnabled = canSeek && frameField.IsEnabled", seek);
        Assert.Contains("ResolveFramePreviewPosition(duration, frameField.Text).HasValue", seek);
        string save = view.Split("void RefreshFrameButton()")[1].Split("void Mark(")[0];
        Assert.Contains("dialog.IsSecondaryButtonEnabled = canExportSource && frameField.IsEnabled", save);
        string submit = view.Split("dialog.SecondaryButtonClick +=")[1].Split("ContentDialogResult choice;")[0];
        Assert.Contains("!canExportSource", submit);
        Assert.Contains("canExportSource && choice == ContentDialogResult.Secondary", view);
    }

    [Fact]
    public void Narrow_video_layout_keeps_exact_controls_handlers_and_order_inside_vertical_scroll()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string panel = view.Split("private sealed class AdaptiveVideoReviewPanel")[1]
            .Split("private static (StackPanel Panel, Action Refresh, Action Clear) CreateKeptVideoMarks")[0];
        Assert.Contains("WorkflowActionLayout.FitsOneRow(availableSize.Width, naturalWidths)", panel);
        Assert.Contains("child.Measure(new Size(availableSize.Width", panel);
        Assert.DoesNotContain("Children.Add", panel);
        Assert.DoesNotContain("Children.Clear", panel);
        Assert.DoesNotContain(".Focus(", panel);
        Assert.DoesNotContain("RasterizationScale", panel);
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", view);
        Assert.Contains("VerticalScrollBarVisibility = ScrollBarVisibility.Auto", view);
        Assert.Contains("new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }", view);
        Assert.Contains("AutomationProperties.SetName(button, label)", view);
        Assert.Contains("toolbar.Children.Add(first); toolbar.Children.Add(last); toolbar.Children.Add(play);", view);
        Assert.Contains("startColumn.Children.Add(startField);", view);
        Assert.Contains("startColumn.Children.Add(seekStart);", view);
        Assert.Contains("endColumn.Children.Add(endField);", view);
        Assert.Contains("endColumn.Children.Add(seekEnd);", view);
        int startGroup = view.IndexOf("marks.Children.Add(startColumn);", StringComparison.Ordinal);
        int endGroup = view.IndexOf("marks.Children.Add(endColumn);", StringComparison.Ordinal);
        Assert.True(startGroup >= 0 && endGroup > startGroup);
        foreach (string button in new[] { "first", "last", "play", "seekStart", "seekEnd" })
            Assert.Contains(button + ".Click +=", view);
    }
}
