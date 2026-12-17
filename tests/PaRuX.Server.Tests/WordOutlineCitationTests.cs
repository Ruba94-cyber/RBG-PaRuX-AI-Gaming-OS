using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WordOutlineCitationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gapped_and_explicit_outline_levels_keep_word_body_under_its_actual_section(bool macroEnabled)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + (macroEnabled ? ".docm" : ".docx"));
        try
        {
            using (var document = WordprocessingDocument.Create(path,
                       macroEnabled ? WordprocessingDocumentType.MacroEnabledDocument : WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                main.Document = new W.Document(new W.Body(
                    Paragraph("Commissioning", "Heading1"),
                    Paragraph("Network", "Heading3"),
                    Paragraph("Harness impedance"),
                    Paragraph("Brake", "Heading3"),
                    Paragraph("Pedal clearance"),
                    Paragraph("Field service", "CustomOutline", 1),
                    Paragraph("Replacement checklist"),
                    Paragraph("Body with heading style", "Heading1", 9),
                    Paragraph("Check contact fit"),
                    Paragraph("Cleanup", "CustomOutline", 2),
                    Paragraph("Remove protective films")));
            }

            byte[] original = File.ReadAllBytes(path);
            ExtractedDocument result = new WordExtractor().Extract(path, ExtractionLimits.Default, default);
            Assert.Equal(DocumentTier.Structured, result.Tier);
            Assert.Equal(new[] { "Commissioning", "Commissioning > Network", "Commissioning > Brake",
                "Commissioning > Field service", "Commissioning > Field service > Cleanup" },
                result.Segments.Select(s => s.Position.Heading));
            Assert.Contains("Harness impedance", result.Segments[1].Text);
            Assert.Contains("Pedal clearance", result.Segments[2].Text);
            Assert.DoesNotContain("Harness impedance", result.Segments[2].Text);
            Assert.Contains("Body with heading style", result.Segments[3].Text);
            Assert.Contains("Check contact fit", result.Segments[3].Text);
            Assert.Contains("Remove protective films", result.Segments[4].Text);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Style_declared_and_inherited_outlines_form_exact_sections_without_overriding_direct_body(bool macroEnabled)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + (macroEnabled ? ".docm" : ".docx"));
        try
        {
            using (var document = WordprocessingDocument.Create(path,
                       macroEnabled ? WordprocessingDocumentType.MacroEnabledDocument : WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                main.AddNewPart<StyleDefinitionsPart>().Styles = new W.Styles(
                    Style("DomainTitle", 0), Style("InnerBase", 2), Style("Inner", parent: "InnerBase"),
                    Style("Override", 1, "InnerBase"), Style("BodyClone", 9, "DomainTitle"));
                main.Document = new W.Document(new W.Body(
                    Paragraph("Plant", "DomainTitle"), Paragraph("plant body"),
                    Paragraph("Harness", "Inner"), Paragraph("network limits"),
                    Paragraph("Body paragraph", "Inner", 9), Paragraph("still under harness"),
                    Paragraph("Brakes", "Override"), Paragraph("brake evidence"),
                    Paragraph("Body style", "BodyClone"), Paragraph("still under brakes"),
                    Paragraph("Direct", "BodyClone", 2), Paragraph("direct evidence")));
            }

            byte[] original = File.ReadAllBytes(path);
            var result = new WordExtractor().Extract(path, ExtractionLimits.Default, default);
            Assert.Equal(new[] { "Plant", "Plant > Harness", "Plant > Brakes", "Plant > Brakes > Direct" },
                result.Segments.Select(row => row.Position.Heading));
            Assert.Contains("still under harness", result.Segments[1].Text);
            Assert.Contains("still under brakes", result.Segments[2].Text);
            Assert.Contains("direct evidence", result.Segments[3].Text);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ambiguous_cyclic_or_nonparagraph_styles_cannot_create_a_new_saved_section()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".docx");
        try
        {
            using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                var character = Style("CharOnly", 0);
                character.Type = W.StyleValues.Character;
                main.AddNewPart<StyleDefinitionsPart>().Styles = new W.Styles(
                    Style("Heading3", 1), Style("Heading3", 2),
                    Style("CycleA", parent: "CycleB"), Style("CycleB", parent: "CycleA"), character);
                main.Document = new W.Document(new W.Body(
                    Paragraph("Root", "Heading1"), Paragraph("duplicate", "Heading3"),
                    Paragraph("cycle", "CycleA"), Paragraph("nonparagraph", "CharOnly"),
                    Paragraph("Real", "Heading2"), Paragraph("Sibling body")));
            }
            var result = new WordExtractor().Extract(path, ExtractionLimits.Default, default);
            Assert.Equal(new[] { "Root", "Root > Real" }, result.Segments.Select(row => row.Position.Heading));
            Assert.Contains("duplicate", result.Segments[0].Text);
            Assert.Contains("cycle", result.Segments[0].Text);
            Assert.Contains("nonparagraph", result.Segments[0].Text);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("oversized")]
    [InlineData("too-deep")]
    public void Unavailable_optional_styles_preserve_body_and_direct_outlines_without_inventing_headings(string mode)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".docx");
        try
        {
            using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                var part = main.AddNewPart<StyleDefinitionsPart>();
                const string open = "<w:styles xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'>";
                string xml = mode switch
                {
                    "malformed" => open + "<w:style>",
                    "oversized" => open + "<!--" + new string('x', 1024 * 1024) + "--></w:styles>",
                    _ => open + string.Concat(Enumerable.Repeat("<w:pPr>", 80))
                        + string.Concat(Enumerable.Repeat("</w:pPr>", 80)) + "</w:styles>"
                };
                using (var payload = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml)))
                    part.FeedData(payload);
                main.Document = new W.Document(new W.Body(
                    Paragraph("Conventional but unconfirmed", "Heading1"), Paragraph("retained body"),
                    Paragraph("Direct", "Heading2", 0), Paragraph("direct body")));
            }
            byte[] original = File.ReadAllBytes(path);
            var result = new WordExtractor().Extract(path, ExtractionLimits.Default, default);
            Assert.Equal(new string?[] { null, "Direct" }, result.Segments.Select(row => row.Position.Heading));
            Assert.Contains("Conventional but unconfirmed", result.Segments[0].Text);
            Assert.Contains("retained body", result.Segments[0].Text);
            Assert.Contains("direct body", result.Segments[1].Text);
            Assert.Equal(original, File.ReadAllBytes(path));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => new WordExtractor().Extract(path, ExtractionLimits.Default, cancelled.Token));
        }
        finally { File.Delete(path); }
    }

    private static W.Style Style(string id, int? outline = null, string? parent = null)
    {
        var style = new W.Style { StyleId = id, Type = W.StyleValues.Paragraph };
        if (parent is not null) style.Append(new W.BasedOn { Val = parent });
        if (outline.HasValue) style.Append(new W.StyleParagraphProperties(new W.OutlineLevel { Val = outline.Value }));
        return style;
    }

    private static W.Paragraph Paragraph(string text, string? style = null, int? outline = null)
    {
        var properties = new W.ParagraphProperties();
        if (style is not null) properties.ParagraphStyleId = new W.ParagraphStyleId { Val = style };
        if (outline.HasValue) properties.OutlineLevel = new W.OutlineLevel { Val = outline.Value };
        return new W.Paragraph(properties, new W.Run(new W.Text(text)));
    }
}
