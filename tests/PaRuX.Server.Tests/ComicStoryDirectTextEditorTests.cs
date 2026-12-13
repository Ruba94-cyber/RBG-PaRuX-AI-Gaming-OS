using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryDirectTextEditorTests
{
    [Theory]
    [InlineData(ComicStoryTextField.Title, "The return")]
    [InlineData(ComicStoryTextField.Narrative, "She discovers the train has gone.")]
    [InlineData(ComicStoryTextField.Continuity, "The same red coat and lamp.")]
    public void Direct_edit_changes_only_one_field_and_preserves_every_original_panel(ComicStoryTextField field, string replacement)
    {
        ComicStoryDraft original = CreateDraft();
        var next = Assert.IsType<ComicStoryDraft>(original.EditStoryText(field, replacement));
        Assert.Equal(field == ComicStoryTextField.Title ? replacement : original.Title, next.Title);
        Assert.Equal(field == ComicStoryTextField.Narrative ? replacement : original.Narrative, next.Narrative);
        Assert.Equal(field == ComicStoryTextField.Continuity ? replacement : original.Continuity, next.Continuity);
        Assert.NotSame(original.Panels, next.Panels);
        Assert.Same(original.Panels[0], next.Panels[0]);
        Assert.Same(original.Panels[1], next.Panels[1]);
        Assert.Equal(CreateDraft().Title, original.Title);
        Assert.Equal(CreateDraft().Narrative, original.Narrative);
        Assert.Equal(CreateDraft().Continuity, original.Continuity);
    }

    [Theory]
    [InlineData(ComicStoryTextField.Title, "Original")]
    [InlineData(ComicStoryTextField.Narrative, "A story.")]
    [InlineData(ComicStoryTextField.Continuity, "Red coat.")]
    [InlineData(ComicStoryTextField.Title, "***")]
    [InlineData(ComicStoryTextField.Narrative, "Line one\nLine two")]
    [InlineData(ComicStoryTextField.Continuity, "")]
    [InlineData((ComicStoryTextField)99, "Refuse an invalid field")]
    public void Direct_edit_refuses_invalid_or_unchanged_values(ComicStoryTextField field, string replacement)
    {
        Assert.Null(CreateDraft().EditStoryText(field, replacement));
    }

    [Fact]
    public void Composer_has_no_new_command_and_current_story_editor_uses_the_captured_scope_before_local_save()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "PaRuX.App"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.xaml.cs"));
        int context = view.IndexOf("message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft && message.ComicStory is not null", StringComparison.Ordinal);
        int action = view.IndexOf("editStory.Click += async (_, _) => await ShowComicStoryTextEditorAsync(message);", StringComparison.Ordinal);
        Assert.True(context >= 0 && action > context && action - context < 3500);

        string editor = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.ComicStoryTextEditor.cs"));
        Assert.Contains("session.PrepareComicPanelEdit(message) is not { } selection", editor);
        Assert.Contains("draft.EditStoryText(fields[selected], box.Text.Trim())", editor);
        Assert.Contains("result == ContentDialogResult.Primary && XamlRoot == root && selected >= 0", editor);
        Assert.Contains("session.SavePreparedComicStoryText(selection, fields[selected], box.Text)", editor);
        Assert.DoesNotContain("SendAsync", editor);

        string service = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        Assert.Contains("discussionMode: _comicDiscussion, expectedDraft: selection", service);
        Assert.Contains("expectedDraft.Matches(owner, parent, pin, currentImage?.Id, currentDigest)", service);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", service);
    }

    private static ComicStoryDraft CreateDraft() => new("Original", "A story.", "Red coat.",
        [new(1, "First scene", "A quiet platform."), new(2, "Second scene", "The last train.")]);
}
