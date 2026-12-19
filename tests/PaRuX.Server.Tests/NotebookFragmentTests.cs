using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class NotebookFragmentTests
{
    [Fact]
    public void Fragment_arrays_match_scalar_content_and_cell_citations()
    {
        var scalar = Read("""
            {"cells":[{"cell_type":"code","source":"alpha_beta\r\ngamma\n","outputs":[{"output_type":"stream","text":"detail_value"}]},
            {"cell_type":"markdown","source":"other"}]}
            """);
        var array = Read("""
            {"cells":[{"cell_type":"code","source":["alpha_","beta\r","\ngamma\n"],"outputs":[{"output_type":"stream","text":["detail_", "value"]}]},
            {"cell_type":"markdown","source":["ot","her"]}]}
            """);
        Assert.Equal(scalar.Segments.ToArray(), array.Segments.ToArray());
        Assert.Contains("alpha_beta\ngamma", array.FullText);
        Assert.Contains("detail_value", array.FullText);
        Assert.Contains(array.Segments, x => x.Position.Heading == "cell 2 (markdown)" && x.Text == "other");
    }

    [Fact]
    public void A_split_over_budget_line_preserves_the_logical_prefix_and_truncates()
    {
        var result = Read("""{"cells":[{"cell_type":"markdown","source":["012","34567890"]}]}""",
            new ExtractionLimits(MaxCharacters: 7));
        Assert.True(result.Truncated);
        Assert.Equal("012345", result.FullText);
    }

    private static ExtractedDocument Read(string json, ExtractionLimits? limits = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var extractor = new NotebookExtractor();
        var sink = new ExtractionSink(limits ?? ExtractionLimits.Default, default);
        extractor.Read(stream, "fixture.ipynb", sink);
        return sink.Build("fixture.ipynb", extractor.Name);
    }
}
