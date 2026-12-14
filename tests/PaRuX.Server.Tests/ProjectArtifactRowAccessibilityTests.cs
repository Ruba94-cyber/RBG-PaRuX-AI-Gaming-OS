using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ProjectArtifactRowAccessibilityTests
{
    [Fact]
    public void Artifact_history_and_actions_are_in_order_in_the_narrow_wrapping_layout()
    {
        const string relative = "src/PaRuX.App/Views/ProjectsWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int begin = view.IndexOf("private UIElement BuildArtifactRow(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task LinkArtifactAsync(", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string row = view[begin..end];
        Assert.Contains("var row = new StackPanel { Spacing = 6 };", row);
        int history = row.IndexOf("row.Children.Add(label);", StringComparison.Ordinal);
        int reuse = row.IndexOf("actions.Children.Add(reuse);", StringComparison.Ordinal);
        int link = row.IndexOf("actions.Children.Add(link);", StringComparison.Ordinal);
        int status = row.IndexOf("actions.Children.Add(status);", StringComparison.Ordinal);
        int actions = row.IndexOf("row.Children.Add(actions);", StringComparison.Ordinal);
        Assert.True(history >= 0 && reuse > history && link > reuse && status > link && actions > status);
        Assert.Contains("var actions = new WrapRowPanel", row);
        Assert.DoesNotContain("Grid.SetColumn(", row);
        Assert.DoesNotContain(".Focus(", row);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", row);
        Assert.Contains("AutomationProperties.SetName(button, title);", row);
    }
}
