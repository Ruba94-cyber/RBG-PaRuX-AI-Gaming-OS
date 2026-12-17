using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MusicWorkflowTextTests
{
    [Theory]
    [InlineData(false, 1, "🎵")]
    [InlineData(true, 1, "𠮷")]
    [InlineData(false, 2, "🎵")]
    [InlineData(true, 2, "𠮷")]
    [InlineData(false, 0, "🎵")]
    [InlineData(true, 0, "𠮷")]
    public void Workflow_json_omits_a_scalar_only_when_it_exceeds_the_existing_utf16_limit(
        bool lyrics, int unitsAvailable, string supplementary)
    {
        int limit = lyrics ? MusicWorkflow.MaxLyricsLength : MusicWorkflow.MaxTagsLength;
        string prefix = new('x', limit - unitsAvailable);
        string source = prefix + supplementary + "tail";
        var request = new MusicGenerateRequest
        {
            Prompt = lyrics ? "fixture music" : source,
            Lyrics = lyrics ? source : string.Empty
        };

        using JsonDocument wire = JsonDocument.Parse(
            MusicWorkflow.Build(request, 5, MusicWorkflow.CheckpointFileName).ToJsonString());
        JsonElement encoder = wire.RootElement.GetProperty("prompt").GetProperty("94").GetProperty("inputs");
        string expected = unitsAvailable >= supplementary.Length ? prefix + supplementary : prefix;
        Assert.Equal(expected, encoder.GetProperty(lyrics ? "lyrics" : "tags").GetString());
        Assert.Equal(lyrics ? "fixture music" : "[Instrumental]",
            encoder.GetProperty(lyrics ? "tags" : "lyrics").GetString());
    }

    [Fact]
    public void Workflow_keeps_complete_supplementary_lyrics_and_style_below_the_cap()
    {
        var request = new MusicGenerateRequest { Prompt = "  strings 🎻  ", Lyrics = "  [Verse]\n𠮷 🎶  " };
        using JsonDocument wire = JsonDocument.Parse(
            MusicWorkflow.Build(request, 5, MusicWorkflow.CheckpointFileName).ToJsonString());
        JsonElement encoder = wire.RootElement.GetProperty("prompt").GetProperty("94").GetProperty("inputs");
        Assert.Equal("strings 🎻", encoder.GetProperty("tags").GetString());
        Assert.Equal("[Verse]\n𠮷 🎶", encoder.GetProperty("lyrics").GetString());
    }
}
