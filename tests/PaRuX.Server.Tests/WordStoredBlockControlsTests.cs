using System.Text;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WordStoredBlockControlsTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-word-controls-");
    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public void Stored_blocks_keep_physical_order_heading_offsets_and_complete_table_rows()
    {
        string path = Write(
            Paragraph("First", 0) +
            Control(Paragraph("Nested", 2) + Paragraph("One")
                + Control("<w:tbl><w:tr><w:tc>" + Paragraph("Two") + "</w:tc><w:tc>" + Paragraph("Three")
                    + "</w:tc></w:tr></w:tbl>", "<w:alias w:val='unindexed alias'/>"))
            + Paragraph("Four") + Paragraph("Final", 0));

        var result = Extract(path);
        Assert.Equal("First\nNested\nOne\nTwo\tThree\nFour\nFinal", result.FullText);
        Assert.Equal(new[] { "First", "First > Nested", "Final" }, result.Segments.Select(segment => segment.Position.Heading));
        Assert.Equal(new long[] { 0, 6, 32 }, result.Segments.Select(segment => segment.Position.CharOffset));
        Assert.False(result.Truncated);
    }

    [Fact]
    public void Placeholder_duplicate_and_unknown_wrappers_are_omitted_and_saved_bound_text_is_read_without_resolving_it()
    {
        string path = Write(
            Paragraph("Start") +
            Control(Paragraph("template example"), "<w:showingPlcHdr/>") +
            "<w:sdt><w:sdtContent>" + Paragraph("ambiguous first") + "</w:sdtContent><w:sdtContent>"
                + Paragraph("ambiguous second") + "</w:sdtContent></w:sdt>" +
            "<w:sdt><w:sdtPr/><w:sdtPr/><w:sdtContent>" + Paragraph("ambiguous metadata") + "</w:sdtContent></w:sdt>" +
            "<w:sdt><w:customXml><w:sdtContent>" + Paragraph("unknown nested") + "</w:sdtContent></w:customXml></w:sdt>" +
            Control("<w:p><w:r><w:t>Stored </w:t></w:r><w:r><w:rPr><w:vanish/></w:rPr><w:t>hidden </w:t></w:r>"
                + "<w:del w:id='2'><w:r><w:delText>deleted </w:delText></w:r></w:del>"
                + "<w:r><w:t>review</w:t></w:r></w:p>",
                "<w:dataBinding w:xpath='/not-indexed' w:storeItemID='{C559F8BB-B90F-4FAF-ABA7-F078C8B558AB}'/>")
            + Paragraph("End"));
        Assert.Equal("Start\nStored review\nEnd", Extract(path).FullText);
    }

    [Fact]
    public void Block_depth_and_text_budget_do_not_hide_following_siblings_or_admit_partial_blocks()
    {
        string deepest = Paragraph("too deep");
        for (int i = 0; i < 17; i++) deepest = Control(deepest);
        string path = Write(deepest + Control(Paragraph("visible")) + Paragraph("not within budget"));
        Assert.Equal("visible\nnot within budget", Extract(path).FullText);
        var capped = Extract(path, new ExtractionLimits(MaxCharacters: 10));
        Assert.Equal("visible", capped.FullText);
        Assert.True(capped.Truncated);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => new WordExtractor().Extract(path, ExtractionLimits.Default, cancel.Token));
    }

    [Fact]
    public void Standalone_document_without_controls_keeps_exact_projection_and_tag()
    {
        var result = Extract(Write(Paragraph("Heading", 0) + Paragraph("Body")));
        Assert.Equal("docx-style-outlines-v5", result.Extractor);
        var only = Assert.Single(result.Segments);
        Assert.Equal("Heading", only.Position.Heading);
        Assert.Equal("Heading\nBody", only.Text);
        Assert.Equal(0, only.Position.CharOffset);
    }

    private static ExtractedDocument Extract(string path, ExtractionLimits? limits = null) =>
        new WordExtractor().Extract(path, limits ?? ExtractionLimits.Default, default);

    private string Write(string body)
    {
        string path = Path.Combine(_fixture.FullName, Guid.NewGuid().ToString("N") + ".docx");
        using var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var part = doc.AddMainDocumentPart();
        using var xml = new MemoryStream(Encoding.UTF8.GetBytes($"<w:document xmlns:w='{WordNamespace}'><w:body>{body}</w:body></w:document>"));
        part.FeedData(xml);
        return path;
    }

    private static string Control(string body, string properties = "") =>
        "<w:sdt><w:sdtPr>" + properties + "</w:sdtPr><w:sdtContent>" + body + "</w:sdtContent></w:sdt>";

    private static string Paragraph(string text, int outline = -1) =>
        "<w:p>" + (outline < 0 ? "" : $"<w:pPr><w:outlineLvl w:val='{outline}'/></w:pPr>")
        + "<w:r><w:t>" + text + "</w:t></w:r></w:p>";

    public void Dispose() => _fixture.Delete(recursive: true);
}
