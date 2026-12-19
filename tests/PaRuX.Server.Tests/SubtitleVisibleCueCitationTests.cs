using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SubtitleVisibleCueCitationTests
{
    [Theory]
    [InlineData("fixture.vtt", "WEBVTT\n\n", '.', "<i></i>")]
    [InlineData("fixture.srt", "", ',', "{\\an8}")]
    public void Empty_and_formatting_only_cues_do_not_extend_an_indexed_range(
        string name, string header, char separator, string markup)
    {
        string Cue(int second, string text) =>
            $"00:00:{second:00}{separator}000 --> 00:00:{second + 1:00}{separator}000\n{text}\n\n";
        var document = Read(name, header + Cue(1, "") + Cue(3, markup) +
            Cue(10, "Visible one") + Cue(12, markup) + Cue(15, "Visible two") +
            Cue(20, markup) + Cue(25, ""));
        var visible = Assert.Single(document.Segments);
        Assert.Contains("Visible one", visible.Text);
        Assert.Contains("Visible two", visible.Text);
        Assert.Equal("00:00:10.000 --> 00:00:16.000", visible.Position.Heading);
    }

    [Fact]
    public void An_empty_cue_after_the_batch_threshold_cannot_anchor_the_next_block()
    {
        var document = Read("fixture.vtt",
            "WEBVTT\n\n00:01.000 --> 00:02.000\n" + new string('W', 140) +
            "\n\n00:03.000 --> 00:04.000\n<i></i>\n\n00:05.000 --> 00:06.000\nVisible\n",
            ExtractionLimits.Default with { SegmentCharacters = 256 });
        Assert.Equal(new[] { "00:00:01.000 --> 00:00:02.000", "00:00:05.000 --> 00:00:06.000" },
            document.Segments.Select(segment => segment.Position.Heading).ToArray());
    }

    [Fact]
    public void Visible_subtitle_text_and_batched_range_remain_unchanged()
    {
        var document = Read("fixture.srt",
            "1\n00:00:01,000 --> 00:00:03,000\n<i>Hello</i> there\n\n2\n00:00:04,000 --> 00:00:06,500\nSecond line\n");
        Assert.Equal("00:00:01.000 --> 00:00:06.500", Assert.Single(document.Segments).Position.Heading);
        Assert.Contains("Hello there", document.FullText);
        Assert.DoesNotContain("<i>", document.FullText);
    }

    private static ExtractedDocument Read(string name, string text, ExtractionLimits? limits = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var extractor = new SubtitleExtractor();
        var sink = new ExtractionSink(limits ?? ExtractionLimits.Default, default);
        extractor.Read(stream, name, sink);
        return sink.Build(name, extractor.Name);
    }
}
