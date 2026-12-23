using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelMoveTests
{
    [Theory]
    [InlineData("Move comic panel 3 to position 1.")]
    [InlineData("Sposta la vignetta 3 del fumetto alla posizione 1")]
    [InlineData("MOVE COMIC PANEL 3 TO POSITION 1")]
    public void Bilingual_command_is_a_literal_same_draft_revision(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.Equal(3, command.Count);
        Assert.Equal(1, command.MovePanelTo);
        Assert.True(command.Valid && command.RevisesSavedDraft && command.EditsPanels);
        Assert.False(command.Discuss || command.RevisesText);
        Assert.Equal(ComicPanelField.None, command.EditPanelField);
    }

    [Theory]
    [InlineData("Move comic panel 13 to position 1")]
    [InlineData("Move comic panel 3 to position 3")]
    [InlineData("Move comic panel 0 to position 1")]
    [InlineData("Move comic panel 3 to position 1 and post it")]
    [InlineData("Move comic panel 2 or 3 to position 1")]
    [InlineData("Sposta la vignetta 3 del fumetto alla posizione 0")]
    public void Invalid_explicit_move_stays_local_without_falling_through(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels);
    }

    [Theory]
    [InlineData("How can I move a comic panel to position 1?")]
    [InlineData("Sposta la diapositiva 3 alla posizione 1")]
    [InlineData("Move storyboard scene 3 to position 1")]
    public void Ordinary_chat_and_other_workspaces_are_not_claimed(string text) =>
        Assert.Null(ComicStoryChat.Parse(text));

    [Theory]
    [InlineData(3, 1, "CAB")]
    [InlineData(1, 3, "BCA")]
    [InlineData(2, 3, "ACB")]
    public void Move_renumbers_positions_but_keeps_exact_literal_pairs_and_the_parent(int from, int to, string order)
    {
        var parent = Draft();
        var revision = Assert.IsType<ComicStoryDraft>(parent.MovePanel(from, to));
        Assert.Equal((parent.Title, parent.Narrative, parent.Continuity),
            (revision.Title, revision.Narrative, revision.Continuity));
        Assert.Equal(new[] { 1, 2, 3 }, revision.Panels.Select(panel => panel.Number));
        Assert.Equal("ABC", string.Concat(parent.Panels.Select(panel => panel.Caption)));
        Assert.Equal(order, string.Concat(revision.Panels.Select(panel => panel.Caption)));
        Assert.Equal(order.ToCharArray().Select(character => "Picture " + character + "."),
            revision.Panels.Select(panel => panel.ImagePrompt));
        Assert.NotSame(parent.Panels, revision.Panels);
        Assert.True(revision.IsValid(3));
    }

    [Fact]
    public void Refuses_stale_count_noop_and_invalid_prior_panel_order()
    {
        var parent = Draft();
        Assert.Null(parent.MovePanel(1, 4));
        Assert.Null(parent.MovePanel(2, 2));
        Assert.Null(parent.MovePanel(-1, 2));
        Assert.Null((parent with { Panels = parent.Panels.Reverse().ToArray() }).MovePanel(1, 2));
    }

    [Fact]
    public void Contextual_editor_can_save_an_explicit_move_against_only_the_captured_draft()
    {
        const string editorPath = "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, editorPath))) root = root.Parent;
        Assert.NotNull(root);
        string editor = File.ReadAllText(Path.Combine(root.FullName, editorPath));
        Assert.Contains("if (canMove) field.Items.Add(", editor);
        Assert.Contains("position.SelectedIndex = -1;", editor);
        Assert.Contains("draft.MovePanel(panel.SelectedIndex + 1, position.SelectedIndex + 1) is not null", editor);
        Assert.Contains("&& XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible", editor);
        int confirmed = editor.IndexOf("ContentDialogResult.Primary && OwnsEditor()", StringComparison.Ordinal);
        int move = editor.IndexOf("session.SavePreparedComicPanelMove(selection, panel.SelectedIndex + 1, position.SelectedIndex + 1)", StringComparison.Ordinal);
        Assert.True(confirmed >= 0 && move > confirmed);

        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        int entry = session.IndexOf("internal bool SavePreparedComicPanelMove", StringComparison.Ordinal);
        int next = session.IndexOf("internal bool RestorePreviousComicDraftFromChat", StringComparison.Ordinal);
        Assert.True(entry >= 0 && next > entry);
        string operation = session[entry..next];
        Assert.Contains("MovePanelTo: position", operation);
        Assert.Contains("expectedDraft: selection", operation);
        Assert.DoesNotContain("RequestComicStoryAsync", operation);
    }

    [Fact]
    public void Contextual_editor_previews_exact_panel_and_removes_only_after_primary_confirmation()
    {
        const string editorPath = "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, editorPath))) root = root.Parent;
        Assert.NotNull(root);
        string editor = File.ReadAllText(Path.Combine(root.FullName, editorPath));
        Assert.Contains("if (canMove) field.Items.Add(T(\"Remove from this draft\"", editor);
        Assert.Contains("draft.Panels[panel.SelectedIndex].Caption", editor);
        Assert.Contains("draft.RemovePanel(panel.SelectedIndex + 1) is not null", editor);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", editor);
        Assert.Contains("&& XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible", editor);
        int confirmed = editor.IndexOf("ContentDialogResult.Primary && OwnsEditor()", StringComparison.Ordinal);
        int remove = editor.IndexOf("session.SavePreparedComicPanelRemoval(selection, panel.SelectedIndex + 1)", StringComparison.Ordinal);
        Assert.True(confirmed >= 0 && remove > confirmed);

        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        int entry = session.IndexOf("internal bool SavePreparedComicPanelRemoval", StringComparison.Ordinal);
        int next = session.IndexOf("internal bool RestorePreviousComicDraftFromChat", StringComparison.Ordinal);
        Assert.True(entry >= 0 && next > entry);
        string operation = session[entry..next];
        Assert.Contains("RemovePanel: true", operation);
        Assert.Contains("expectedDraft: selection", operation);
        Assert.DoesNotContain("RequestComicStoryAsync", operation);
    }

    [Fact]
    public void Contextual_editor_inserts_before_the_captured_panel_with_two_literal_fields()
    {
        const string editorPath = "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, editorPath))) root = root.Parent;
        Assert.NotNull(root);
        string editor = File.ReadAllText(Path.Combine(root.FullName, editorPath));
        Assert.Contains("int insertionAction = canAppend ? field.Items.Count : -1", editor);
        Assert.Contains("if (canAppend) field.Items.Add(T(\"Insert before this panel\"", editor);
        Assert.Contains("bool adding = appending || Inserting()", editor);
        Assert.Contains("draft.InsertPanelBefore(panel.SelectedIndex + 1, box.Text.Trim(), appendedImage.Text.Trim()) is not null", editor);
        Assert.Contains("&& XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible", editor);
        int confirmed = editor.IndexOf("ContentDialogResult.Primary && OwnsEditor()", StringComparison.Ordinal);
        int insert = editor.IndexOf("session.SavePreparedComicPanelInsertionBefore(selection, panel.SelectedIndex + 1, box.Text, appendedImage.Text)", StringComparison.Ordinal);
        Assert.True(confirmed >= 0 && insert > confirmed);

        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        int entry = session.IndexOf("internal bool SavePreparedComicPanelInsertionBefore", StringComparison.Ordinal);
        int next = session.IndexOf("internal bool SavePreparedComicPanelMove", StringComparison.Ordinal);
        Assert.True(entry >= 0 && next > entry);
        string operation = session[entry..next];
        Assert.Contains("InsertBefore: number", operation);
        Assert.Contains("AppendImagePrompt: imagePrompt.Trim()", operation);
        Assert.Contains("expectedDraft: selection", operation);
        Assert.DoesNotContain("RequestComicStoryAsync", operation);
    }

    internal static ComicStoryDraft Draft() => new("A lantern", "The light fades. She heads home.", "Use the same blue coat.",
        [new(1, "A", "Picture A."), new(2, "B", "Picture B."), new(3, "C", "Picture C.")]);
}
