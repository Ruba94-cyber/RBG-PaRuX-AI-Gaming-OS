using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelSwapTests
{
    [Theory]
    [InlineData("Swap comic panels 1 and 3.")]
    [InlineData("Scambia le vignette 1 e 3 del fumetto")]
    [InlineData("SWAP COMIC PANELS 1 AND 3")]
    public void Explicit_swap_is_a_literal_revision(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.Equal(1, command.Count);
        Assert.Equal(3, command.SwapPanelWith);
        Assert.True(command.Valid && command.EditsPanels && command.RevisesSavedDraft);
        Assert.False(command.RevisesText || command.Discuss);
    }

    [Theory]
    [InlineData("Swap comic panels")]
    [InlineData("Swap comic panels 1 and 1")]
    [InlineData("Swap comic panels 1 and 13")]
    [InlineData("Swap comic panels 0 and 3")]
    [InlineData("Swap comic panels 1 and 3 then publish")]
    [InlineData("Scambia le vignette 1 e 0 del fumetto")]
    public void Malformed_explicit_swap_cannot_fall_through_to_inference(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels);
    }

    [Theory]
    [InlineData("How do I swap comic panels?")]
    [InlineData("Swap storyboard scenes 1 and 3")]
    [InlineData("Scambia le vignette sul sito")]
    public void Other_requests_are_not_claimed(string text) => Assert.Null(ComicStoryChat.Parse(text));

    [Fact]
    public void Swap_exchanges_only_the_exact_pairs_without_shifting_intervening_panels()
    {
        var parent = ComicPanelMoveTests.Draft();
        var draft = Assert.IsType<ComicStoryDraft>(parent.SwapPanels(1, 3));
        Assert.Equal((parent.Title, parent.Continuity, parent.Narrative), (draft.Title, draft.Continuity, draft.Narrative));
        Assert.Equal(new[] { 1, 2, 3 }, draft.Panels.Select(panel => panel.Number));
        Assert.Equal("CBA", string.Concat(draft.Panels.Select(panel => panel.Caption)));
        Assert.Equal(new[] { "Picture C.", "Picture B.", "Picture A." }, draft.Panels.Select(panel => panel.ImagePrompt));
        Assert.Same(parent.Panels[1], draft.Panels[1]);
        Assert.Equal("ABC", string.Concat(parent.Panels.Select(panel => panel.Caption)));
        Assert.Equal(parent.Panels, draft.SwapPanels(1, 3)!.Panels);
    }

    [Fact]
    public void Invalid_ordinals_or_parent_shape_do_not_create_a_revision()
    {
        var parent = ComicPanelMoveTests.Draft();
        Assert.Null(parent.SwapPanels(1, 1));
        Assert.Null(parent.SwapPanels(1, 4));
        Assert.Null(parent.SwapPanels(0, 3));
        Assert.Null((parent with { Panels = parent.Panels.Reverse().ToArray() }).SwapPanels(1, 3));
    }
}

public sealed class ComicPanelImageSwapTests
{
    [Theory]
    [InlineData("Swap image descriptions for comic panels 1 and 3.")]
    [InlineData("Scambia le descrizioni delle vignette 1 e 3 del fumetto")]
    public void Exact_bilingual_description_swap_is_a_literal_revision(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.Valid && command.EditsPanels && command.RevisesSavedDraft);
        Assert.False(command.RevisesText || command.Discuss);
        Assert.True(command.SwapOnlyImagePrompts);
        Assert.Equal(1, command.Count);
        Assert.Equal(3, command.SwapPanelWith);
    }

    [Theory]
    [InlineData("Swap image descriptions for comic panels 2 and 2")]
    [InlineData("Swap image descriptions for comic panels 1 and 13")]
    [InlineData("Swap image descriptions for comic panels 1 and 3 then publish")]
    [InlineData("Scambia le descrizioni delle vignette 1 e 0 del fumetto")]
    public void Malformed_explicit_description_swap_does_not_fall_through(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels);
    }

    [Fact]
    public void General_chat_is_not_claimed()
    {
        Assert.Null(ComicStoryChat.Parse("How do I swap image descriptions for comic panels?"));
        Assert.Null(ComicStoryChat.Parse("Scambia le descrizioni delle vignette della presentazione"));
    }

    [Fact]
    public void Description_swap_keeps_dialogue_and_unrelated_panel()
    {
        var operation = typeof(ComicStoryDraft).GetMethod("SwapPanelImagePrompts", new[] { typeof(int), typeof(int) });
        Assert.NotNull(operation);
        var parent = ComicPanelMoveTests.Draft();
        var updated = Assert.IsType<ComicStoryDraft>(operation.Invoke(parent, new object[] { 1, 3 }));
        Assert.Equal((parent.Title, parent.Continuity, parent.Narrative), (updated.Title, updated.Continuity, updated.Narrative));
        Assert.Equal("ABC", string.Concat(updated.Panels.Select(panel => panel.Caption)));
        Assert.Equal(new[] { 1, 2, 3 }, updated.Panels.Select(panel => panel.Number));
        Assert.Equal(new[] { "Picture C.", "Picture B.", "Picture A." }, updated.Panels.Select(panel => panel.ImagePrompt));
        Assert.True(updated.IsValid(3));
        Assert.Same(parent.Panels[1], updated.Panels[1]);
        Assert.Equal("Picture A.", parent.Panels[0].ImagePrompt);
        Assert.Null(operation.Invoke(parent, new object[] { 1, 1 }));
        Assert.Null(operation.Invoke(parent, new object[] { 1, 4 }));
    }
}
