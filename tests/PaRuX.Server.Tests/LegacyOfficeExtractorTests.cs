using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Outlook .msg, Word 97-2003 .doc and PowerPoint 97-2003 .ppt. Real files come from Apache POI's public test corpus (Apache-2.0),
/// downloaded to a local folder (PARUX_OFFICE_FIXTURES) and never committed; each test is skipped when the corpus is not configured.
/// Expected contents were read from the files with an independent parser (olefile), not from PaRuX.
/// </summary>
public sealed class LegacyOfficeExtractorTests
{
    private const string CorpusVariable = "PARUX_OFFICE_FIXTURES";

    private static ExtractedDocument Load(string folder, string file, string extractor)
    {
        ExtractedDocument d = ConfiguredCorpusFixture.Extract(ConfiguredCorpusFixture.RequiredFile(CorpusVariable, folder, file));
        Assert.Equal(extractor, d.Extractor);
        Assert.Equal(DocumentTier.Structured, d.Tier);
        Assert.True(d.Segments.Count > 0, "no segments for " + file);
        ConfiguredCorpusFixture.WriteOptionalProbe(folder + "_" + file + ".index.txt",
            () => $"segments: {d.Segments.Count}; truncated: {d.Truncated}; note: {d.Note}\n\n" +
            string.Join("\n-----\n", d.Segments.Select(s => "[" + s.Position.Describe() + "]\n" + s.Text)));
        return d;
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Word_97_text_pages_and_fonts_description_are_read()
    {
        ExtractedDocument d = Load("doc", "SampleDoc.doc", "doc97");
        Assert.Contains("I am a test document", d.FullText);
        Assert.Contains("This is page two", d.FullText);
        Assert.Contains("It’s Arial Black in 16 point", d.FullText);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Word_97_with_tabs_between_cells_is_read()
    {
        ExtractedDocument d = Load("doc", "cap_hello.doc", "doc97");
        Assert.Contains("One paragraph is ok", d.FullText);
        Assert.Contains("Second paragraph is skipped", d.FullText);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void A_long_Word_97_document_is_split_into_positioned_sections()
    {
        ExtractedDocument d = Load("doc", "Bug53380_3.doc", "doc97");
        Assert.True(d.Segments.Count > 10);
        Assert.Contains("MEDICINES CONTROL AGENCY", d.FullText);
        Assert.All(d.Segments, s => Assert.Contains("section", s.Position.Heading));
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Legacy_presenter_notes_do_not_enter_indexed_text_from_optional_corpus()
    {
        var d = ConfiguredCorpusFixture.Extract(ConfiguredCorpusFixture.RequiredFile(CorpusVariable, "ppt", "basic_test_ppt_file.ppt"));
        Assert.Equal(LegacyPptExtractor.CurrentName, d.Extractor);
        Assert.DoesNotContain("These are the notes for page 1", d.FullText);
        Assert.DoesNotContain("These are the notes on page two", d.FullText);
        Assert.DoesNotContain("Click to edit Master", d.FullText);
        if (d.Tier == DocumentTier.Structured) Assert.All(d.Segments, s => Assert.NotNull(s.Position.Slide));
        else Assert.Equal(DocumentTier.MetadataOnly, d.Tier);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Larger_legacy_deck_only_exposes_proven_typed_text_or_metadata()
    {
        var d = ConfiguredCorpusFixture.Extract(ConfiguredCorpusFixture.RequiredFile(CorpusVariable, "ppt", "ParagraphStylesShorterThanCharStyles.ppt"));
        Assert.Equal(LegacyPptExtractor.CurrentName, d.Extractor);
        if (d.Tier == DocumentTier.Structured) Assert.All(d.Segments, s => Assert.NotNull(s.Position.Slide));
        else Assert.Equal(DocumentTier.MetadataOnly, d.Tier);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Outlook_message_headers_and_body_are_read()
    {
        ExtractedDocument d = Load("msg", "simple_test_msg.msg", "msg");
        string t = d.FullText;
        Assert.Contains("subject (oggetto): test message", t);
        Assert.Contains("From (mittente): Travis Ferguson <travis@overwrittenstack.com>", t);
        Assert.Contains("To (destinatario): travis@overwrittenstack.com", t);
        Assert.Contains("Date (data): 2007-07-06", t);
        Assert.Contains("This is a test message.", t);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Outlook_attachments_are_indexed_with_their_own_text_and_a_traceable_heading()
    {
        ExtractedDocument d = Load("msg", "attachment_test_msg.msg", "msg");
        Assert.Contains(d.Segments, s => s.Position.Heading!.Contains("attachment pj1.txt") && s.Text.Contains("école"));
        Assert.Contains(d.Segments, s => s.Position.Heading!.Contains("attachment test-unicode.doc") && s.Text.Contains("copyright"));
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Outlook_text_stored_in_a_legacy_code_page_is_decoded_with_the_codepage_the_message_declares()
    {
        ExtractedDocument d = Load("msg", "chinese-traditional.msg", "msg");
        Assert.Contains("格式測試", d.FullText);
        Assert.Contains("中文測試", d.FullText);
    }

    [Fact]
    public void Files_that_only_carry_the_extension_are_not_misread()
    {
        string dir = Path.Combine(Path.GetTempPath(), "parux-legacy-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            foreach (string name in new[] { "fake.doc", "fake.ppt", "fake.msg" })
            {
                string p = Path.Combine(dir, name); File.WriteAllText(p, "plain text pretending to be binary");
                ExtractedDocument d = StructuredDocumentExtractor.Extract(p);
                Assert.NotEqual(DocumentTier.Structured, d.Tier);
            }
            // a truncated compound file is reported, never crashes the indexer
            string cut = Path.Combine(dir, "cut.msg"); File.WriteAllBytes(cut, new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0 });
            Assert.Equal(DocumentTier.MetadataOnly, StructuredDocumentExtractor.Extract(cut).Tier);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}


// Discovery reads only the setting, never a configured path. An opted-in but incomplete
// corpus is an actionable failure, not a pass or an optional discovery skip.
internal sealed class ConfiguredCorpusFactAttribute : FactAttribute
{
    public ConfiguredCorpusFactAttribute(string variable) => Skip = ConfiguredCorpusFixture.AbsentReason(variable);
}

internal sealed class ConfiguredCorpusTheoryAttribute : TheoryAttribute
{
    public ConfiguredCorpusTheoryAttribute(string variable) => Skip = ConfiguredCorpusFixture.AbsentReason(variable);
}

internal static class ConfiguredCorpusFixture
{
    internal static string? AbsentReason(string variable) =>
        Environment.GetEnvironmentVariable(variable) is null && !OptionalPrerequisite.IsRequired()
            ? $"Optional corpus not configured. Set {variable} to exercise these assertions."
            : null;

    internal static string RequiredFile(string variable, params string[] pieces)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrWhiteSpace(value), $"Configure the corpus location with {variable}.");
        string file;
        try
        {
            file = Path.Combine(new[] { Path.GetFullPath(value!) }.Concat(pieces).ToArray());
        }
        catch (Exception ex) when (IsInputFailure(ex))
        { throw new InvalidOperationException($"The corpus location configured in {variable} is invalid or inaccessible."); }
        Assert.True(File.Exists(file), $"A required corpus file ({pieces[^1]}) is missing or inaccessible in {variable}.");
        return file;
    }

    internal static ExtractedDocument Extract(string file)
    {
        try { return StructuredDocumentExtractor.Extract(file); }
        catch (Exception ex) when (IsInputFailure(ex))
        { throw new InvalidOperationException("The selected corpus fixture could not be extracted."); }
    }

    internal static void WriteOptionalProbe(string fixtureName, Func<string> output)
    {
        string? folder = Environment.GetEnvironmentVariable("PARUX_CAN_PROBE_OUT");
        if (string.IsNullOrEmpty(folder)) return;
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, fixtureName), output());
        }
        catch (Exception ex) when (IsInputFailure(ex))
        { throw new InvalidOperationException("The optional corpus probe output could not be written."); }
    }

    internal static bool IsInputFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException;
}
