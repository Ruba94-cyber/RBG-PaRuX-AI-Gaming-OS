using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;
using Windows.Foundation;

namespace PaRuX.Views;

/// <summary>Reflows the same action controls without changing their order or focus objects.</summary>
internal sealed class CharacterStudioActionRow : Panel
{
    private double[] _naturalWidths = Array.Empty<double>();
    private bool _stacked;

    internal void AddAction(Button button)
    {
        if (button.Content is string label)
        {
            // One localized caption can itself exceed the available width.
            // Keep the original accessible caption while allowing it to wrap.
            if (string.IsNullOrEmpty(AutomationProperties.GetName(button)))
                AutomationProperties.SetName(button, label);
            button.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        }
        Children.Add(button);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        const double infinity = double.PositiveInfinity;
        if (_naturalWidths.Length != Children.Count)
            _naturalWidths = new double[Children.Count];
        int count = 0;
        double height = 0, naturalWidth = 0;
        foreach (UIElement child in Children)
        {
            child.Measure(new Size(infinity, infinity));
            if (child.Visibility == Visibility.Collapsed) continue;
            _naturalWidths[count++] = child.DesiredSize.Width;
            naturalWidth += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        double gaps = Math.Max(0, count - 1) * WorkflowActionLayout.Spacing;
        _stacked = count > 0 && !double.IsPositiveInfinity(availableSize.Width)
            && !WorkflowActionLayout.FitsOneRow(availableSize.Width, _naturalWidths.AsSpan(0, count));
        if (!_stacked)
            return new Size(naturalWidth + gaps, height);

        double widest = 0;
        height = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(availableSize.Width, infinity));
            widest = Math.Max(widest, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }
        height += gaps;
        return new Size(Math.Min(widest, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }
            double width = Math.Min(child.DesiredSize.Width, Math.Max(0, finalSize.Width - x));
            child.Arrange(new Rect(x, y, width, child.DesiredSize.Height));
            if (_stacked) y += child.DesiredSize.Height + WorkflowActionLayout.Spacing;
            else x += width + WorkflowActionLayout.Spacing;
        }
        return finalSize;
    }
}
