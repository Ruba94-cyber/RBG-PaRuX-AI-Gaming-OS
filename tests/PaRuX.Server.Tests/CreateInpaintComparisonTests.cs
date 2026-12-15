using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateInpaintComparisonTests
{
    [Fact]
    public void Comparison_switches_only_between_the_exact_already_held_bitmaps()
    {
        string view = Source(".Inpaint.cs");
        Assert.Contains("Create_Inpaint_Compare_Button", view);
        string toggle = Between(view, "private void ToggleInpaintComparison()", "private void RetireInpaintComparison()");
        Assert.Contains("OwnsInpaintSnapshot(review.Snapshot, review.Visit)", toggle);
        Assert.Contains("ReferenceEquals(_inpaintSourceImage.Source, review.Original)", toggle);
        Assert.Contains("ReferenceEquals(_inpaintResultImage.Source, review.Result)", toggle);
        Assert.Contains("var displayed = showingResult ? review.Original : review.Result;", toggle);
        Assert.Contains("_inpaintResultImage.Source = displayed;", toggle);
        Assert.DoesNotContain("await ", toggle);
        Assert.DoesNotContain("File.", toggle);
        Assert.DoesNotContain("_inpaintMask", toggle);
    }

    [Fact]
    public void Admission_requires_matching_dimensions_and_selecting_a_new_source_retires_the_old_pair()
    {
        string view = Source(".Inpaint.cs");
        Assert.Contains("bitmap.PixelWidth == snapshot.Width && bitmap.PixelHeight == snapshot.Height", view);
        Assert.Contains("request == _inpaintResultRequest && stillCurrent()", view);
        string select = Between(view, "private async Task SelectEditSourceAsync", "private void OnInpaintPointerPressed");
        Assert.Contains("RetireInpaintComparison();", select);
        string retire = Between(view, "private void RetireInpaintComparison()", "private async Task ShowInpaintResultAsync");
        Assert.Contains("_inpaintComparison = null;", retire);
        Assert.Contains("_inpaintCompare.Visibility = Visibility.Collapsed;", retire);
        Assert.Contains("ReferenceEquals(_inpaintResultImage.Source, review.Original)", retire);
        Assert.Contains("_inpaintResultImage.Source = review.Result;", retire);
    }

    [Fact]
    public void A_retired_tab_workspace_or_gaming_transition_cannot_hold_a_comparison()
    {
        Assert.Contains("RetireInpaintComparison();", Source(".Tabs.cs"));
        Assert.Contains("RetireInpaintComparison();", Between(Source(".cs"), "private void OnCreateWorkspaceVisibilityChanged()", "private void ObserveModelInventory"));
        Assert.Contains("RetireInpaintComparison();", Between(Source(".Result.cs"), "private void OnCreateGamingStateChanged", "private void LaunchResult"));
    }

    private static string Between(string source, string start, string end)
    {
        int first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"Expected anchor: {start}");
        int last = source.IndexOf(end, first, StringComparison.Ordinal);
        Assert.True(last > first, $"Expected anchor: {end}");
        return source[first..last];
    }

    private static string Source(string suffix)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "CreateWorkspaceView" + suffix);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
