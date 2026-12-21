using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimePerformanceResponsiveLayoutTests
{
    [Theory]
    [InlineData(250, false)]
    [InlineData(360, false)]
    [InlineData(560, false)]
    [InlineData(760, true)]
    public void The_existing_measured_control_policy_keeps_full_action_width_or_uses_a_stack(int dips, bool inline)
    {
        Assert.Equal(inline, MediaGalleryActionLayout.FitsSingleRow(dips, [138, 155, 194, 187]));
    }

    [Fact]
    public void Existing_performance_controls_keep_the_same_order_and_actions_in_measured_panels()
    {
        const string relative = "src/PaRuX.App/Views/RuntimeManagerView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private UIElement BuildPerformanceCard()", StringComparison.Ordinal);
        int end = view.IndexOf("private Task? _refreshInFlight;", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string card = view[start..end];
        var order = new[]
        {
            "var controls = new MediaOutputActionPanel();", "controls.Children.Add(_performanceMode);",
            "controls.Children.Add(applyMode);", "controls.Children.Add(_workload);",
            "var modelActions = new MediaOutputActionPanel();", "modelActions.Children.Add(choose);",
            "modelActions.Children.Add(optimize);", "modelActions.Children.Add(race);", "modelActions.Children.Add(cancel);"
        };
        int cursor = -1;
        foreach (string marker in order)
        {
            int next = card.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(next > cursor, marker);
            cursor = next;
        }
        Assert.Contains("cancel.Click += async (_, _) => await CancelPerformanceAsync();", card);
        Assert.Contains("RuntimeManager_CancelPerformance_Button", card);
        Assert.Contains("AutomationProperties.SetName(button, text);", card);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", card);
        Assert.DoesNotContain(".Focus(", card);
    }
}
