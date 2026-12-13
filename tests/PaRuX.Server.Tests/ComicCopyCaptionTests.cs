using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicCopyCaptionTests
{

    [Theory]
    [InlineData("Copy the caption from comic panel 2 to panel 3.")]
    [InlineData("Copia la didascalia della vignetta 2 del fumetto nella vignetta 3")]
    public void Exact_bilingual_copy_is_a_local_literal_edit(string input)
    {
        ComicStoryCommand command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.True(command.Valid && command.EditsPanels && command.RevisesSavedDraft);
        Assert.False(command.RevisesText || command.Discuss);
        Assert.Equal(2, command.Count);
        Assert.Equal(3, command.CopyCaptionTo);
    }

    [Theory]
    [InlineData("Copy the caption from comic panel")]
    [InlineData("Copy the caption from comic panel 3 to panel 3")]
    [InlineData("Copy the caption from comic panel 3 to panel 13")]
    [InlineData("Copy the caption from comic panel 2 to panel 3 and publish")]
    [InlineData("Copia la didascalia della vignetta 0 del fumetto nella vignetta 3")]
    public void Invalid_explicit_copy_does_not_fall_through_to_inference(string input)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(input));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels);
    }

    [Theory]
    [InlineData("How can I copy the caption from comic panel 2 to panel 3?")]
    [InlineData("Copia la didascalia della vignetta nella presentazione")]
    public void General_chat_is_not_claimed(string input) => Assert.Null(ComicStoryChat.Parse(input));

    [Fact]
    public void Copy_reuses_only_caption_without_mutating_current_draft()
    {
        var draft = ComicPanelMoveTests.Draft();
        var updated = Assert.IsType<ComicStoryDraft>(draft.CopyPanelCaption(2, 3));
        Assert.Equal((draft.Title, draft.Continuity, draft.Narrative), (updated.Title, updated.Continuity, updated.Narrative));
        Assert.Equal(draft.Panels.Select(p => p.ImagePrompt), updated.Panels.Select(p => p.ImagePrompt));
        Assert.Equal("ABC", string.Concat(draft.Panels.Select(p => p.Caption)));
        Assert.Equal("ABB", string.Concat(updated.Panels.Select(p => p.Caption)));
        Assert.Same(draft.Panels[0], updated.Panels[0]);
        Assert.Same(draft.Panels[1], updated.Panels[1]);
        Assert.Null(updated.CopyPanelCaption(2, 3));
    }

    [Fact]
    public void Out_of_bounds_or_stale_parent_shape_are_refused()
    {
        var draft = ComicPanelMoveTests.Draft();
        Assert.Null(draft.CopyPanelCaption(0, 1));
        Assert.Null(draft.CopyPanelCaption(1, 4));
        Assert.Null(draft.CopyPanelCaption(2, 2));
        Assert.Null((draft with { Panels = draft.Panels.Reverse().ToArray() }).CopyPanelCaption(2, 3));
    }
}
