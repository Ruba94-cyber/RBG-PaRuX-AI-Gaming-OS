using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelRemovalTests
{
    [Theory]
    [InlineData("Remove comic panel 2.")]
    [InlineData("Rimuovi la vignetta 2 dal fumetto")]
    public void Literal_removal_revises_the_exact_saved_draft(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.Valid && command.RemovePanel && command.RevisesSavedDraft && command.EditsPanels);
        Assert.Equal(2, command.Count);
        Assert.Null(command.MovePanelTo);
        Assert.False(command.RevisesText || command.Discuss);
    }

    [Theory]
    [InlineData("Remove comic panel")]
    [InlineData("Remove comic panel 0")]
    [InlineData("Remove comic panel 13")]
    [InlineData("Remove comic panel 2 and publish")]
    [InlineData("Rimuovi la vignetta 2 o 3 dal fumetto")]
    public void Malformed_explicit_removals_do_not_fall_through(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.True(command.RemovePanel && command.EditsPanels);
    }

    [Fact]
    public void Ordinary_chat_is_not_claimed() =>
        Assert.Null(ComicStoryChat.Parse("How do I remove a comic panel?"));

    [Theory]
    [InlineData(1, "BC")]
    [InlineData(2, "AC")]
    [InlineData(3, "AB")]
    public void Preserves_narrative_exact_pairs_and_previous_revision(int number, string remaining)
    {
        var parent = ComicPanelMoveTests.Draft();
        var draft = Assert.IsType<ComicStoryDraft>(parent.RemovePanel(number));
        Assert.Equal((parent.Title, parent.Narrative, parent.Continuity),
            (draft.Title, draft.Narrative, draft.Continuity));
        Assert.Equal(new[] { 1, 2 }, draft.Panels.Select(panel => panel.Number));
        Assert.Equal("ABC", string.Concat(parent.Panels.Select(panel => panel.Caption)));
        Assert.Equal(remaining, string.Concat(draft.Panels.Select(panel => panel.Caption)));
        Assert.Equal(remaining.Select(character => "Picture " + character + "."), draft.Panels.Select(panel => panel.ImagePrompt));
        Assert.NotSame(parent.Panels, draft.Panels);
        Assert.True(draft.IsValid(2));
    }

    [Fact]
    public void The_only_permitted_count_change_is_an_exact_removal_or_its_inverse()
    {
        var parent = ComicPanelMoveTests.Draft();
        var removal = Assert.IsType<ComicStoryDraft>(parent.RemovePanel(2));
        Assert.True(ComicDraftRevisionShape.Matches(parent, removal));
        Assert.True(ComicDraftRevisionShape.Matches(removal, parent));
        Assert.False(ComicDraftRevisionShape.Matches(parent, removal with { Narrative = "A different story." }));
        Assert.False(ComicDraftRevisionShape.Matches(parent, removal with {
            Panels = [removal.Panels[0] with { Caption = "Different caption." }, removal.Panels[1]] }));
        Assert.False(ComicDraftRevisionShape.Matches(parent, removal with { Panels = [removal.Panels[0]] }));
    }

    [Fact]
    public void Invalid_position_or_single_remaining_panel_cannot_be_removed()
    {
        var parent = ComicPanelMoveTests.Draft();
        Assert.Null(parent.RemovePanel(0));
        Assert.Null(parent.RemovePanel(4));
        Assert.Null((parent with { Panels = [parent.Panels[0]] }).RemovePanel(1));
        Assert.Null((parent with { Panels = parent.Panels.Reverse().ToArray() }).RemovePanel(1));
    }
}
