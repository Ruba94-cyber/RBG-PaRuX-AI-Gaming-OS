using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MusicLyricsIntentTests
{
    [Theory]
    [InlineData("Create a beat with lyrics.")]
    [InlineData("A summer soundtrack with sung vocals")]
    [InlineData("Generate a lo-fi track with singing")]
    [InlineData("Write original lyrics for a hip-hop beat.")]
    [InlineData("Create a soundtrack with lyrics about leaving home.")]
    [InlineData("Crea una colonna sonora con testo cantato.")]
    [InlineData("Una base musicale con voce cantata")]
    [InlineData("Scrivi un testo per un beat.")]
    [InlineData("Componi un brano ambient con canto!")]
    [InlineData("Crea una colonna sonora con testo.")]
    public void An_explicit_sung_request_is_not_overridden_by_the_style(string prompt) =>
        Assert.True(MusicLyrics.WantsLyrics(prompt));

    [Theory]
    [InlineData("A lo-fi beat")]
    [InlineData("Una colonna sonora")]
    [InlineData("Create an instrumental soundtrack with lyrics.")]
    [InlineData("Crea una base musicale strumentale con voce cantata.")]
    [InlineData("Create a beat with lyrics without vocals.")]
    [InlineData("Crea una colonna sonora con testo cantato ma senza voce.")]
    [InlineData("Create a soundtrack not with lyrics.")]
    [InlineData("Crea una colonna sonora non con testo cantato.")]
    [InlineData("“Create a beat with lyrics.”")]
    [InlineData("Crea un beat con ‘testo cantato’.")]
    [InlineData("Create a beat with lyrics only in the title.")]
    [InlineData("Write lyrics for a soundtrack only if requested.")]
    [InlineData("Crea una colonna sonora con testo cantato?")]
    [InlineData("Make a beat with lyricsmode.")]
    [InlineData("Crea un beat con testocantato.")]
    [InlineData("A discussion of a beat with lyrics.")]
    [InlineData("Create a review of a beat with lyrics.")]
    [InlineData("Una descrizione di una colonna sonora con testo cantato.")]
    [InlineData("Create a beat\nwith lyrics.")]
    public void Instrumental_or_ambiguous_requests_keep_the_existing_instrumental_default(string prompt) =>
        Assert.False(MusicLyrics.WantsLyrics(prompt));

    [Theory]
    [InlineData("A song about the ocean", true)]
    [InlineData("Una canzone sul mare", true)]
    [InlineData("   ", false)]
    public void Prompts_without_a_generic_style_keep_their_existing_default(string prompt, bool expected) =>
        Assert.Equal(expected, MusicLyrics.WantsLyrics(prompt));
}
