using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicNaturalPanelPairTests
{
    [Theory]
    [InlineData("Update the text of comic panel 2: Luma returns. | Luma wears the blue scarf.", 2, "Luma returns.")]
    [InlineData("Aggiorna il testo della vignetta 12 del fumetto: Luma arriva. | La sciarpa di Luma.", 12, "Luma arriva.")]
    public void Natural_pair_words_select_one_literal_text_only_revision(string text, int ordinal, string caption)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.Valid);
        Assert.True(command.EditsPanels);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.RevisesText);
        Assert.False(command.Discuss);
        Assert.Equal(ordinal, command.Count);
        Assert.Equal(caption, command.Text);
    }

    [Theory]
    [InlineData("Update the text of comic panel")]
    [InlineData("Update the text of comic panel: Name | Blue scarf")]
    [InlineData("Update the text of comic panel 02: Name | Blue scarf")]
    [InlineData("Update the text of comic panel 13: Name | Blue scarf")]
    [InlineData("Update the text of comic panel 2: Only a caption.")]
    [InlineData("Update the text of comic panel 2: Captain Luma | ")]
    [InlineData("Update the text of comic panel 2: | Blue scarf")]
    [InlineData("Update the text of comic panel 2: A | B | C")]
    [InlineData("Update the text of comic panel 2: First\nsecond | Blue scarf")]
    [InlineData("Aggiorna il testo della vignetta 2 del fumetto: Luma\u2028ritorna | Sciarpa")]
    public void Malformed_explicit_pairs_stay_local_invalid_edits_and_cannot_fall_back(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.RevisesSavedDraft);
        Assert.True(command.EditsPanels);
        Assert.False(command.Valid);
        Assert.False(command.RevisesText);
    }

    [Theory]
    [InlineData("How can I update the text of comic panel 2: Name | Blue scarf?")]
    [InlineData("Explain “Update the text of comic panel 2: Name | Blue scarf”")]
    [InlineData("Update the text of comic panels summary")]
    [InlineData("Aggiorna il testo della vignetta di un manuale")]
    public void Questions_and_unrelated_requests_are_not_captured(string text) => Assert.Null(ComicStoryChat.Parse(text));

    [Fact]
    public void Overlong_pair_refuses_even_if_its_other_field_is_valid()
    {
        string caption = new('a', 281);
        string prompt = new('b', 361);
        Assert.False(ComicStoryChat.Parse("Update the text of comic panel 1: " + caption + " | Valid image.")!.Valid);
        Assert.False(ComicStoryChat.Parse("Update the text of comic panel 1: Valid caption. | " + prompt)!.Valid);
    }
}
