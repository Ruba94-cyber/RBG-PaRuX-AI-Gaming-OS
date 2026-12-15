using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicDirectCreationTests
{
    [Theory]
    [InlineData("Creami un fumetto su un faro in quattro vignette.", "un faro", 4)]
    [InlineData("Scrivimi un fumetto su una gatta con una vignetta?", "una gatta", 1)]
    [InlineData("Inventami un fumetto su treni in dodici vignette", "treni", 12)]
    [InlineData("Create a comic about a lighthouse with three panels.", "a lighthouse", 3)]
    [InlineData("Write me a comic about the moon in 12 images?", "the moon", 12)]
    [InlineData("Make a 3-panel comic about the moon.", "the moon", 3)]
    [InlineData("Create me a one-panel comic about a lamp in the fog.", "a lamp in the fog", 1)]
    [InlineData("Create a comic about a keeper in a tower with 2 panels.", "a keeper in a tower", 2)]
    public void Direct_requests_use_the_same_count_bound_text_draft_command(string text, string topic, int count) =>
        Assert.Equal(new ComicStoryCommand(topic, count, false, true), ComicStoryChat.Parse(text));

    [Theory]
    [InlineData("Create a 13-panel comic about the moon")]
    [InlineData("Create a 0-panel comic about the moon")]
    [InlineData("Create a 3 or 4-panel comic about the moon")]
    [InlineData("Create a 3-panel comic about the moon with 5 panels")]
    [InlineData("Create a comic about the moon with 3 panels and in 4 panels.")]
    [InlineData("Creami un fumetto su un faro con tre vignette; in quattro vignette")]
    [InlineData("Scrivimi un fumetto su una gatta")]
    [InlineData("Write me a comic about the moon in twelve or more images")]
    [InlineData("Create a comic about a lighthouse with 14 panels")]
    [InlineData("Creami un fumetto su una gatta con tre vignette e pubblicalo")]
    [InlineData("Create a comic about a light\0house with 3 panels")]
    [InlineData("Make a 2-panel comic about")]
    public void Invalid_explicit_requests_do_not_fall_through_to_an_ordinary_turn(string request)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(request));
        Assert.False(command.Valid);
    }

    [Theory]
    [InlineData("What is a three-panel comic about the moon?")]
    [InlineData("Write a story about a three-panel comic about the moon.")]
    [InlineData("Write an article about how to create a comic about the moon with 3 panels.")]
    [InlineData("Parliamo di un fumetto su un faro in quattro vignette.")]
    [InlineData("Crea un fumetto digitale su un faro.")]
    public void Ordinary_mentions_are_not_reclassified(string request) => Assert.Null(ComicStoryChat.Parse(request));
}
