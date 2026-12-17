using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views;

/// <summary>Keeps the same media controls and tab order at wide and narrow widths.</summary>
internal sealed class MediaOutputActionPanel : Panel
{
    private bool _oneRow;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        Span<double> widths = Children.Count <= 8 ? stackalloc double[Children.Count] : new double[Children.Count];
        int visible = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            widths[visible++] = child.DesiredSize.Width;
        }

        _oneRow = MediaGalleryActionLayout.FitsSingleRow(availableSize.Width, widths[..visible]);
        double width = 0, height = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (!_oneRow)
                child.Measure(new Windows.Foundation.Size(availableSize.Width, double.PositiveInfinity));
            width = _oneRow ? width + child.DesiredSize.Width : Math.Max(width, child.DesiredSize.Width);
            height = _oneRow ? Math.Max(height, child.DesiredSize.Height) : height + child.DesiredSize.Height;
        }
        double gaps = Math.Max(0, visible - 1) * MediaGalleryActionLayout.Gap;
        return new Windows.Foundation.Size(Math.Min(availableSize.Width, width + (_oneRow ? gaps : 0)),
            height + (_oneRow ? 0 : gaps));
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        double offset = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            double remaining = Math.Max(0, finalSize.Width - (_oneRow ? offset : 0));
            double width = _oneRow ? Math.Min(remaining, child.DesiredSize.Width) : remaining;
            child.Arrange(new Windows.Foundation.Rect(_oneRow ? offset : 0, _oneRow ? 0 : offset,
                width, child.DesiredSize.Height));
            offset += (_oneRow ? child.DesiredSize.Width : child.DesiredSize.Height) + MediaGalleryActionLayout.Gap;
        }
        return finalSize;
    }
}
