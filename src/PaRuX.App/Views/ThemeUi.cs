using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace PaRuX.Views;

/// <summary>
/// Theme colours for code-built views. <c>Application.Current.Resources["..."]</c> resolves a themed key with the Windows
/// theme, not the theme chosen in PaRuX Settings, so code must never read brushes or colours from it: use
/// <see cref="Paint"/>, which resolves the key for the element's own theme and repaints when that theme changes.
/// </summary>
public static class ThemeUi
{
    /// <summary>Set by the application-wide ContentDialog style: gives a popup-hosted element the theme chosen in Settings.</summary>
    public static readonly DependencyProperty UsesAppThemeProperty = DependencyProperty.RegisterAttached(
        "UsesAppTheme", typeof(bool), typeof(ThemeUi), new PropertyMetadata(false, (sender, change) =>
        {
            if (change.NewValue is true && sender is FrameworkElement element) element.RequestedTheme = App.CurrentElementTheme;
        }));

    public static bool GetUsesAppTheme(DependencyObject element) => (bool)element.GetValue(UsesAppThemeProperty);
    public static void SetUsesAppTheme(DependencyObject element, bool value) => element.SetValue(UsesAppThemeProperty, value);

    private static readonly DependencyProperty PaintsProperty = DependencyProperty.RegisterAttached(
        "ThemePaints", typeof(object), typeof(ThemeUi), new PropertyMetadata(null));

    internal static void Paint(FrameworkElement element, DependencyProperty property, string key)
    {
        if (element.GetValue(PaintsProperty) is not Dictionary<DependencyProperty, string> paints)
        {
            paints = new Dictionary<DependencyProperty, string>();
            element.SetValue(PaintsProperty, paints);
            element.ActualThemeChanged += (sender, _) => Repaint(sender);
            // An element that is not in the tree yet does not know its theme; this also covers re-attachment.
            element.Loaded += (sender, _) => Repaint((FrameworkElement)sender);
        }
        paints[property] = key;
        Apply(element, property, key);
    }

    /// <summary>Stops following the theme for one property and returns it to its style or default value.</summary>
    internal static void Unpaint(FrameworkElement element, DependencyProperty property)
    {
        if (element.GetValue(PaintsProperty) is Dictionary<DependencyProperty, string> paints) paints.Remove(property);
        element.ClearValue(property);
    }

    private static void Repaint(FrameworkElement element)
    {
        if (element.GetValue(PaintsProperty) is not Dictionary<DependencyProperty, string> paints) return;
        foreach (KeyValuePair<DependencyProperty, string> paint in paints) Apply(element, paint.Key, paint.Value);
    }

    private static void Apply(FrameworkElement element, DependencyProperty property, string key)
    {
        if (!TryFind(Application.Current.Resources, key, GameUi.ActiveTheme(element), out object? value)) return;
        if (value is Brush brush) element.SetValue(property, brush);
        else if (value is Windows.UI.Color color) element.SetValue(property, new SolidColorBrush(color));
    }

    /// <summary>Theme dictionaries first: a plain lookup on a parent dictionary would answer with the application theme.</summary>
    internal static bool TryFind(ResourceDictionary dictionary, string key, string theme, out object? value) =>
        TryFindThemed(dictionary, key, theme, 0, out value) || dictionary.TryGetValue(key, out value);

    private static bool TryFindThemed(ResourceDictionary dictionary, string key, string theme, int depth, out object? value)
    {
        value = null;
        if (depth > 6) return false;
        // WinUI's own dictionaries name the dark palette "Default".
        if ((dictionary.ThemeDictionaries.TryGetValue(theme, out object? themed)
                || (theme == "Dark" && dictionary.ThemeDictionaries.TryGetValue("Default", out themed)))
            && themed is ResourceDictionary palette && TryRead(palette, key, out value)) return true;
        // A later merged dictionary overrides an earlier one (PaRuX tokens over the stock Fluent values).
        for (int i = dictionary.MergedDictionaries.Count - 1; i >= 0; i--)
            if (TryFindThemed(dictionary.MergedDictionaries[i], key, theme, depth + 1, out value)) return true;
        value = null;
        return false;
    }

    // A stock WinUI brush takes its colour through StaticResource, which can bind to the application theme when code asks
    // for it first. The colour entry of the same name (key without "Brush") is a literal in every palette, so prefer it.
    private static bool TryRead(ResourceDictionary palette, string key, out object? value)
    {
        const string suffix = "Brush";
        if (key.EndsWith(suffix, System.StringComparison.Ordinal)
            && palette.TryGetValue(key[..^suffix.Length], out value) && value is Windows.UI.Color) return true;
        return palette.TryGetValue(key, out value);
    }
}
