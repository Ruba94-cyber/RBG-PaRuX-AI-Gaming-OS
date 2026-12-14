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

    [Theory]
    [InlineData("Insert a comic panel after 2: A new clue | An empty tram")]
    [InlineData("Inserisci una vignetta del fumetto dopo la vignetta 2: A new clue | An empty tram")]
    public void Normal_chat_inserts_one_literal_panel_at_the_reviewed_position(string prompt)
    {
        ComicStoryCommand command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(prompt));
        Assert.True(command.Valid);
        Assert.True(command.EditsPanels);
        Assert.False(command.RevisesText);
        Assert.Equal(2, command.InsertAfter);
        ComicStoryDraft before = Draft(3);
        ComicStoryDraft next = Assert.IsType<ComicStoryDraft>(
            before.InsertPanelAfter(command.InsertAfter!.Value, command.Text, command.AppendImagePrompt));
        Assert.Equal(before.Title, next.Title);
        Assert.Equal(before.Continuity, next.Continuity);
        Assert.Equal(before.Narrative, next.Narrative);
        Assert.Equal(new[] { "Image 1", "Image 2", "An empty tram", "Image 3" }, next.Panels.Select(row => row.ImagePrompt));
        Assert.Equal(new[] { 1, 2, 3, 4 }, next.Panels.Select(row => row.Number));
        Assert.Same(before.Panels[0], next.Panels[0]);
        Assert.Same(before.Panels[1], next.Panels[1]);
        Assert.Equal(3, before.Panels[2].Number);
    }

    [Theory]
    [InlineData("Insert a comic panel after")]
    [InlineData("Insert a comic panel after: a | b")]
    [InlineData("Inserisci una vignetta del fumetto dopo la vignetta: a | b")]
    [InlineData("Insert a comic panel after 0: a | b")]
    [InlineData("Insert a comic panel after 13: a | b")]
    [InlineData("Insert a comic panel after 1: a | b | c")]
    [InlineData("Inserisci una vignetta del fumetto dopo la vignetta 1: a | \nb")]
    public void Invalid_insert_command_is_consumed_without_inference(string prompt)
    {
        ComicStoryCommand command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(prompt));
        Assert.True(command.EditsPanels);
        Assert.False(command.Valid);
    }

    [Fact]
    public void Insert_rejects_missing_anchors_duplicate_descriptions_and_panel_overflow()
    {
        Assert.Null(Draft(1).InsertPanelAfter(0, "Test", "New image"));
        Assert.Null(Draft(1).InsertPanelAfter(2, "Test", "New image"));
        Assert.Null(Draft(2).InsertPanelAfter(1, "Test", "IMAGE 2"));
        Assert.Null(Draft(12).InsertPanelAfter(3, "Test", "New image"));
        Assert.NotNull(Draft(11).InsertPanelAfter(11, "Test", "New image"));
    }

    [Theory]
    [InlineData("Insert a comic panel before 1: Opening | An empty tram", 1)]
    [InlineData("Inserisci una vignetta del fumetto prima della vignetta 2: Opening | An empty tram", 2)]
    public void Normal_chat_inserts_before_exact_existing_anchor(string input, int target)
    {
        ComicStoryCommand command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.EditsPanels);
        Assert.True(command.Valid);
        Assert.False(command.RevisesText);
        Assert.Equal(target, command.InsertBefore);
        Assert.Null(command.InsertAfter);
        ComicStoryDraft original = Draft(3);
        ComicStoryDraft edited = Assert.IsType<ComicStoryDraft>(
            original.InsertPanelBefore(target, command.Text, command.AppendImagePrompt));
        var retained = edited.Panels.Where(row => row.Number != target);
        Assert.Equal(original.Panels.Select(row => (row.Caption, row.ImagePrompt)),
            retained.Select(row => (row.Caption, row.ImagePrompt)));
        Assert.Equal(new ComicStoryPanel(target, "Opening", "An empty tram"), edited.Panels[target - 1]);
        Assert.Equal(new[] { 1, 2, 3, 4 }, edited.Panels.Select(row => row.Number));
        Assert.Equal(original.Title, edited.Title);
        Assert.Equal(original.Continuity, edited.Continuity);
        Assert.Equal(original.Narrative, edited.Narrative);
        Assert.Equal(3, original.Panels.Length);
    }

    [Theory]
    [InlineData("Insert a comic panel before")]
    [InlineData("Insert a comic panel before 0: a | b")]
    [InlineData("Insert a comic panel before 13: a | b")]
    [InlineData("Inserisci una vignetta del fumetto prima della vignetta: a | b")]
    [InlineData("Insert a comic panel before 1: a | b | c")]
    [InlineData("Insert a comic panel before 1: a | b\ncontinued")]
    public void Invalid_before_anchor_stays_a_local_edit_and_never_falls_through(string input)
    {
        ComicStoryCommand command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.EditsPanels);
        Assert.False(command.Valid);
    }

    [Fact]
    public void Insertion_before_requires_an_existing_anchor_space_and_unique_image_description()
    {
        Assert.Null(Draft(1).InsertPanelBefore(0, "Opening", "New image"));
        Assert.Null(Draft(1).InsertPanelBefore(2, "Opening", "New image"));
        Assert.Null(Draft(1).InsertPanelBefore(1, "Opening", "IMAGE 1"));
        Assert.Null(Draft(12).InsertPanelBefore(1, "Opening", "New image"));
        Assert.NotNull(Draft(11).InsertPanelBefore(1, "Opening", "New image"));
    }

    [Fact]
    public void Contextual_insert_checkpoint_requires_a_unique_predecessor_before_persisting()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = source.IndexOf("private bool ApplyLiteralComicPanelEdit", StringComparison.Ordinal);
        int gate = source.IndexOf("lock (_persistGate)", method, StringComparison.Ordinal);
        int operations = source.IndexOf("|| ((moveTo.HasValue", gate, StringComparison.Ordinal);
        int constraint = source.IndexOf("&& owner.Messages.Count(message => message.MessageId == parentId) != 1)", operations, StringComparison.Ordinal);
        int persist = source.IndexOf("HistoryStore.Save(owner, localCheckpoint: true)", constraint, StringComparison.Ordinal);
        Assert.True(method >= 0 && gate > method && operations > gate && constraint > operations && persist > constraint);
        Assert.Contains("command.InsertBefore.HasValue", source[operations..constraint]);
    }

    private static ComicStoryDraft Draft(int count) => new("Title", "A paragraph.", "Continuous.",
        Enumerable.Range(1, count).Select(i => new ComicStoryPanel(i, "Caption", "Image " + i)).ToArray());
}
