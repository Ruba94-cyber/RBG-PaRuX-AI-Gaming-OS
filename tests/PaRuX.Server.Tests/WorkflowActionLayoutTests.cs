using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowActionLayoutTests
{
    [Theory]
    [InlineData(325.99, 79, 92, 139, false)]
    [InlineData(326, 79, 92, 139, true)]
    [InlineData(430, 94, 105, 179, true)]
    [InlineData(430, 137, 139, 204, false)]
    [InlineData(240, 110, 120, 244, false)]
    [InlineData(0, 110, 120, 180, false)]
    [InlineData(double.NaN, 110, 120, 180, false)]
    [InlineData(double.PositiveInfinity, 110, 120, 180, false)]
    [InlineData(430, 94, -1, 179, false)]
    [InlineData(430, 94, double.NaN, 179, false)]
    public void A_single_row_requires_space_for_all_measured_DIPs_and_both_gaps(
        double available, double first, double second, double last, bool row)
    {
        Assert.Equal(row, WorkflowActionLayout.FitsOneRow(available, new[] { first, second, last }));
    }

    [Fact]
    public void Family_actions_keep_order_handlers_and_existing_native_children_during_layout()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        const string start = "private Border BuildFamilyCard(";
        const string end = "private UIElement BuildVersionRow(";
        string family = view[view.IndexOf(start, StringComparison.Ordinal)..view.IndexOf(end, StringComparison.Ordinal)];
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", view);
        int run = family.IndexOf("actions.Children.Add(run);", StringComparison.Ordinal);
        int revise = family.IndexOf("actions.Children.Add(revise);", StringComparison.Ordinal);
        int delete = family.IndexOf("actions.Children.Add(delete);", StringComparison.Ordinal);
        Assert.True(run >= 0 && revise > run && delete > revise);
        Assert.Contains("Workflows_RunCurrent_Button", family);
        Assert.Contains("Workflows_Revise_Button", family);
        Assert.Contains("Workflows_DeleteLeaf_Button", family);
        Assert.Contains("run.Click += async (_, _) => await RunAsync(latest);", family);
        Assert.Contains("revise.Click += async (_, _) => await CreateOrReviseAsync(latest);", family);
        Assert.Contains("delete.Click += async (_, _) => await DeleteLeafAsync(latest);", family);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", family);
        string layout = family[family.IndexOf("protected override Size MeasureOverride(", StringComparison.Ordinal)..];
        Assert.Contains("WorkflowActionLayout.FitsOneRow(availableSize.Width, naturalWidths)", layout);
        Assert.Contains("child.Measure(new Size(availableSize.Width", layout);
        Assert.DoesNotContain("Children.Add", layout);
        Assert.DoesNotContain("Children.Clear", layout);
        Assert.DoesNotContain(".Focus(", layout);
        Assert.DoesNotContain("RasterizationScale", layout);
    }
}
