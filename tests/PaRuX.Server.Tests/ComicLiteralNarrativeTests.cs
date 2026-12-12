using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicLiteralNarrativeTests
{
    [Theory]
    [InlineData("Replace the comic story text: The moon went out.", "The moon went out.")]
    [InlineData("Sostituisci il racconto del fumetto: Il faro si spense.", "Il faro si spense.")]
    public void Literal_narrative_is_a_local_revision_not_an_inference_request(string input, string value)
    {
        var command = ComicStoryChat.Parse(input);
        Assert.NotNull(command);
        Assert.True(command.Valid);
        Assert.Equal(value, command.Text);
        Assert.False(command.RevisesText);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.Discuss);
    }

    [Theory]
    [InlineData("Replace the comic story text")]
    [InlineData("Sostituisci il racconto del fumetto:")]
    [InlineData("Replace the comic story text: ?!")]
    [InlineData("Replace the comic story text: A paragraph.\nAnother.")]
    public void Recognized_malformed_literal_commands_cannot_fall_through(string input)
    {
        var command = ComicStoryChat.Parse(input);
        Assert.NotNull(command);
        Assert.False(command.Valid);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.RevisesText);
    }

    [Fact]
    public void Literal_replacement_preserves_the_existing_narrative_bound()
    {
        const string prefix = "Replace the comic story text: ";
        string prose = new('A', ComicStoryDraft.MaximumNarrativeLength);
        Assert.True(ComicStoryChat.Parse(prefix + prose)!.Valid);
        Assert.False(ComicStoryChat.Parse(prefix + prose + "A")!.Valid);
    }
}
