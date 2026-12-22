using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CharacterStudioResponsiveActionsTests
{
    [Theory]
    [InlineData(96, true, true)]
    [InlineData(120, true, false)]
    [InlineData(144, false, false)]
    public void The_measured_primary_action_rows_fit_or_stack_at_narrow_modeled_dpi(int dpi, bool pictureInline, bool trainerInline)
    {
        // Model the available width after illustrative chrome. This is not a
        // physical measurement of a Windows ContentDialog.
        double width = 560d * 96 / dpi - 48;
        Assert.Equal(pictureInline, WorkflowActionLayout.FitsOneRow(width, [170, 180, 24]));
        Assert.Equal(trainerInline, WorkflowActionLayout.FitsOneRow(width, [190, 155, 122]));
        Assert.True(WorkflowActionLayout.FitsOneRow(width, [100, 100]));
        Assert.False(WorkflowActionLayout.FitsOneRow(width, [520, 100]));
        Assert.True(WorkflowActionLayout.FitsOneRow(760, [520, 100]));
    }

    [Fact]
    public void The_actual_wizard_scrolls_without_an_oversized_minimum_and_keeps_each_primary_group()
    {
        string dialog = LoadView("CharacterStudioDialog");
        Assert.DoesNotContain("MinWidth = 640", dialog);
        Assert.Contains("Content = content, MaxHeight = 640, HorizontalScrollMode = ScrollMode.Disabled", dialog);
        Assert.Contains("row.AddAction(_makePictures);", dialog);
        Assert.Contains("row.AddAction(_addPhotos);", dialog);
        Assert.Contains("trainRow.AddAction(_start); trainRow.AddAction(_cancel); trainRow.AddAction(_resume);", dialog);
        Assert.Contains("nav.AddAction(_back); nav.AddAction(_next);", dialog);
        Assert.Contains("_trainerButtons.AddAction(install); _trainerButtons.AddAction(locate); _trainerButtons.AddAction(skip);", dialog);
        Assert.Contains("Name(_makePictures, \"CharStudio_MakePictures\")", dialog);
        Assert.Contains("Name(_next, \"CharStudio_Next\")", dialog);
        Assert.Contains("Name(_cancel, \"CharStudio_Cancel\")", dialog);
        Assert.Contains("Name(_resume, \"CharStudio_Resume\")", dialog);
    }

    [Fact]
    public void Reflow_keeps_exact_child_order_and_labels_without_creating_new_focus_targets()
    {
        string panel = LoadView("CharacterStudioActionRow");
        Assert.Contains("AutomationProperties.SetName(button, label)", panel);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", panel);
        Assert.Contains("Children.Add(button);", panel);
        Assert.Contains("WorkflowActionLayout.FitsOneRow(availableSize.Width", panel);
        Assert.Contains("child.Measure(new Size(availableSize.Width, infinity));", panel);
        Assert.Contains("foreach (UIElement child in Children)", panel);
        Assert.Contains("child.Arrange(new Rect(x, y, width, child.DesiredSize.Height));", panel);
        Assert.DoesNotContain("Children.Clear", panel);
        Assert.DoesNotContain(".Focus(", panel);
    }

    private static string LoadView(string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", name + ".cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
