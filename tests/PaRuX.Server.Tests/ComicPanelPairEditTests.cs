using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelPairEditTests
{
    [Fact]
    public void Replaces_both_fields_together_without_modifying_other_panels_or_story()
    {
        ComicStoryDraft original = ComicPanelMoveTests.Draft();
        var revised = Assert.IsType<ComicStoryDraft>(original.EditPanelText(2, "New caption.", "New picture."));
        Assert.Equal((original.Title, original.Narrative, original.Continuity),
            (revised.Title, revised.Narrative, revised.Continuity));
        Assert.NotSame(original.Panels, revised.Panels);
        Assert.Same(original.Panels[0], revised.Panels[0]);
        Assert.Same(original.Panels[2], revised.Panels[2]);
        Assert.Equal(new ComicStoryPanel(2, "New caption.", "New picture."), revised.Panels[1]);
        Assert.Equal(new ComicStoryPanel(2, "B", "Picture B."), original.Panels[1]);
    }

    [Theory]
    [InlineData(0, "New caption.", "New picture.")]
    [InlineData(4, "New caption.", "New picture.")]
    [InlineData(2, "B", "Picture B.")]
    [InlineData(2, "New caption.", "picture a.")]
    [InlineData(2, "New caption.", "")]
    [InlineData(2, "New\ncaption.", "New picture.")]
    [InlineData(2, null, "New picture.")]
    [InlineData(2, "New caption.", null)]
    public void Refused_pair_cannot_leave_one_field_modified(int number, string? caption, string? picture)
    {
        ComicStoryDraft original = ComicPanelMoveTests.Draft();
        Assert.Null(original.EditPanelText(number, caption, picture));
        Assert.Equal(new ComicStoryPanel(2, "B", "Picture B."), original.Panels[1]);
    }

    [Fact]
    public void Allows_one_unchanged_field()
    {
        ComicStoryDraft original = ComicPanelMoveTests.Draft();
        var revised = Assert.IsType<ComicStoryDraft>(original.EditPanelText(2, "B", "New picture."));
        Assert.Equal(new ComicStoryPanel(2, "B", "New picture."), revised.Panels[1]);
    }
    [Fact]
    public void Contextual_editor_previews_and_saves_the_pair_without_dispatching()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string editor = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("draft.EditPanelText(panel.SelectedIndex + 1, box.Text.Trim(), appendedImage.Text.Trim())", editor);
        Assert.Contains("session.SavePreparedComicPanelText(selection, panel.SelectedIndex + 1, box.Text, appendedImage.Text)", editor);
        Assert.Contains("result == ContentDialogResult.Primary && OwnsEditor()", editor);
        Assert.Contains("&& XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible", editor);
        Assert.DoesNotContain("SendAsync", editor);
    }

}
