using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelAppendTests
{
    [Theory]
    [InlineData("Add a comic panel: A new clue | An empty tram")]
    [InlineData("Aggiungi una vignetta al fumetto: A new clue | An empty tram")]
    public void Normal_chat_adds_one_literal_text_panel_without_rewriting_existing_panels(string prompt)
    {
        var command = ComicStoryChat.Parse(prompt);
        Assert.NotNull(command);
        Assert.True(command.Valid);
        Assert.True(command.EditsPanels);
        var original = Draft(2);
        var next = original.AppendPanel(command.Text, command.AppendImagePrompt);
        Assert.NotNull(next);
        Assert.Equal(2, original.Panels.Length);
        Assert.Equal(3, next.Panels.Length);
        Assert.Equal(original.Narrative, next.Narrative);
        Assert.Equal(original.Continuity, next.Continuity);
        Assert.Same(original.Panels[0], next.Panels[0]);
        Assert.Same(original.Panels[1], next.Panels[1]);
        Assert.Equal(new ComicStoryPanel(3, "A new clue", "An empty tram"), next.Panels[2]);
    }

    [Theory]
    [InlineData("Add a comic panel")]
    [InlineData("Add a comic panel: missing separator")]
    [InlineData("Add a comic panel: caption | description | extra")]
    [InlineData("Add a comic panel: caption | ")]
    [InlineData("Add a comic panel: caption | description\ncontinued")]
    public void Incomplete_append_is_consumed_as_invalid_instead_of_ordinary_chat(string prompt)
    {
        var command = ComicStoryChat.Parse(prompt);
        Assert.NotNull(command);
        Assert.True(command.EditsPanels);
        Assert.False(command.Valid);
    }

    [Fact]
    public void Append_does_not_accept_a_duplicate_description_or_overflow_the_bound()
    {
        Assert.Null(Draft(1).AppendPanel("Test", "IMAGE 1"));
        Assert.Null(Draft(12).AppendPanel("Test", "New image"));
        Assert.NotNull(Draft(11).AppendPanel("Test", "New image"));
    }

    [Fact]
    public void The_existing_contextual_editor_can_append_without_sending_a_chat_completion()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string editor = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("draft.Panels.Length < ComicStoryDraft.MaximumPanels", editor);
        Assert.Contains("draft.AppendPanel(box.Text.Trim(), appendedImage.Text.Trim())", editor);
        Assert.Contains("session.SavePreparedComicPanelAppend(selection", editor);
        Assert.Contains("session.SavePreparedComicPanelEdit(selection", editor);
        Assert.DoesNotContain("SendAsync", editor);
    }

    private static ComicStoryDraft Draft(int count) => new("Title", "A paragraph.", "Continuous.",
        Enumerable.Range(1, count).Select(i => new ComicStoryPanel(i, "Caption", "Image " + i)).ToArray());
}
