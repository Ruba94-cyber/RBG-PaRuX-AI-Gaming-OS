using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HtmlRawElementCitationTests
{
    [Theory]
    [InlineData("script", "scripture", "SCRIPT")]
    [InlineData("style", "stylesheet", "style")]
    public void Longer_tag_names_do_not_end_ignored_content_or_change_citations(
        string element, string longer, string exactClose)
    {
        string html = $"<h1>Overview</h1><{element}>example = '</{longer}><h2>Example label</h2>example prose';</{exactClose} >"
            + "<p>Expected visible detail.</p><h2>Schedule</h2><p>Visible schedule.</p>";
        var document = Read(html);
        Assert.DoesNotContain("Example label", document.FullText);
        Assert.DoesNotContain("example prose", document.FullText);
        Assert.Equal("Overview", Assert.Single(document.Segments.Where(
            s => s.Text.Contains("Expected visible detail.", StringComparison.Ordinal))).Position.Heading);
        Assert.Equal("Overview > Schedule", Assert.Single(document.Segments.Where(
            s => s.Text.Contains("Visible schedule.", StringComparison.Ordinal))).Position.Heading);
    }

    [Fact]
    public void Exact_close_recovers_visible_text_after_multiple_unrelated_tag_names()
    {
        var document = Read("<h1>Summary</h1><style>example '</stylesheet></style-other>'</style><p>Visible text</p>");
        Assert.DoesNotContain("example", document.FullText);
        Assert.Equal("Summary", Assert.Single(document.Segments.Where(
            s => s.Text.Contains("Visible text", StringComparison.Ordinal))).Position.Heading);
    }

    private static ExtractedDocument Read(string html)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(html));
        var extractor = new HtmlExtractor();
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        extractor.Read(stream, "fixture.html", sink);
        return sink.Build("fixture.html", extractor.Name);
    }
}
