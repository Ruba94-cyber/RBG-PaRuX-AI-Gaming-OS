using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaGalleryActionLayoutTests
{
    [Theory]
    [InlineData(534, true)]
    [InlineData(533, false)]
    [InlineData(446, false)]
    [InlineData(0, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    public void Actual_action_column_and_caption_widths_determine_if_the_row_fits(double width, bool expected)
    {
        // Example caption sizes after localization/increased text. The
        // original 620-DIP card has only 446 DIPs after thumbnail/gutter.
        Assert.Equal(expected, MediaGalleryActionLayout.FitsSingleRow(width, [64, 94, 120, 152, 72]));
    }

    [Fact]
    public void Unmeasured_or_invalid_children_do_not_force_a_horizontal_row()
    {
        Assert.False(MediaGalleryActionLayout.FitsSingleRow(600, []));
        Assert.False(MediaGalleryActionLayout.FitsSingleRow(600, [1, double.NaN]));
        Assert.False(MediaGalleryActionLayout.FitsSingleRow(600, [1, -3]));
    }

    [Fact]
    public void Explicit_gallery_paging_hands_off_exact_focus_only_at_a_boundary()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "MediaGalleryView.cs"));
        Assert.Contains("NavigateGalleryPage(_previousPage, -1)", view);
        Assert.Contains("NavigateGalleryPage(_nextPage, 1)", view);
        int start = view.IndexOf("private void NavigateGalleryPage(", StringComparison.Ordinal);
        int update = view.IndexOf("private void UpdateGalleryPagerButtons(", StringComparison.Ordinal);
        int check = view.IndexOf("private bool OwnsGalleryPagerButton(", StringComparison.Ordinal);
        int render = view.IndexOf("private void ApplyFilterAndSort(", StringComparison.Ordinal);
        Assert.True(start >= 0 && update > start && check > update && render > check);
        Assert.Contains("ApplyFilterAndSort(outgoing);", view[start..update]);
        string pager = view[update..check];
        Assert.Contains("ReferenceEquals(FocusManager.GetFocusedElement(root), requestedBy)", pager);
        int focus = pager.IndexOf("reverse.Focus(FocusState.Programmatic);", StringComparison.Ordinal);
        int retire = pager.IndexOf("_previousPage.IsEnabled = hasPrevious;", StringComparison.Ordinal);
        Assert.True(focus >= 0 && retire > focus);
        Assert.Contains("if (revision != _pageRenderRevision) return;", pager[focus..retire]);
        Assert.Contains("ReferenceEquals(element, root.Content)", view[check..render]);
        Assert.Contains("Visibility != Visibility.Visible", view[check..render]);
        Assert.Contains("private void ApplyFilterAndSort(Button? requestedBy = null)", view);
        Assert.Contains("UpdateGalleryPagerButtons(page.PageIndex > 0, page.PageIndex + 1 < page.PageCount, requestedBy, revision);", view);
    }

    [Fact]
    public void The_view_measures_the_existing_buttons_with_no_reparenting_or_focus_calls()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "MediaGalleryView.cs"));
        Assert.Contains("var actions = new GalleryActionPanel", view);
        Assert.Contains("AutomationProperties.SetName(button, caption);", view);
        Assert.Contains("Text = caption, TextWrapping = TextWrapping.Wrap", view);
        int start = view.IndexOf("private sealed class GalleryActionPanel", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task ShowDetailsAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string layout = view[start..end];
        Assert.Contains("widths[i] = Children[i].DesiredSize.Width;", layout);
        Assert.Contains("MediaGalleryActionLayout.FitsSingleRow(availableSize.Width, widths)", layout);
        Assert.Contains("child.Measure(new Windows.Foundation.Size(availableSize.Width", layout);
        Assert.Contains("foreach (UIElement child in Children)", layout);
        Assert.DoesNotContain("Children.Clear", layout);
        Assert.DoesNotContain(".Focus(", layout);
        Assert.DoesNotContain("actions.Orientation = compact", view);
    }
}
