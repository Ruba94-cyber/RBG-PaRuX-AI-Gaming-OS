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
        Assert.False(command.RequireSavedCharacter);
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

    [Theory]
    [InlineData("Using the same saved character, update the text of comic panel 2: Luma returns. | Blue scarf.", true, 2)]
    [InlineData("Con lo stesso personaggio salvato, aggiorna il testo della vignetta 2 del fumetto: Luma ritorna. | Sciarpa blu.", true, 2)]
    [InlineData("Using the same saved character, update the text of comic panel 2: No separator", false, 0)]
    [InlineData("Using the same saved character, update the text of comic panel 02: Caption | Image", false, 0)]
    [InlineData("Con lo stesso personaggio salvato, aggiorna il testo della vignetta 2: Testo | Immagine", false, 0)]
    public void Same_saved_character_is_an_exact_literal_pair_modifier(string text, bool valid, int number)
    {
        ComicStoryCommand direct = Assert.IsType<ComicStoryCommand>(ComicStoryChat.ParseLiteralPanelPair(text));
        Assert.Equal(direct, ComicStoryChat.Parse(text));
        Assert.True(direct.RequireSavedCharacter);
        Assert.True(direct.RevisesSavedDraft);
        Assert.False(direct.RevisesText);
        Assert.False(direct.Discuss);
        Assert.Equal(valid, direct.Valid);
        Assert.Equal(number, direct.Count);
    }

    [Theory]
    [InlineData("Using the same saved character, write a new episode.")]
    [InlineData("What does ‘Using the same saved character, update the text of comic panel 2’ do?")]
    [InlineData("Con lo stesso personaggio salvato, descrivimi gli abiti.")]
    public void Other_conversation_does_not_inherit_the_modifier(string text) => Assert.Null(ComicStoryChat.Parse(text));

    [Theory]
    [InlineData(true, "saved-image", "saved-digest", 2, true, true)]
    [InlineData(false, "saved-image", "saved-digest", 2, false, false)]
    [InlineData(true, "other-image", "saved-digest", 2, false, false)]
    [InlineData(true, "saved-image", "new-digest", 2, false, false)]
    [InlineData(true, null, null, 2, false, false)]
    [InlineData(true, "saved-image", "saved-digest", 3, true, false)]
    public void Exact_character_admission_changes_only_the_selected_text_or_produces_no_revision(
        bool hasPin, string? selectedId, string? selectedDigest, int number, bool matches, bool edits)
    {
        var before = new PaRuX.Contracts.ComicStoryDraft("Luma", "Luma arrives.", "Blue scarf.",
            [new(1, "First.", "Luma at sea."), new(2, "Second.", "Luma at the lighthouse.")]);
        var oldPanels = before.Panels.ToArray();
        var result = ComicStoryChat.EditPanelWithSavedCharacter(before, number, "Back again.", "Luma at the harbor.",
            hasPin, selectedId, selectedDigest, "saved-image", "saved-digest", out bool actualMatch);
        Assert.Equal(matches, actualMatch);
        Assert.Equal(oldPanels, before.Panels);
        if (!edits)
        {
            Assert.Null(result);
            return;
        }

        Assert.NotNull(result);
        Assert.Equal(before.Title, result.Title);
        Assert.Equal(before.Narrative, result.Narrative);
        Assert.Equal(before.Continuity, result.Continuity);
        Assert.Same(before.Panels[0], result.Panels[0]);
        Assert.Equal(new PaRuX.Contracts.ComicStoryPanel(2, "Back again.", "Luma at the harbor."), result.Panels[1]);
    }

    [Fact]
    public void Overlong_pair_refuses_even_if_its_other_field_is_valid()
    {
        string caption = new('a', 281);
        string prompt = new('b', 361);
        Assert.False(ComicStoryChat.Parse("Update the text of comic panel 1: " + caption + " | Valid image.")!.Valid);
        Assert.False(ComicStoryChat.Parse("Update the text of comic panel 1: Valid caption. | " + prompt)!.Valid);
    }
}
