using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelLiteralEditTests
{
    [Theory]
    [InlineData("Cambia la descrizione della vignetta 2: Una finestra rossa: piove", ComicPanelField.ImagePrompt, "Una finestra rossa: piove")]
    [InlineData("Cambia la didascalia della vignetta due: Chiudi la porta.", ComicPanelField.Caption, "Chiudi la porta.")]
    [InlineData("Change comic panel 2 image description: A window.", ComicPanelField.ImagePrompt, "A window.")]
    [InlineData("Change comic panel two caption: Come home.", ComicPanelField.Caption, "Come home.")]
    public void Literal_bilingual_edit_requires_one_exact_panel_and_field(string input, ComicPanelField field, string text) =>
        Assert.Equal(new ComicStoryCommand(text, 2, false, true, EditPanelField: field), ComicStoryChat.Parse(input));

    [Fact]
    public void Invalid_recognized_actions_cannot_fall_through_into_ordinary_chat()
    {
        foreach (string input in new[] { "Cambia la didascalia della vignetta 99: Ciao", "Change comic panel 2 image description:",
            "Change comic panel 1 and 2 caption: Test", "Change comic panel 1 model: Other", "Change comic panel 2 caption",
            "Change comic panel " + new string('9', 700) + " caption: Hi." })
        {
            var result = ComicStoryChat.Parse(input);
            Assert.NotNull(result);
            Assert.False(result.Valid);
            Assert.NotEqual(ComicPanelField.None, result.EditPanelField);
        }
    }

    [Theory]
    [InlineData(ComicPanelField.Caption)]
    [InlineData(ComicPanelField.ImagePrompt)]
    public void New_version_keeps_story_order_parent_panels_and_untouched_field(ComicPanelField field)
    {
        var parent = Fixture();
        var revised = Assert.IsType<ComicStoryDraft>(parent.EditPanel(2, field, "Only this literal text."));
        Assert.Equal((parent.Title, parent.Narrative, parent.Continuity), (revised.Title, revised.Narrative, revised.Continuity));
        Assert.Equal(new[] { 1, 2, 3 }, revised.Panels.Select(panel => panel.Number));
        Assert.NotSame(parent.Panels, revised.Panels);
        Assert.Same(parent.Panels[0], revised.Panels[0]);
        Assert.Same(parent.Panels[2], revised.Panels[2]);
        var previous = parent.Panels[1];
        Assert.Equal(new ComicStoryPanel(2, "Old second caption.", "Old second picture."), previous);
        Assert.Equal(field == ComicPanelField.Caption ? previous with { Caption = "Only this literal text." }
            : previous with { ImagePrompt = "Only this literal text." }, revised.Panels[1]);
    }

    [Fact]
    public void Noop_invalid_character_count_duplicate_prompt_or_missing_panel_is_refused()
    {
        var draft = Fixture();
        Assert.Null(draft.EditPanel(2, ComicPanelField.Caption, draft.Panels[1].Caption));
        Assert.Null(draft.EditPanel(2, ComicPanelField.ImagePrompt, draft.Panels[0].ImagePrompt));
        Assert.Null(draft.EditPanel(2, ComicPanelField.Caption, "Not one\nline"));
        Assert.Null(draft.EditPanel(1, ComicPanelField.Caption, new('a', 281)));
        Assert.Null(draft.EditPanel(4, ComicPanelField.Caption, "No such panel"));
        Assert.Null(draft.EditPanel(1, ComicPanelField.None, "No field"));
    }

    [Fact]
    public void Chat_commits_only_against_same_exact_owned_revision_and_never_runs_media()
    {
        const string path = "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, path));
        Assert.Contains("ReferenceEquals(parent, LatestComicDraft(owner))", source);
        Assert.Contains("parent.MessageId != parentId || !ReferenceEquals(parent.ComicStory, draft)", source);
        Assert.Contains("CharacterStoryPromptEditId = parentId", source);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", source);
        Assert.Contains("owner.Messages.Remove(revision)", source);
        Assert.Contains("No image was generated or changed", source);
        Assert.DoesNotContain("GenerateMedia", source);
        Assert.DoesNotContain("RequestComicStoryAsync", source);
    }

    [Fact]
    public void Panel_editor_is_contextual_and_saves_the_captured_draft_without_composer_or_rendering()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        int draftActions = view.IndexOf("message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft && message.ComicStory is not null",
            StringComparison.Ordinal);
        int panelAction = view.IndexOf("ShowComicPanelEditorAsync(message, editPanel)", StringComparison.Ordinal);
        Assert.True(draftActions >= 0);
        int ordinaryActions = view.IndexOf("else if (!ChatCharacterReferencePolicy.IsComicTurn(message)", draftActions, StringComparison.Ordinal);
        int regenerate = view.IndexOf("Button regenerate = BuildActionButton", ordinaryActions, StringComparison.Ordinal);
        Assert.True(panelAction > draftActions && ordinaryActions > panelAction && regenerate > ordinaryActions);
        Assert.Contains("!ChatCharacterReferencePolicy.HasPinnedImageEditBinding(ChatSession.Current.Conversation, message)",
            view[ordinaryActions..regenerate]);

        string editor = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs"));
        Assert.Contains("session.PrepareComicPanelEdit(message)", editor);
        Assert.Contains("ContentDialogResult.Primary && OwnsEditor()", editor);
        Assert.Contains("&& XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible", editor);
        Assert.Contains("session.SavePreparedComicPanelEdit(selection", editor);
        Assert.Contains("Does not generate or change images", editor);
        Assert.DoesNotContain("InputBox", editor);
        Assert.DoesNotContain("SendAsync", editor);

        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        Assert.Contains("expectedDraft: selection", session);
        Assert.Contains("expectedDraft.Matches(owner, parent, pin, pinId, digest)", session);
        Assert.Contains("expectedDraft.Matches(owner, parent, pin, currentImage?.Id, currentDigest)", session);
    }

    private static ComicStoryDraft Fixture() => new("A lantern", "The light fades. She heads home.", "Use the same blue coat.",
        [new(1, "First caption.", "First picture."), new(2, "Old second caption.", "Old second picture."),
        new(3, "Third caption.", "Third picture.")]);
}
