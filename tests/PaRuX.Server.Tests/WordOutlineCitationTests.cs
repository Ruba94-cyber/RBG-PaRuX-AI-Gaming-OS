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

    private static W.Paragraph Paragraph(string text, string? style = null, int? outline = null)
    {
        var properties = new W.ParagraphProperties();
        if (style is not null) properties.ParagraphStyleId = new W.ParagraphStyleId { Val = style };
        if (outline.HasValue) properties.OutlineLevel = new W.OutlineLevel { Val = outline.Value };
        return new W.Paragraph(properties, new W.Run(new W.Text(text)));
    }
}
