using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryTopicTests
{
    [Theory]
    [InlineData("Create a story about a fox in a library with four comic panels.", "a fox in a library", 4)]
    [InlineData("Write me a story about a train with a broken engine in 5 comic images", "a train with a broken engine", 5)]
    [InlineData("Creami una storia su un cane con un cappello in tre immagini a fumetto", "un cane con un cappello", 3)]
    [InlineData("Scrivimi una storia su un faro in una baia con 12 vignette", "un faro in una baia", 12)]
    [InlineData("Inventa una storia su una balena con il suo piccolo con un’immagine a fumetto.", "una balena con il suo piccolo", 1)]
    [InlineData("Crea una storia su un faro con tre immagini a fumetto", "un faro", 3)]
    [InlineData("Make a story about a train with 2 comic images", "a train", 2)]
    [InlineData("Create a story about a shop with comic panels on the wall with four comic panels", "a shop with comic panels on the wall", 4)]
    public void The_final_panel_clause_does_not_consume_the_subject(string request, string subject, int count) =>
        Assert.Equal(new ComicStoryCommand(subject, count, false, true), ComicStoryChat.Parse(request));

    [Theory]
    [InlineData("Write a story about a fox in a library with two or three comic panels")]
    [InlineData("Crea una storia su un faro in una baia con 13 vignette")]
    [InlineData("Creami una storia su un cane con un cappello in tre immagini a fumetto e pubblicala")]
    [InlineData("Create a story about a fox with 3 comic panels with 4 comic panels")]
    [InlineData("Create a story about a fox in three comic panels and with 4 comic panels")]
    [InlineData("Creami una storia su un cane con tre vignette in quattro vignette")]
    [InlineData("Crea una storia su un cane con tre immagini a fumetto e con quattro vignette")]
    [InlineData("Create a story about a fox with 3 comic panels, with 4 comic panels")]
    public void Ambiguous_unsupported_or_nonterminal_count_cannot_start_a_comic(string request) =>
        Assert.False(Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(request)).Valid);
}
