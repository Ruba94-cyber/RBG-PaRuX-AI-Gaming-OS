using PaRuX.Contracts;
using PaRuX.Services;

using Xunit;
namespace PaRuX.Server.Tests;

public sealed class ComicSwapCaptionsTests
{
    [Theory]
    [InlineData("Swap captions for comic panels 3 and 1.")]
    [InlineData("Scambia le didascalie delle vignette 3 e 1 del fumetto")]
    public void Normal_chat_command_swaps_only_literal_captions(string input)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.Valid && command.EditsPanels && command.RevisesSavedDraft && command.SwapOnlyCaptions);
        Assert.False(command.SwapOnlyImagePrompts || command.Discuss);
        var draft = ComicPanelMoveTests.Draft();
        var updated = Assert.IsType<ComicStoryDraft>(draft.SwapPanelCaptions(command.Count, command.SwapPanelWith!.Value));
        Assert.Equal("CBA", string.Concat(updated.Panels.Select(p => p.Caption)));
        Assert.Equal("ABC", string.Concat(draft.Panels.Select(p => p.Caption)));
        Assert.Equal(draft.Panels.Select(p => (p.Number, p.ImagePrompt)), updated.Panels.Select(p => (p.Number, p.ImagePrompt)));
        Assert.Equal((draft.Title, draft.Narrative, draft.Continuity), (updated.Title, updated.Narrative, updated.Continuity));
        Assert.Same(draft.Panels[1], updated.Panels[1]);
    }

    [Theory]
    [InlineData("Swap captions for comic panels")]
    [InlineData("Swap captions for comic panels 1 and 1")]
    [InlineData("Swap captions for comic panels 1 and 13")]
    [InlineData("Swap captions for comic panels 1 and 2 then render")]
    public void An_invalid_explicit_edit_cannot_fall_through(string input)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels && command.SwapOnlyCaptions);
    }

    [Fact]
    public void General_chat_and_invalid_drafts_are_unchanged()
    {
        Assert.Null(ComicStoryChat.Parse("How do I swap captions for comic panels 1 and 2?"));
        var draft = ComicPanelMoveTests.Draft();
        Assert.Null(draft.SwapPanelCaptions(1, 4));
        Assert.Null(draft.SwapPanelCaptions(2, 2));
        Assert.Null(draft.CopyPanelCaption(1, 2)!.SwapPanelCaptions(1, 2));
        Assert.Null((draft with { Panels = draft.Panels.Reverse().ToArray() }).SwapPanelCaptions(1, 2));
    }
}
