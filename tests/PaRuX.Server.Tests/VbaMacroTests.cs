using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// VBA macros inside Office files. Real files come from Apache POI's public test corpus (Apache-2.0, downloaded locally, never committed);
/// the expected macro text is the ".vba" export published next to them, i.e. an independent source of truth. Skipped when PARUX_OFFICE_FIXTURES is not configured.
/// </summary>
public sealed class VbaMacroTests
{
    private const string CorpusVariable = "PARUX_OFFICE_FIXTURES";

    private static ExtractedDocument Load(string file)
    {
        ExtractedDocument d = ConfiguredCorpusFixture.Extract(ConfiguredCorpusFixture.RequiredFile(CorpusVariable, "vba", file));
        ConfiguredCorpusFixture.WriteOptionalProbe("vba_" + file + ".index.txt",
            () => $"extractor: {d.Extractor}; tier: {d.Tier}; note: {d.Note}; segments: {d.Segments.Count}\n\n" +
            string.Join("\n-----\n", d.Segments.Select(s => "[" + s.Position.Describe() + "]\n" + s.Text)));
        return d;
    }

    [ConfiguredCorpusTheory(CorpusVariable)]
    [InlineData("SimpleMacro.docm")]
    [InlineData("SimpleMacro.doc")]
    public void Word_macros_are_indexed_with_their_source(string file)
    {
        ExtractedDocument d = Load(file);
        string t = d.FullText;
        Assert.Contains("Sub TestMacro()", t);
        Assert.Contains("ActiveDocument.Paragraphs(1).Range.Text = \"This is a macro word processing document\"", t);
        Assert.Contains("TestMacro", d.Segments[^1].Text + string.Join(" ", d.Segments.Select(s => s.Position.Heading)));
        Assert.Contains("VBA macro", d.Note);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void PowerPoint_package_macros_are_indexed_with_their_source()
    {
        ExtractedDocument d = Load("SimpleMacro.pptm");
        Assert.Contains("This is a macro slideshow", d.FullText);
        Assert.Contains("Sub TestMacro()", d.FullText);
    }

    [ConfiguredCorpusTheory(CorpusVariable)]
    [InlineData("Macro45431.xlsm")]
    public void Excel_macro_workbooks_expose_their_modules(string file)
    {
        ExtractedDocument d = Load(file);
        Assert.Contains("VBA macro project", d.FullText);
        Assert.Contains(d.Segments, s => s.Text.Contains(" macro module ", StringComparison.OrdinalIgnoreCase));
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Macro_text_matches_the_published_export_line_by_line()
    {
        string vba = ConfiguredCorpusFixture.RequiredFile(CorpusVariable, "vba", "SimpleMacro.doc.vba");
        string[] lines;
        try { lines = File.ReadAllLines(vba); }
        catch (Exception ex) when (ConfiguredCorpusFixture.IsInputFailure(ex))
        { throw new InvalidOperationException("The reference VBA export could not be read."); }
        ExtractedDocument d = Load("SimpleMacro.docm");
        string text = d.FullText;
        var expected = lines.Select(l => l.TrimEnd()).Where(l => l.Length > 3 && l != "'").ToArray();
        Assert.NotEmpty(expected);
        foreach (string line in expected)
            Assert.Contains(line.Trim(), text);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void A_document_with_a_corrupt_macro_project_keeps_its_own_text()
    {
        // A Word 97 file whose macro storage cannot be parsed must still be indexed (see LegacyOfficeExtractorTests for the plain case).
        ExtractedDocument d = ConfiguredCorpusFixture.Extract(
            ConfiguredCorpusFixture.RequiredFile(CorpusVariable, "doc", "SampleDoc.doc"));
        Assert.Contains("I am a test document", d.FullText);
        Assert.DoesNotContain("VBA macro", d.Note ?? "");
    }

    [Fact]
    public void The_decompressor_rejects_data_that_is_not_a_compressed_vba_stream() =>
        Assert.Throws<InvalidDataException>(() => VbaProjectReader.Decompress(new byte[] { 0x02, 1, 2, 3 }));
}
