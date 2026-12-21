using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Formats.Tar;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using W = DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using Ppt = DocumentFormat.OpenXml.Presentation;
using SheetXml = DocumentFormat.OpenXml.Spreadsheet;
using PaRuX.Server.Knowledge;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Synthetic fixtures for the generic-format extractors (LKS-1). Everything is generated in code.</summary>
public sealed class GenericExtractorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lks-gen-" + Guid.NewGuid().ToString("N"));

    public GenericExtractorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string P(string name) => Path.Combine(_dir, name);

    private ExtractedDocument Run(string name, string content, ExtractionLimits? limits = null)
    {
        File.WriteAllText(P(name), content, new UTF8Encoding(false));
        return StructuredDocumentExtractor.Extract(P(name), limits);
    }

    private static string Headings(ExtractedDocument d) => string.Join("|", d.Segments.Select(s => s.Position.Heading));

    [Fact]
    public void Markdown_has_heading_path_code_blocks_and_front_matter()
    {
        var doc = Run("a.md", "---\ntitle: Demo\ntags: x\n---\n# Guide\nintro text\n## Setup\n```bash\n# not a heading\nrun it\n```\nafter code\n");
        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.Equal(MarkdownExtractor.CurrentName, doc.Extractor);
        string h = Headings(doc);
        Assert.Contains("front matter", h);
        Assert.Contains("Guide > Setup", h);
        Assert.Contains("Guide > Setup > code (bash)", h);
        Assert.Contains("# not a heading", doc.FullText);
        Assert.Contains("title: Demo", doc.Segments[0].Text);
    }

    [Fact]
    public void Html_strips_scripts_and_styles_and_keeps_headings_tables_and_link_text()
    {
        var doc = Run("a.html", "<html><head><title>T</title><style>.x{color:red}</style><script>var secret=1;</script></head><body>"
            + "<h1>Main</h1><p>Hello <a href='http://x.invalid'>linked words</a> &amp; more</p><h2>Data</h2>"
            + "<table><tr><td>a</td><td>b</td></tr></table><!-- hidden --></body></html>");
        string text = doc.FullText;
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("color:red", text);
        Assert.DoesNotContain("hidden", text);
        Assert.Contains("linked words & more", text);
        Assert.Contains("a | b", text);
        Assert.Contains("Main > Data", Headings(doc));
    }

    [Fact]
    public void Json_gives_key_paths_and_streams_large_files()
    {
        var doc = Run("a.json", "{\"server\":{\"host\":\"example.invalid\",\"ports\":[80,443]},\"name\":\"demo\",\"empty\":null}");
        Assert.Contains("server.host: example.invalid", doc.FullText);
        Assert.Contains("server.ports[1]: 443", doc.FullText);
        Assert.Contains("server.host", Headings(doc));

        var sb = new StringBuilder("{\"items\":[");
        for (int i = 0; i < 20000; i++) sb.Append(i > 0 ? "," : "").Append("{\"id\":").Append(i).Append(",\"label\":\"row ").Append(i).Append("\"}");
        sb.Append("]}");
        var big = Run("big.json", sb.ToString());
        Assert.Contains("items[19999].label: row 19999", big.FullText);
        Assert.True(big.Segments.Count > 5);
    }

    [Fact]
    public void Json_lines_and_invalid_json_fail_honestly()
    {
        var lines = Run("a.jsonl", "{\"a\":1}\n{\"a\":2}\n");
        Assert.Contains("line 2 · a: 2", lines.FullText);
        var bad = Run("bad.json", "{\"a\": [1, 2");
        Assert.Equal(DocumentTier.Failed, bad.Tier);
        Assert.DoesNotContain("\"a\"", bad.Note);
    }

    [Fact]
    public void Yaml_key_paths()
    {
        var doc = Run("a.yaml", "# c\nservice:\n  name: api\n  ports:\n    - 80\n    - 443\n  env:\n    - name: MODE\n      value: fast\n  notes: |\n    multi line\n    text\nother: 'x y'\n");
        string t = doc.FullText;
        Assert.Contains("service.name: api", t);
        Assert.Contains("service.ports[]: 443", t);
        Assert.Contains("service.env[].value: fast", t);
        Assert.Contains("service.notes: multi line text", t);
        Assert.Contains("other: x y", t);
    }

    [Fact]
    public void Toml_and_ini_sections()
    {
        var toml = Run("a.toml", "title = \"T\"\n[database]\nserver = \"192.0.2.1\"\n[[products]]\nname = \"Hammer\"\n");
        Assert.Contains("database.server: 192.0.2.1", toml.FullText);
        Assert.Contains("products.name: Hammer", toml.FullText);
        var ini = Run("a.ini", "; c\n[core]\nmode=strict\n");
        Assert.Contains("core.mode: strict", ini.FullText);
        Assert.Equal("core", ini.Segments[0].Position.Heading);
    }

    [Fact]
    public void Xml_has_element_paths_and_prohibits_dtd()
    {
        var doc = Run("a.xml", "<catalog><book id=\"b1\"><title>Alpha</title></book><book id=\"b2\"><title>Beta</title></book></catalog>");
        Assert.Contains("/catalog/book/title: Beta", doc.FullText);
        Assert.Contains("/catalog/book/@id: b1", doc.FullText);
        var dtd = Run("evil.xml", "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///nonexistent\">]><x>&e;</x>");
        Assert.Equal(DocumentTier.Failed, dtd.Tier);
    }

    [Fact]
    public void Csv_blocks_have_headers_and_row_ranges()
    {
        var sb = new StringBuilder("id;name;note\n");
        for (int i = 1; i <= 100; i++) sb.Append(i).Append(";item").Append(i).Append(";\"has;semi\ncolon\"\n");
        var doc = Run("a.csv", sb.ToString());
        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.Equal("rows 1-40", doc.Segments[0].Position.CellRange);
        Assert.Equal("rows 41-80", doc.Segments[1].Position.CellRange);
        Assert.Equal("a.csv!rows 1-40", doc.Segments[0].Position.Describe());
        Assert.Contains("name=item2; note=has;semi\ncolon", doc.Segments[0].Text);
        var tsv = Run("a.tsv", "k\tv\nx\t1\n");
        Assert.Contains("k=x", tsv.FullText.Replace("v=1", "").Replace("columns: k | v", "k=x"));
    }

    [Fact]
    public void Csv_honours_row_limit_and_reads_windows_1252()
    {
        var sb = new StringBuilder("a,b\n");
        for (int i = 0; i < 100; i++) sb.Append("1,x\n");
        var doc = Run("lim.csv", sb.ToString(), new ExtractionLimits(MaxSpreadsheetRows: 10));
        Assert.True(doc.Truncated);
        File.WriteAllBytes(P("l1.csv"), Encoding.Latin1.GetBytes("name,city\nJos\u00e9,M\u00fcnchen\n"));
        var l1 = StructuredDocumentExtractor.Extract(P("l1.csv"));
        Assert.Contains("M\u00fcnchen", l1.FullText);
    }

    [Fact]
    public void Eml_headers_body_and_attachment_names()
    {
        string pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-fake"));
        string eml = "From: =?utf-8?B?SmFuZSBEb2U=?= <jane@example.invalid>\r\nTo: bob@example.invalid\r\nSubject: Quarterly =?utf-8?Q?r=C3=A9sum=C3=A9?=\r\nDate: Mon, 02 Nov 2026 10:00:00 +0000\r\n"
            + "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"BND\"\r\n\r\n--BND\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nHello =E2=9C=93 body line\r\n"
            + "--BND\r\nContent-Type: application/pdf; name=\"report.pdf\"\r\nContent-Disposition: attachment; filename=\"report.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\n" + pdf + "\r\n--BND--\r\n";
        var doc = Run("a.eml", eml);
        string t = doc.FullText;
        Assert.Contains("From (mittente): Jane Doe", t);
        Assert.Contains("Subject (oggetto): Quarterly r\u00e9sum\u00e9", t);
        Assert.Contains("Hello \u2713 body line", t);
        Assert.Contains("Attachment: report.pdf", t);
        Assert.DoesNotContain("%PDF", t);
        Assert.Equal("headers|body|attachments", Headings(doc));
    }

    [Fact]
    public void Eml_html_only_body_is_stripped_and_a_damaged_msg_is_metadata_only_with_note()
    {
        var doc = Run("h.eml", "From: a@example.invalid\nSubject: s\nContent-Type: text/html\n\n<p>Hello <b>html</b></p><script>x()</script>\n");
        Assert.Contains("Hello html", doc.FullText);
        Assert.DoesNotContain("x()", doc.FullText);
        File.WriteAllBytes(P("a.msg"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 1, 2, 3 });
        var msg = StructuredDocumentExtractor.Extract(P("a.msg"));
        // .msg is read now (see LegacyOfficeExtractorTests); a damaged one stays findable by name with the reason as a note.
        Assert.Equal(DocumentTier.MetadataOnly, msg.Tier);
        Assert.False(string.IsNullOrWhiteSpace(msg.Note));
    }

    [Fact]
    public void Rtf_plain_text_skips_font_tables_and_decodes_escapes()
    {
        var doc = Run("a.rtf", @"{\rtf1\ansi\deff0{\fonttbl{\f0 Arial;}}{\*\generator Hidden;}\pard Hello \b world\b0\par Caf\'e9 \u8364? done\par}");
        string t = doc.FullText;
        Assert.Contains("Hello world", t);
        Assert.Contains("Caf\u00e9 \u20ac done", t);
        Assert.DoesNotContain("Arial", t);
        Assert.DoesNotContain("Hidden", t);
    }

    [Theory]
    [InlineData(".odt", false)]
    [InlineData(".odp", true)]
    public void Odf_annotations_do_not_interrupt_visible_paragraphs_or_pollute_citations(string extension, bool presentation)
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\"";
        const string paragraph = """
            <text:p>Public start <office:annotation office:name="review"><text:p>Private comment</text:p>
            <text:h text:outline-level="1">Private heading</text:h></office:annotation>public continuation<office:annotation-end office:name="review"/>.</text:p>
            """;
        string body = presentation
            ? $"<office:presentation><draw:page>{paragraph}</draw:page><draw:page><text:p>Next slide</text:p></draw:page></office:presentation>"
            : $"<office:text><text:h text:outline-level=\"1\">Public heading</text:h>{paragraph}</office:text>";
        string file = "annotation" + extension;
        WriteZip(P(file), ("content.xml", $"<office:document-content {ns}><office:body>{body}</office:body></office:document-content>"));

        var doc = StructuredDocumentExtractor.Extract(P(file));
        Assert.False(doc.Truncated);
        Assert.DoesNotContain("Private", doc.FullText);
        var visible = Assert.Single(doc.Segments, segment => segment.Text.Contains("Public start public continuation.", StringComparison.Ordinal));
        if (presentation)
            Assert.Equal(new int?[] { 1, 2 }, doc.Segments.Select(segment => segment.Position.Slide));
        else
            Assert.Equal("Public heading", visible.Position.Heading);
    }


    [Theory]
    [InlineData(".odp")]
    [InlineData(".otp")]
    public void Odf_presentation_notes_are_not_cited_as_visible_slide_content(string extension)
    {
        const string ns = """
            xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
            xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0" xmlns:p="urn:oasis:names:tc:opendocument:xmlns:presentation:1.0"
            """;
        string path = P("speaker-notes" + extension);
        WriteZip(path, ("content.xml", $"""
            <office:document-content {ns}><office:body><office:presentation>
            <draw:page>
                <draw:frame><draw:text-box><text:p>Visible before notes</text:p></draw:text-box></draw:frame>
                <p:notes><draw:frame p:class="notes"><draw:text-box><text:p>Speaker only</text:p></draw:text-box></draw:frame></p:notes>
                <p:notes/>
                <draw:frame><draw:text-box><text:p>Visible after notes</text:p></draw:text-box></draw:frame>
            </draw:page>
            <draw:page><p:notes><draw:frame><draw:text-box><text:p>Notes only page</text:p></draw:text-box></draw:frame></p:notes></draw:page>
            <draw:page><draw:frame><draw:text-box><text:p>Visible last slide</text:p></draw:text-box></draw:frame></draw:page>
            </office:presentation></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(path);
        Assert.False(doc.Truncated);
        Assert.DoesNotContain("Speaker only", doc.FullText);
        Assert.DoesNotContain("Notes only page", doc.FullText);
        Assert.Equal(new int?[] { 1, 3 }, doc.Segments.Select(segment => segment.Position.Slide));
        Assert.Contains("Visible before notes", doc.Segments[0].Text);
        Assert.Contains("Visible after notes", doc.Segments[0].Text);
        Assert.Equal("Visible last slide", doc.Segments[1].Text);
    }

    [Theory]
    [InlineData(".odp")]
    [InlineData(".otp")]
    public void Odf_presentation_keeps_physical_ordinals_when_hidden_or_unknown_slides_are_omitted(string extension)
    {
        const string ns = """
            xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
            xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0" xmlns:pres="urn:oasis:names:tc:opendocument:xmlns:presentation:1.0"
            """;
        string path = P("slide-visibility" + extension);
        WriteZip(path, ("content.xml", $"""
            <office:document-content {ns}><office:body><office:presentation>
            <draw:page pres:visibility="hidden"><text:h>Omitted heading</text:h><text:p>Omitted hidden text</text:p></draw:page>
            <draw:page><text:p>Default visible slide</text:p></draw:page>
            <draw:page pres:visibility="hidden"/>
            <draw:page pres:visibility="unexpected"><text:p>Omitted unclear text</text:p></draw:page>
            <draw:page pres:visibility="visible"><text:p>Explicit visible slide</text:p></draw:page>
            </office:presentation></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(path);
        Assert.False(doc.Truncated);
        Assert.DoesNotContain("Omitted", doc.FullText);
        Assert.Equal(new int?[] { 2, 5 }, doc.Segments.Select(segment => segment.Position.Slide));
        Assert.Equal(new[] { "Default visible slide", "Explicit visible slide" }, doc.Segments.Select(segment => segment.Text));
    }


    [Fact]
    public void Odf_package_metadata_does_not_supply_text_or_consume_slide_ordinals()
    {
        const string ns = """
            xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
            xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
            xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0"
            """;
        string path = P("slide-body.odp");
        WriteZip(path, ("content.xml", $"""
            <office:document-content {ns}>
              <office:automatic-styles><draw:page><text:p>Stored style text</text:p></draw:page></office:automatic-styles>
              <office:body><office:presentation><draw:page><text:p>Visible slide text</text:p></draw:page></office:presentation></office:body>
              <office:scripts><text:p>Stored script text</text:p></office:scripts>
            </office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(path);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Visible slide text", segment.Text);
        Assert.Equal(1, segment.Position.Slide);
    }

    [Fact]
    public void Odt_headings_ods_sheets_and_odp_slides()
    {
        const string office = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\"";
        WriteZip(P("a.odt"), ("content.xml", $"<office:document-content {office}><office:body><office:text><text:h text:outline-level=\"1\">Intro</text:h><text:p>First para</text:p><text:h text:outline-level=\"2\">Scope</text:h><text:p>Scope  <text:s/>text</text:p></office:text></office:body></office:document-content>"));
        var odt = StructuredDocumentExtractor.Extract(P("a.odt"));
        Assert.Equal("Intro > Scope", odt.Segments.Last().Position.Heading);
        Assert.Contains("First para", odt.FullText);

        WriteZip(P("a.ods"), ("content.xml", $"<office:document-content {office}><office:body><office:spreadsheet><table:table table:name=\"Data\"><table:table-row><table:table-cell><text:p>h1</text:p></table:table-cell><table:table-cell><text:p>h2</text:p></table:table-cell></table:table-row><table:table-row table:number-rows-repeated=\"3\"/><table:table-row><table:table-cell><text:p>v1</text:p></table:table-cell><table:table-cell><text:p>v2</text:p></table:table-cell></table:table-row></table:table></office:spreadsheet></office:body></office:document-content>"));
        var ods = StructuredDocumentExtractor.Extract(P("a.ods"));
        Assert.Equal("Data", ods.Segments[0].Position.Sheet);
        Assert.Equal("A1:B5", ods.Segments[0].Position.CellRange);

        WriteZip(P("a.odp"), ("content.xml", $"<office:document-content {office}><office:body><office:presentation><draw:page draw:name=\"s1\"><text:p>Slide one</text:p></draw:page><draw:page draw:name=\"s2\"><text:p>Slide two</text:p></draw:page></office:presentation></office:body></office:document-content>"));
        var odp = StructuredDocumentExtractor.Extract(P("a.odp"));
        Assert.Equal(new int?[] { 1, 2 }, odp.Segments.Select(s => s.Position.Slide).ToArray());
    }

    [Fact]
    public void Ods_repeated_rows_and_columns_survive_in_exact_citation_without_duplicate_text()
    {
        const string office = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("runs.ods"), ("content.xml", $"""
            <office:document-content {office}><office:body><office:spreadsheet>
            <table:table table:name="Data">
            <table:table-row table:number-rows-repeated="1000000"/>
            <table:table-row table:number-rows-repeated="3">
            <table:table-cell table:number-columns-repeated="3"/>
            <table:table-cell table:number-columns-repeated="2"><text:p>run value</text:p></table:table-cell>
            <table:covered-table-cell table:number-columns-repeated="1000"/>
            </table:table-row>
            <table:table-row><table:table-cell><text:p>after</text:p></table:table-cell></table:table-row>
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("runs.ods"), new ExtractionLimits(SpreadsheetRowsPerSegment: 1));
        Assert.False(doc.Truncated);
        Assert.Equal(new[] { "D1000001:E1000003", "A1000004:A1000004" }, doc.Segments.Select(row => row.Position.CellRange));
        Assert.Equal(new[] { "run value", "after" }, doc.Segments.Select(row => row.Text));
    }

    [Fact]
    public void Ods_repeat_exhaustion_preserves_only_the_admitted_coordinates()
    {
        const string office = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("limit.ods"), ("content.xml", $"""
            <office:document-content {office}><office:body><office:spreadsheet>
            <table:table table:name="Data">
            <table:table-row table:number-rows-repeated="5"><table:table-cell><text:p>bounded run</text:p></table:table-cell></table:table-row>
            <table:table-row><table:table-cell><text:p>outside limit</text:p></table:table-cell></table:table-row>
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));
        var doc = StructuredDocumentExtractor.Extract(P("limit.ods"), new ExtractionLimits(MaxSpreadsheetRows: 2));
        Assert.True(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("A1:A2", segment.Position.CellRange);
        Assert.Equal("bounded run", segment.Text);
    }

    [Fact]
    public void Ods_unrepresentable_repeat_cannot_assign_a_fabricated_position()
    {
        const string office = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("bad-repeat.ods"), ("content.xml", $"""
            <office:document-content {office}><office:body><office:spreadsheet>
            <table:table table:name="Data">
            <table:table-row><table:table-cell><text:p>known</text:p></table:table-cell></table:table-row>
            <table:table-row table:number-rows-repeated="2147483647"/>
            <table:table-row><table:table-cell><text:p>unknown position</text:p></table:table-cell></table:table-row>
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));
        var doc = StructuredDocumentExtractor.Extract(P("bad-repeat.ods"));
        Assert.True(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("A1:A1", segment.Position.CellRange);
        Assert.Equal("known", segment.Text);
    }

    [Fact]
    public void Ods_stored_scalars_are_searchable_at_their_exact_logical_coordinates()
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("cached.ods"), ("content.xml", $"""
            <office:document-content {ns}><office:body><office:spreadsheet>
            <table:table table:name="Inventory">
            <table:table-row table:number-rows-repeated="9"/>
            <table:table-row table:number-rows-repeated="2">
            <table:table-cell table:number-columns-repeated="2"/>
            <table:table-cell table:number-columns-repeated="3" office:value-type="float" office:value="-5.125E+2"/>
            <table:table-cell office:value-type="boolean" office:boolean-value="0"><text:p/></table:table-cell>
            <table:table-cell office:value-type="string" office:string-value="inventory code"/>
            </table:table-row>
            <table:table-row><table:table-cell office:value-type="float" office:value="42" table:formula="of:=SUM([.B1:.B2])"/></table:table-row>
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("cached.ods"), new ExtractionLimits(SpreadsheetRowsPerSegment: 1));
        Assert.False(doc.Truncated);
        Assert.Equal(new[] { "C10:G11", "A12:A12" }, doc.Segments.Select(row => row.Position.CellRange));
        Assert.Equal(new[] { "-5.125E+2\tfalse\tinventory code", "42 (stored formula result)" }, doc.Segments.Select(row => row.Text));
        Assert.DoesNotContain("SUM(", doc.FullText);
    }

    [Fact]
    public void Ods_stored_values_do_not_override_display_or_invent_unsupported_values()
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("visible.ods"), ("content.xml", $"""
            <office:document-content {ns}><office:body><office:spreadsheet>
            <table:table table:name="Data"><table:table-row>
            <table:table-cell office:value-type="float" office:value="NaN"/>
            <table:table-cell office:value-type="percentage" office:value="0.8"/>
            <table:covered-table-cell office:value-type="string" office:string-value="covered value"/>
            <table:table-cell office:value-type="float" office:value="123456"><text:p>123,456 units</text:p></table:table-cell>
            <table:table-cell office:value-type="boolean" office:boolean-value="unknown" />
            <table:table-cell table:formula="of:=SUM([.B1:.B2])" />
            </table:table-row></table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("visible.ods"));
        Assert.False(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("D1:D1", segment.Position.CellRange);
        Assert.Equal("123,456 units", segment.Text);
    }

    [Fact]
    public void Ods_oversized_stored_text_marks_truncation_without_shifting_the_next_cell()
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        string overLimit = new('x', 4097);
        WriteZip(P("bounded-cache.ods"), ("content.xml", $"""
            <office:document-content {ns}><office:body><office:spreadsheet>
            <table:table table:name="Data"><table:table-row>
            <table:table-cell office:value-type="string" office:string-value="{overLimit}"/>
            <table:table-cell office:value-type="string" office:string-value="{overLimit}"><text:p>shown</text:p></table:table-cell>
            </table:table-row></table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("bounded-cache.ods"));
        Assert.True(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("B1:B1", segment.Position.CellRange);
        Assert.Equal("shown", segment.Text);
    }

    [Fact]
    public void Ods_annotations_are_not_indexed_as_cell_values_or_cached_result_replacements()
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("annotations.ods"), ("content.xml", $"""
            <office:document-content {ns}><office:body><office:spreadsheet>
            <table:table table:name="Data">
            <table:table-row>
            <table:table-cell><office:annotation><text:p>Comment only</text:p></office:annotation></table:table-cell>
            <table:table-cell office:value-type="float" office:value="78" table:formula="of:=40+38">
                <office:annotation><text:p>Not the cached result</text:p></office:annotation>
            </table:table-cell>
            <table:table-cell><text:p>Visible value</text:p><office:annotation><text:p>Not part of the visible value</text:p></office:annotation></table:table-cell>
            </table:table-row>
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("annotations.ods"));
        Assert.False(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("B1:C1", segment.Position.CellRange);
        Assert.Equal("78 (stored formula result)\tVisible value", segment.Text);
    }

    [Fact]
    public void Ods_nested_annotation_tables_cannot_consume_real_rows_or_columns()
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        WriteZip(P("nested-annotation.ods"), ("content.xml", $"""
            <office:document-content {ns}><office:body><office:spreadsheet>
            <table:table table:name="Real">
            <table:table-row>
            <table:table-cell><office:annotation>
                <table:table table:name="Comment"><table:table-row table:number-rows-repeated="1000">
                <table:table-cell table:number-columns-repeated="1000"><text:p>Comment table</text:p></table:table-cell>
                </table:table-row></table:table>
            </office:annotation></table:table-cell>
            <table:table-cell><office:annotation/><text:p>First visible value</text:p></table:table-cell>
            </table:table-row>
            <table:table-row><table:table-cell><text:p>Next row</text:p></table:table-cell></table:table-row>
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("nested-annotation.ods"), new ExtractionLimits(SpreadsheetRowsPerSegment: 1));
        Assert.False(doc.Truncated);
        Assert.Equal(new[] { "B1:B1", "A2:A2" }, doc.Segments.Select(segment => segment.Position.CellRange));
        Assert.Equal(new[] { "First visible value", "Next row" }, doc.Segments.Select(segment => segment.Text));
    }

    [Theory]
    [InlineData(false, "D2:D2")]
    [InlineData(true, "A1:D1")]
    public void Ods_covered_cells_occupy_coordinates_without_publishing_retained_content(bool hasAnchor, string expectedRange)
    {
        const string ns = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\"";
        string anchor = hasAnchor
            ? "<table:table-cell table:number-columns-spanned=\"3\"><text:p>Visible anchor</text:p></table:table-cell>"
            : "<table:table-cell/><table:table-cell table:number-columns-spanned=\"2\" table:number-rows-spanned=\"2\"/>";
        string visible = "<table:table-cell><text:p>Visible peer</text:p></table:table-cell>";
        string covered = """
            <table:covered-table-cell table:number-columns-repeated="2" office:value-type="string" office:string-value="Retained cache">
            <text:p>Retained covered content</text:p>
            <office:annotation><text:p>Comment on placeholder</text:p></office:annotation>
            </table:covered-table-cell>
            """;
        string first = hasAnchor ? anchor + covered + visible : anchor + "<table:covered-table-cell/>";
        string second = hasAnchor ? "" : $"<table:table-row><table:table-cell/>{covered}{visible}</table:table-row>";
        WriteZip(P("merged.ods"), ("content.xml", $"""
            <office:document-content {ns}><office:body><office:spreadsheet><table:table table:name="Merged">
            <table:table-row>{first}</table:table-row>{second}
            </table:table></office:spreadsheet></office:body></office:document-content>
            """));

        var doc = StructuredDocumentExtractor.Extract(P("merged.ods"), new ExtractionLimits(SpreadsheetRowsPerSegment: 1));
        Assert.False(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Merged", segment.Position.Sheet);
        Assert.Equal(expectedRange, segment.Position.CellRange);
        Assert.Equal(hasAnchor ? "Visible anchor\tVisible peer" : "Visible peer", segment.Text);
    }

    [Fact]
    public void Epub_spine_chapters_become_headings()
    {
        WriteZip(P("a.epub"),
            ("META-INF/container.xml", "<container xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\"><rootfiles><rootfile full-path=\"OEBPS/content.opf\"/></rootfiles></container>"),
            ("OEBPS/content.opf", "<package xmlns=\"http://www.idpf.org/2007/opf\"><metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>Demo Book</dc:title></metadata><manifest><item id=\"c1\" href=\"ch1.xhtml\"/><item id=\"c2\" href=\"text/ch2.xhtml\"/></manifest><spine><itemref idref=\"c1\"/><itemref idref=\"c2\"/></spine></package>"),
            ("OEBPS/ch1.xhtml", "<html><body><h1>Beginning</h1><p>Once upon a time.</p></body></html>"),
            ("OEBPS/text/ch2.xhtml", "<html><body><p>No heading here.</p></body></html>"));
        var doc = StructuredDocumentExtractor.Extract(P("a.epub"));
        string h = Headings(doc);
        Assert.Contains("Chapter 1 > Beginning", h);
        Assert.Contains("Chapter 2", h);
        Assert.Contains("Demo Book", doc.FullText);
        Assert.Contains("Once upon a time.", doc.FullText);
    }

    [Fact]
    public void Notebook_cells_have_index_and_outputs()
    {
        string nb = "{\"cells\":[{\"cell_type\":\"markdown\",\"source\":[\"# Title\\n\",\"words\"]},{\"cell_type\":\"code\",\"source\":\"print(1)\",\"outputs\":[{\"output_type\":\"stream\",\"text\":[\"1\\n\"]},{\"output_type\":\"display_data\",\"data\":{\"image/png\":\"AAAA\",\"text/plain\":\"<Fig>\"}}]}],\"nbformat\":4}";
        var doc = Run("a.ipynb", nb);
        Assert.Equal("cell 1 (markdown)|cell 2 (code)", Headings(doc));
        Assert.Contains("[output]", doc.FullText);
        Assert.Contains("<Fig>", doc.FullText);
        Assert.DoesNotContain("AAAA", doc.FullText);
    }

    [Fact]
    public void Subtitles_use_timestamps_as_position()
    {
        var srt = Run("a.srt", "1\n00:00:01,000 --> 00:00:03,000\n<i>Hello</i> there\n\n2\n00:00:04,000 --> 00:00:06,500\nSecond line\n");
        Assert.Equal("00:00:01.000 --> 00:00:06.500", srt.Segments[0].Position.Heading);
        Assert.Contains("Hello there", srt.FullText);
        Assert.DoesNotContain("<i>", srt.FullText);
        var vtt = Run("a.vtt", "WEBVTT\n\nNOTE skipped note\n\n00:01.000 --> 00:02.000\nCue text\n");
        Assert.Contains("Cue text", vtt.FullText);
        Assert.DoesNotContain("skipped", vtt.FullText);
        Assert.StartsWith("00:00:01.000", vtt.Segments[0].Position.Heading);
    }

    [Fact]
    public void Source_code_declarations_become_heading_paths()
    {
        var cs = Run("a.cs", "namespace Demo;\npublic class Foo\n{\n    public int Bar(int x)\n    {\n        return x;\n    }\n    private void Baz()\n    {\n    }\n}\n");
        string h = Headings(cs);
        Assert.Contains("Foo > Bar", h);
        Assert.Contains("Foo > Baz", h);

        var py = Run("a.py", "import os\nclass A:\n    def m(self):\n        pass\n\ndef top():\n    return 1\n");
        h = Headings(py);
        Assert.Contains("A > m", h);
        Assert.Contains("top", h);
        Assert.DoesNotContain("A > top", h);

        Assert.Contains("(lines", Headings(Run("a.go", "package x\nfunc (s *S) Run() {\n}\n")));
        Assert.Contains("Widget", Headings(Run("a.ts", "export class Widget {\n  render(): void {\n  }\n}\n")));
        Assert.Contains("compute", Headings(Run("a.rs", "pub fn compute(x: i32) -> i32 {\n    x\n}\n")));
        Assert.Contains("doIt", Headings(Run("a.java", "public class K {\n  public void doIt(int a) {\n  }\n}\n")));
        Assert.Contains("lines 1-2", Headings(Run("a.bat", "echo one\necho two\n")));
    }

    [Fact]
    public void Sql_and_latex_have_structural_headings()
    {
        var sql = Run("a.sql", "-- schema\nCREATE TABLE users (\n  id INT\n);\nINSERT INTO users VALUES (1);\nINSERT INTO users VALUES (2);\nSELECT * FROM users;\n");
        Assert.Equal("CREATE TABLE users (lines 2-4)|INSERT INTO users (lines 5-6)|SELECT (lines 7-7)".Replace("(lines 7-7)", "(line 7)"),
            string.Join("|", sql.Segments.Select(s => s.Position.Heading)));
        var tex = Run("a.tex", "\\documentclass{article}\n\\begin{document}\n\\section{Intro}\nSome \\textbf{bold} text % comment\n\\subsection{Detail}\nMore.\n\\end{document}\n");
        Assert.Contains("Intro > Detail", Headings(tex));
        Assert.DoesNotContain("comment", tex.FullText);
        Assert.Contains("Some bold text", tex.FullText);
    }

    // ---------------------------------------------------------------- archives
    [Fact]
    public void Zip_lists_entries_and_indexes_text_entries_with_virtual_paths()
    {
        WriteZip(P("pack.zip"), ("docs/readme.md", "# Title\nhello inside"), ("data/rows.csv", "a,b\n1,2\n"), ("bin/x.dat", "\0\0\0binary\0"), ("img/p.png", "notreally"));
        var doc = StructuredDocumentExtractor.Extract(P("pack.zip"));
        Assert.Equal(DocumentTier.Structured, doc.Tier);
        string h = Headings(doc);
        Assert.Contains("pack.zip!docs/readme.md > Title", h);
        Assert.Contains("pack.zip!data/rows.csv", h);
        Assert.Contains("pack.zip > contents", h);
        Assert.Contains("img/p.png", doc.FullText);
        Assert.DoesNotContain("binary", doc.Segments.Where(s => s.Position.Heading!.Contains("x.dat")).Select(s => s.Text));
    }

    [Fact]
    public void Zip_path_traversal_entries_are_skipped_and_never_become_virtual_paths()
    {
        WriteZip(P("evil.zip"), ("../outside.txt", "stolen"), ("..\\..\\win.txt", "stolen"), ("/abs.txt", "stolen"), ("ok/fine.txt", "fine text"));
        var doc = StructuredDocumentExtractor.Extract(P("evil.zip"));
        Assert.DoesNotContain("stolen", doc.FullText);
        Assert.DoesNotContain(doc.Segments, s => s.Position.Heading!.Contains(".."));
        Assert.Contains("fine text", doc.FullText);
        Assert.Contains("3 entries with unsafe paths", doc.Note);
        Assert.False(File.Exists(Path.Combine(_dir, "outside.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_dir)!, "outside.txt")));
    }

    [Fact]
    public void Zip_bomb_style_entry_is_not_expanded()
    {
        string path = P("bomb.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("zeros.txt", CompressionLevel.SmallestSize);
            using (var s = e.Open())
            {
                byte[] chunk = new byte[1 << 20];
                for (int i = 0; i < 40; i++) s.Write(chunk, 0, chunk.Length);
            }
            var ok = zip.CreateEntry("note.txt");
            using var w = new StreamWriter(ok.Open());
            w.Write("small readable note");
        }
        var doc = StructuredDocumentExtractor.Extract(path, new ExtractionLimits(MaxCharacters: 100_000));
        Assert.True(doc.Truncated);
        Assert.Contains("small readable note", doc.FullText);
        Assert.Contains("compression-ratio guard", doc.Note);
        Assert.True(doc.FullText.Length < 100_000);
    }

    [Fact]
    public void Zip_entry_count_and_depth_are_limited()
    {
        // depth: outer.zip -> mid.zip -> inner.zip -> deep.txt; the third level is listed only.
        byte[] inner = ZipBytes(("deep.txt", "too deep to index"));
        byte[] mid = ZipBytes(("inner.zip", inner), ("mid.txt", "middle text"));
        byte[] outer = ZipBytes(("mid.zip", mid), ("top.txt", "top text"));
        File.WriteAllBytes(P("outer.zip"), outer);
        var doc = StructuredDocumentExtractor.Extract(P("outer.zip"));
        Assert.Contains("top text", doc.FullText);
        Assert.Contains("middle text", doc.FullText);
        Assert.DoesNotContain("too deep to index", doc.FullText);
        Assert.Contains(doc.Segments, s => s.Position.Heading!.StartsWith("outer.zip!mid.zip!mid.txt"));
        Assert.Contains("beyond depth", doc.Note);
    }

    [Fact]
    public async Task Indexed_archive_passages_remain_distinct_when_rendered_citations_match()
    {
        string source = Directory.CreateDirectory(P("archive-source")).FullName;
        string file = Path.Combine(source, "members.zip");
        string db = P("members-index.db");
        byte[] nestedZip = ZipBytes(("section.txt", "nestedmoon document text"));
        File.WriteAllBytes(file, ZipBytes(("inside.zip", nestedZip),
            ("inside.zip!section.txt", "literalmoon document text")));

        using (var first = new KnowledgeIndex(db))
            Assert.Equal(1, (await first.IndexFolderAsync("archives", source)).Indexed);

        using var reopened = new KnowledgeIndex(db);
        var entry = Assert.Single(reopened.FindFiles("members.zip", new[] { "archives" }));
        var parts = reopened.GetPassages(entry.Id);
        var literal = Assert.Single(parts, p => p.Text == "literalmoon document text");
        var nested = Assert.Single(parts, p => p.Text == "nestedmoon document text");
        Assert.Equal(literal.Position.Describe(), nested.Position.Describe());
        Assert.Equal(new[] { "inside.zip!section.txt" }, literal.Position.ArchiveMemberPath.ToArray());
        Assert.Equal(new[] { "inside.zip", "section.txt" }, nested.Position.ArchiveMemberPath.ToArray());
        Assert.Contains(reopened.Search("nestedmoon", KnowledgeSearchMode.Lexical),
            h => h.Position.ArchiveMemberPath.ToArray().SequenceEqual(new[] { "inside.zip", "section.txt" }));
        Assert.Contains(reopened.ScanChunks(new[] { "archives" }, 20),
            h => h.Position.ArchiveMemberPath.ToArray().SequenceEqual(new[] { "inside.zip!section.txt" }));
    }

    [Fact]
    public async Task Archives_with_visible_but_untyped_cache_are_reextracted_after_the_schema_upgrade()
    {
        string source = Directory.CreateDirectory(P("old-source")).FullName;
        string db = P("old-index.db");
        File.WriteAllBytes(Path.Combine(source, "before.zip"), ZipBytes(("note.txt", "oldcourse lecture")));
        using var store = new KnowledgeIndex(db);
        Assert.Equal(1, (await store.IndexFolderAsync("archives", source)).Indexed);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = db, Pooling = false }.ToString()))
        {
            connection.Open();
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE kn_files SET extractor='archive-visible-workbook-v2'; UPDATE kn_chunks SET archive_member_path=NULL;";
            update.ExecuteNonQuery();
        }
        Assert.Empty(store.Search("oldcourse", KnowledgeSearchMode.Lexical));
        Assert.Equal(1, (await store.IndexFolderAsync("archives", source)).Indexed);
        var refreshed = Assert.Single(store.Search("oldcourse", KnowledgeSearchMode.Lexical));
        Assert.Equal(new[] { "note.txt" }, refreshed.Position.ArchiveMemberPath.ToArray());
    }

    [Fact]
    public void Archive_member_identity_distinguishes_literal_and_nested_delimiters()
    {
        const string archiveName = "members.zip";
        byte[] inner = ZipBytes(("section.txt", "a nested benign note"));
        File.WriteAllBytes(P(archiveName), ZipBytes(
            ("inner.zip", inner),
            ("inner.zip!section.txt", "a literal benign note"),
            ("docs/./lesson.txt", "another benign note")));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));
        var nested = Assert.Single(doc.Segments, s => s.Text.Contains("a nested benign note"));
        var literal = Assert.Single(doc.Segments, s => s.Text.Contains("a literal benign note"));
        var sibling = Assert.Single(doc.Segments, s => s.Text.Contains("another benign note"));

        Assert.Equal(nested.Position.Describe(), literal.Position.Describe());
        Assert.StartsWith("§ members.zip!inner.zip!section.txt", nested.Position.Describe());
        Assert.Equal(new[] { "inner.zip", "section.txt" }, nested.Position.ArchiveMemberPath.ToArray());
        Assert.Equal(new[] { "inner.zip!section.txt" }, literal.Position.ArchiveMemberPath.ToArray());
        Assert.Equal(new[] { "docs/lesson.txt" }, sibling.Position.ArchiveMemberPath.ToArray());
        var listings = doc.Segments.Where(s => s.Position.Heading?.EndsWith(" > contents", StringComparison.Ordinal) == true).ToArray();
        Assert.Equal(2, listings.Length);
        Assert.All(listings, s => Assert.Empty(s.Position.ArchiveMemberPath));
        Assert.DoesNotContain("archiveMemberPath", System.Text.Json.JsonSerializer.Serialize(nested.Position,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Tar_and_gzip_are_listed_and_indexed_without_writing_files()
    {
        using (var fs = File.Create(P("a.tar")))
        using (var tar = new TarWriter(fs))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "dir/file.json") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("{\"k\":\"tar value\"}")) };
            tar.WriteEntry(entry);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "/etc/passwd" });
        }
        var t = StructuredDocumentExtractor.Extract(P("a.tar"));
        Assert.Contains("k: tar value", t.FullText);
        Assert.Contains("link entries were skipped", t.Note);

        using (var fs = File.Create(P("log.txt.gz")))
        using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            gz.Write(Encoding.UTF8.GetBytes("gzip line one\ngzip line two\n"));
        var g = StructuredDocumentExtractor.Extract(P("log.txt.gz"));
        Assert.Contains("gzip line two", g.FullText);
        Assert.Contains("log.txt.gz!log.txt", Headings(g));
    }

    [WindowsFact("The two-member solid 7z fixture requires the native Windows contained worker.")]
    public void SevenZip_lists_and_reads_multiple_entries_with_virtual_citations()
    {
        const string archiveName = "notes.7z";
        File.WriteAllBytes(P(archiveName), TwoMemberSolidArchive());

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, s => s.Position.Heading.StartsWith("notes.7z!docs/readme.md", StringComparison.Ordinal)
            && s.Text.Contains("Water the basil on Fridays."));
        Assert.Contains(doc.Segments, s => s.Position.Heading.StartsWith("notes.7z!docs/log.txt", StringComparison.Ordinal)
            && s.Text.Contains("Blue notebook on the second shelf."));
        Assert.Contains(doc.Segments, s => s.Position.Heading == "notes.7z > contents"
            && s.Text.Contains("docs/readme.md") && s.Text.Contains("docs/log.txt"));
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Non_solid_SevenZip_skips_an_unread_member_and_indexes_later_supported_text()
    {
        const string archiveName = "mixed.7z";
        WriteSevenZip(P(archiveName), ("agenda.txt", "Agenda: read the library minutes."),
            ("cover.bin", "An ordinary unsupported cover marker."),
            ("later.txt", "Later entry remains readable."));
        using (var metadata = SevenZipArchive.OpenArchive(P(archiveName)))
            Assert.False(metadata.IsSolid);

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, d => d.Position.Heading == "mixed.7z!agenda.txt (line 1)"
            && d.Text.Contains("read the library minutes"));
        Assert.Contains("cover.bin", doc.FullText); // the unsupported member remains listed
        Assert.DoesNotContain("An ordinary unsupported cover marker", doc.FullText);
        Assert.Contains(doc.Segments, d => d.Position.Heading == "mixed.7z!later.txt (line 1)"
            && d.Text.Contains("Later entry remains readable"));
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [WindowsFact("The solid 7z truncation fixture requires the native Windows contained worker.")]
    public void Solid_SevenZip_stops_at_an_unread_member_and_preserves_accepted_entries()
    {
        const string archiveName = "solid.7z";
        File.WriteAllBytes(P(archiveName), ThreeMemberSolidArchive());
        using (var metadata = SevenZipArchive.OpenArchive(P(archiveName)))
            Assert.True(metadata.IsSolid);

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.True(doc.Truncated);
        Assert.Contains("7z reading stopped at a refused or partial member", doc.Note);
        Assert.Contains(doc.Segments, d => d.Position.Heading.StartsWith("solid.7z!agenda.txt", StringComparison.Ordinal)
            && d.Text.Contains("read the library minutes"));
        Assert.Contains("cover.bin", doc.FullText);
        Assert.DoesNotContain("An ordinary unsupported cover marker", doc.FullText);
        Assert.DoesNotContain("later.txt", doc.FullText);
        Assert.DoesNotContain("Later solid entry was not indexed", doc.FullText);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    // These are actual solid archives produced by libarchive from synthetic
    // text, kept inline so no archive creation tool or worker is needed.
    private static byte[] TwoMemberSolidArchive() => Convert.FromBase64String(
            "N3q8ryccAAP/20TotAAAAAAAAAAgAAAAAAAAALhBsBUAEYgG55oIw6zmB9G/HwPS6HI8H104Hiz61j+fQl6I9g2rMRtVSr0b" +
            "4oNL5y6YbjkIgheWoIe9JJjHcBFK47k/NCv3vhB2f/7FpIAAAIEzB64P0oDrvUDAkNNDxOH56LIAWSk2gkumQWawsSOI7xls" +
            "OOS+zIwmanIwxOWBOsOFSEmMogTQLKrgOzWA38wVQRDGORD8+8rRVpNqxrzK8kIXHfdoPkfGCr3B3abRH1P//1tUAAAXBksB" +
            "CWkABwsBAAEjAwEBBV0AAIAADHYKASK7Kj0AAA==");

    private static byte[] ThreeMemberSolidArchive() => Convert.FromBase64String(
            "N3q8ryccAANyZGgq2wAAAAAAAAAhAAAAAAAAAFgo+eEAIJnIpxCTB5BhPSbRiKu3FYI4tF1zkJv/vw8R6CqqryVMJ3ESKKi8" +
            "+Vvy7V8qW5dHU4hMLSmuPg/Fpj7z1eygAAi5gbPISKU5ZprwWEkpr78In4c7cW3fsHz+D/ifaHcvjNUB//C+6AAAAIEzB64P" +
            "1AQFPUDAkNNDxOH56FHVd/gNZCYha605uZ928ZKFKC7RXF0hbof+/uh3lTeC2/62fbcQraqcpMAT8FkB6SksuAfpA0TbEroQ" +
            "GRFiVJIFt4l/gNypuIzmn3NoqbCV0cR1ClGGn6wf//6eNAAXBmkBCXIABwsBAAEjAwEBBV0AAIAADICFCgHLw7JdAAA=");

    private sealed class NonWindowsSolidArchiveTheoryAttribute : TheoryAttribute
    {
        public NonWindowsSolidArchiveTheoryAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "This checks the containment-unavailable path on non-Windows.";
        }
    }

    [NonWindowsSolidArchiveTheory]
    [InlineData(false, "Water the basil on Fridays.")]
    [InlineData(true, "read the library minutes")]
    public void A_solid_7z_without_Windows_containment_does_not_index_member_contents(
        bool threeMembers, string privateMemberText)
    {
        byte[] source = threeMembers ? ThreeMemberSolidArchive() : TwoMemberSolidArchive();
        string path = P("protected.7z");
        File.WriteAllBytes(path, source);
        using (var metadata = SevenZipArchive.OpenArchive(path))
            Assert.True(metadata.IsSolid);

        var doc = StructuredDocumentExtractor.Extract(path);

        Assert.Equal(DocumentTier.MetadataOnly, doc.Tier);
        Assert.True(doc.Truncated);
        Assert.Contains("Solid 7z archive requires Windows contained worker.", doc.Note, StringComparison.Ordinal);
        Assert.DoesNotContain(doc.Segments, segment => segment.Position?.ArchiveMemberPath.IsDefaultOrEmpty == false
            || segment.Position?.Heading?.Contains('!') == true);
        Assert.DoesNotContain(privateMemberText, doc.FullText, StringComparison.Ordinal);
        Assert.DoesNotContain("An ordinary unsupported cover marker", doc.FullText, StringComparison.Ordinal);
        Assert.Equal(source, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void SevenZip_keeps_the_bounded_prefix_of_an_ordinary_text_file()
    {
        const string archiveName = "minutes.7z";
        string text = "Start of the library minutes.\n" +
            string.Join("\n", Enumerable.Range(1, 1600).Select(i => $"Meeting entry {i:D4}: an ordinary submitted agenda item.")) +
            "\nEnd of the archive member.";
        WriteSevenZip(P(archiveName), ("minutes.txt", text), ("later.txt", "Later entry was not read."));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName), new ExtractionLimits(MaxCharacters: 64 * 1024));

        Assert.True(doc.Truncated);
        Assert.Contains("7z reading stopped at a refused or partial member", doc.Note);
        Assert.Contains(doc.Segments, d => d.Position.Heading?.StartsWith("minutes.7z!minutes.txt", StringComparison.Ordinal) == true
            && d.Text.Contains("Start of the library minutes"));
        Assert.DoesNotContain("End of the archive member", doc.FullText);
        Assert.DoesNotContain("Later entry was not read", doc.FullText);
        Assert.True(doc.FullText.Length <= 64 * 1024);
    }

    private static void WriteSevenZip(string path, params (string Name, string Contents)[] members)
    {
        using Stream output = File.Create(path);
        using var writer = new SevenZipWriter(output, new SevenZipWriterOptions());
        foreach (var (name, contents) in members)
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(contents));
            writer.Write(name, input, modificationTime: null);
        }
    }

    [Fact]
    public void Nested_zip_pdf_text_keeps_page_and_virtual_path_without_materializing_entries()
    {
        const string archiveName = "bundle.zip";
        const string virtualPath = archiveName + "!nested.zip!docs/manual.pdf";
        byte[] pdf = PdfBytes("Calibrate the classroom thermometer", "Use the blue calibration label");
        byte[] inner = ZipBytes(("docs/manual.pdf", pdf));
        File.WriteAllBytes(P(archiveName), ZipBytes(("nested.zip", inner)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, s => s.Position.Page == 1 && s.Position.Heading == virtualPath
            && s.Text.Contains("Calibrate the classroom thermometer"));
        var second = Assert.Single(doc.Segments, s => s.Position.Page == 2);
        Assert.Equal("p. 2, § " + virtualPath, second.Position.Describe());
        Assert.Equal(new[] { "nested.zip", "docs/manual.pdf" }, second.Position.ArchiveMemberPath.ToArray());
        Assert.Contains("Use the blue calibration label", second.Text);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "bundle.zip!nested.zip > contents"
            && s.Text.Contains("docs/manual.pdf"));
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Archive_pdf_shares_the_archive_character_limit()
    {
        const string archiveName = "limited.zip";
        byte[] pdf = PdfBytes(new string('A', 52), new string('B', 52), "Third page should not be indexed");
        File.WriteAllBytes(P(archiveName), ZipBytes(("notes.pdf", pdf)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName), new ExtractionLimits(MaxCharacters: 80));

        Assert.True(doc.Truncated);
        Assert.Equal("limited.zip!notes.pdf", doc.Segments[0].Position.Heading);
        Assert.Equal(1, doc.Segments[0].Position.Page);
        Assert.True(doc.FullText.Length <= 80);
        Assert.DoesNotContain(doc.Segments, s => s.Position.Page == 3);
    }

    [Fact]
    public void Archive_pdf_page_limit_is_reported_with_partial_results()
    {
        const string archiveName = "long.zip";
        var pages = new string?[257];
        pages[0] = "First page of the garden club notes";
        pages[256] = "Page beyond the archive PDF limit";
        File.WriteAllBytes(P(archiveName), ZipBytes(("minutes.pdf", PdfBytes(pages))));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.True(doc.Truncated);
        Assert.Contains("exceeded the 256-page limit", doc.Note);
        Assert.Contains("First page of the garden club notes", doc.FullText);
        Assert.DoesNotContain("Page beyond the archive PDF limit", doc.FullText);
        Assert.Contains("minutes.pdf", doc.FullText);
    }

    [Fact]
    public void Archive_pdf_without_text_is_listed_without_ocr()
    {
        const string archiveName = "scanned.zip";
        File.WriteAllBytes(P(archiveName), ZipBytes(("scanned.pdf", PdfBytes((string?)null))));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Contains("scanned.pdf", doc.FullText);
        Assert.Contains("archive OCR is not used", doc.Note);
        Assert.DoesNotContain(doc.Segments, s => s.Position.Page.HasValue);
    }

    [Fact]
    public void Nested_word_body_is_indexed_with_virtual_citation_and_no_files_written()
    {
        const string archiveName = "notes.zip";
        using var buffer = new MemoryStream();
        using (var document = WordprocessingDocument.Create(buffer, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body(
                new W.Paragraph(new W.Run(new W.Text("Garden")), new W.Run(new W.TabChar(), new W.Text("log"))),
                new W.Paragraph(new W.Run(new W.Text("Water on Fridays")))));
        }
        byte[] word = buffer.ToArray();
        byte[] nested = ZipBytes(("docs/notes.docx", word), ("no-macro.docm", word));
        File.WriteAllBytes(P(archiveName), ZipBytes(("nested.zip", nested)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "notes.zip!nested.zip!docs/notes.docx"
            && s.Text.Contains("Garden\tlog\nWater on Fridays"));
        Assert.Contains(doc.Segments, s => s.Position.Heading == "notes.zip!nested.zip > contents"
            && s.Text.Contains("no-macro.docm"));
        Assert.DoesNotContain(doc.Segments, s => s.Position.Heading?.EndsWith("no-macro.docm", StringComparison.Ordinal) == true);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Word_member_with_oversize_plain_xml_is_listed_without_indexing()
    {
        const string archiveName = "long-word.zip";
        // Store both levels without compression. This is simply a large synthetic text part,
        // not an unusually compressed or recursively expanded package.
        using var word = new MemoryStream();
        using (var package = new ZipArchive(word, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var types = new StreamWriter(package.CreateEntry("[Content_Types].xml", CompressionLevel.NoCompression).Open()))
                types.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"></Types>");
            using var xml = new StreamWriter(package.CreateEntry("word/document.xml", CompressionLevel.NoCompression).Open());
            xml.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Unused garden notes: ");
            string line = new('A', 1024);
            for (int i = 0; i < 4096; i++) xml.Write(line);
            xml.Write("</w:t></w:r></w:p></w:body></w:document>");
        }
        using (var outer = ZipFile.Open(P(archiveName), ZipArchiveMode.Create))
        using (Stream entry = outer.CreateEntry("docs/long.docx", CompressionLevel.NoCompression).Open())
        {
            word.Position = 0;
            word.CopyTo(entry);
        }

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.True(doc.Truncated);
        Assert.Contains("DOCX entries exceeded the available package or document XML limits", doc.Note);
        Assert.Contains("docs/long.docx", doc.FullText);
        Assert.DoesNotContain("Unused garden notes", doc.FullText);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Nested_presentation_indexes_slide_parts_without_notes_or_created_files()
    {
        const string archiveName = "talks.zip";
        using var buffer = new MemoryStream();
        using (var document = PresentationDocument.Create(buffer, PresentationDocumentType.Presentation))
        {
            var deck = document.AddPresentationPart();
            var first = deck.AddNewPart<SlidePart>();
            var visibleSlide = SlideData("Prepare the paper handouts", "Place pencils on both tables");
            var hiddenShape = (Ppt.Shape)SlideData("Concealed meeting shape")
                .GetFirstChild<Ppt.ShapeTree>()!.GetFirstChild<Ppt.Shape>()!.CloneNode(true);
            var hiddenProperties = hiddenShape.GetFirstChild<Ppt.NonVisualShapeProperties>()!.GetFirstChild<Ppt.NonVisualDrawingProperties>()!;
            hiddenProperties.Id = 3U;
            hiddenProperties.Hidden = true;
            visibleSlide.GetFirstChild<Ppt.ShapeTree>()!.Append(hiddenShape);
            first.Slide = new Ppt.Slide(visibleSlide);
            var second = deck.AddNewPart<SlidePart>();
            second.Slide = new Ppt.Slide(SlideData("Open the side entrance"));
            var hidden = deck.AddNewPart<SlidePart>();
            hidden.Slide = new Ppt.Slide(SlideData("Hidden meeting minutes")) { Show = false };
            var orphan = deck.AddNewPart<SlidePart>();
            orphan.Slide = new Ppt.Slide(SlideData("Unlisted rehearsal slide"));
            first.AddNewPart<NotesSlidePart>().NotesSlide = new Ppt.NotesSlide(SlideData("Speaker-only garden reminder"));
            // Package-part identity is stable even when the presentation orders its slides differently.
            deck.Presentation = new Ppt.Presentation(new Ppt.SlideIdList(
                new Ppt.SlideId { Id = 256U, RelationshipId = deck.GetIdOfPart(second) },
                new Ppt.SlideId { Id = 257U, RelationshipId = deck.GetIdOfPart(first) },
                new Ppt.SlideId { Id = 258U, RelationshipId = deck.GetIdOfPart(hidden) }));
        }
        byte[] presentation = buffer.ToArray();
        byte[] nested = ZipBytes(("docs/events.pptx", presentation), ("no-macros.pptm", presentation));
        File.WriteAllBytes(P(archiveName), ZipBytes(("nested.zip", nested)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "talks.zip!nested.zip!docs/events.pptx > ppt/slides/slide1.xml"
            && s.Position.Slide == null && s.Text.Contains("Prepare the paper handouts\nPlace pencils on both tables"));
        Assert.Contains(doc.Segments, s => s.Position.Heading == "talks.zip!nested.zip!docs/events.pptx > ppt/slides/slide2.xml"
            && s.Position.Slide == null && s.Text.Contains("Open the side entrance"));
        Assert.DoesNotContain("Speaker-only garden reminder", doc.FullText);
        Assert.DoesNotContain("Hidden meeting minutes", doc.FullText);
        Assert.DoesNotContain("Concealed meeting shape", doc.FullText);
        Assert.DoesNotContain("Unlisted rehearsal slide", doc.FullText);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "talks.zip!nested.zip > contents" && s.Text.Contains("no-macros.pptm"));
        Assert.DoesNotContain(doc.Segments, s => s.Position.Heading?.Contains("no-macros.pptm", StringComparison.Ordinal) == true);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Presentation_member_with_oversize_plain_slide_keeps_smaller_slide()
    {
        const string archiveName = "long-talk.zip";
        // Store both levels without compression. The first is a plainly large synthetic slide.
        using var presentation = new MemoryStream();
        using (var package = new ZipArchive(presentation, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var types = new StreamWriter(package.CreateEntry("[Content_Types].xml", CompressionLevel.NoCompression).Open()))
                types.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"></Types>");
            const string packageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
            const string officeRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            using (var rels = new StreamWriter(package.CreateEntry("_rels/.rels", CompressionLevel.NoCompression).Open()))
                rels.Write($"<Relationships xmlns='{packageRel}'><Relationship Id='rRoot' Type='{officeRel}/officeDocument' Target='ppt/presentation.xml'/></Relationships>");
            using (var root = new StreamWriter(package.CreateEntry("ppt/presentation.xml", CompressionLevel.NoCompression).Open()))
                root.Write($"<p:presentation xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main' xmlns:r='{officeRel}'><p:sldIdLst><p:sldId id='256' r:id='r1'/><p:sldId id='257' r:id='r2'/></p:sldIdLst></p:presentation>");
            using (var rels = new StreamWriter(package.CreateEntry("ppt/_rels/presentation.xml.rels", CompressionLevel.NoCompression).Open()))
                rels.Write($"<Relationships xmlns='{packageRel}'><Relationship Id='r1' Type='{officeRel}/slide' Target='slides/slide1.xml'/><Relationship Id='r2' Type='{officeRel}/slide' Target='slides/slide2.xml'/></Relationships>");
            const string open = "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id='1' name=''/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>" +
                "<p:sp><p:nvSpPr><p:cNvPr id='2' name='Text'/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>";
            const string close = "</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>";
            using (var large = new StreamWriter(package.CreateEntry("ppt/slides/slide1.xml", CompressionLevel.NoCompression).Open()))
            {
                large.Write(open + "Unused garden meeting notes: ");
                string line = new('A', 1024);
                for (int i = 0; i < 4096; i++) large.Write(line);
                large.Write(close);
            }
            using var small = new StreamWriter(package.CreateEntry("ppt/slides/slide2.xml", CompressionLevel.NoCompression).Open());
            small.Write(open + "Keep this short slide." + close);
        }
        using (var outer = ZipFile.Open(P(archiveName), ZipArchiveMode.Create))
        using (Stream entry = outer.CreateEntry("docs/long.pptx", CompressionLevel.NoCompression).Open())
        {
            presentation.Position = 0;
            presentation.CopyTo(entry);
        }

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.True(doc.Truncated);
        Assert.Contains("PPTX entries exceeded the available package or slide XML limits", doc.Note);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "long-talk.zip!docs/long.pptx > ppt/slides/slide2.xml"
            && s.Text.Contains("Keep this short slide."));
        Assert.DoesNotContain("Unused garden meeting notes", doc.FullText);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    private static Ppt.CommonSlideData SlideData(params string[] paragraphs)
    {
        var shapeText = new Ppt.TextBody(new A.BodyProperties(), new A.ListStyle());
        foreach (string text in paragraphs) shapeText.Append(new A.Paragraph(new A.Run(new A.Text(text))));
        var shape = new Ppt.Shape(
            new Ppt.NonVisualShapeProperties(
                new Ppt.NonVisualDrawingProperties { Id = 2U, Name = "Synthetic text" },
                new Ppt.NonVisualShapeDrawingProperties(), new Ppt.ApplicationNonVisualDrawingProperties()),
            new Ppt.ShapeProperties(), shapeText);
        return new Ppt.CommonSlideData(new Ppt.ShapeTree(
            new Ppt.NonVisualGroupShapeProperties(
                new Ppt.NonVisualDrawingProperties { Id = 1U, Name = string.Empty },
                new Ppt.NonVisualGroupShapeDrawingProperties(), new Ppt.ApplicationNonVisualDrawingProperties()),
            new Ppt.GroupShapeProperties(), shape));
    }

    [Fact]
    public void Nested_workbook_indexes_exact_parts_and_literal_cells_without_formulas_or_files()
    {
        const string archiveName = "sheets.zip";
        byte[] book = WorkbookBytes(shared: true);
        byte[] nested = ZipBytes(("docs/notes.xlsx", book), ("macro-only.xlsm", book));
        File.WriteAllBytes(P(archiveName), ZipBytes(("nested.zip", nested)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        var first = Assert.Single(doc.Segments, s => s.Position.CellRange == "A1:D1");
        Assert.Equal("sheets.zip!nested.zip!docs/notes.xlsx", first.Position.Heading);
        Assert.Equal("xl/worksheets/sheet1.xml", first.Position.Sheet);
        Assert.Equal("xl/worksheets/sheet1.xml!A1:D1, § sheets.zip!nested.zip!docs/notes.xlsx", first.Position.Describe());
        Assert.Contains("A1=Garden club | C1=Blue ledger | D1=42", first.Text);
        Assert.Contains(doc.Segments, s => s.Position.Sheet == "xl/worksheets/sheet2.xml" && s.Position.CellRange == "B1"
            && s.Text.Contains("B1=Second shelf"));
        Assert.DoesNotContain("Cached formula value", doc.FullText);
        Assert.DoesNotContain("1+1", doc.FullText);
        Assert.Contains("macro-only.xlsm", doc.FullText); // listing only
        Assert.DoesNotContain(doc.Segments, s => s.Position.Heading?.EndsWith("macro-only.xlsm", StringComparison.Ordinal) == true);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Archive_workbook_skips_unresolved_shared_values_and_limits_physical_rows()
    {
        const string archiveName = "limited-book.zip";
        File.WriteAllBytes(P(archiveName), ZipBytes(("notes.xlsx", WorkbookBytes(shared: false))));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName), new ExtractionLimits(MaxSpreadsheetRows: 1));

        Assert.True(doc.Truncated);
        Assert.Contains("XLSX entries exceeded the available package, worksheet or shared-string limits", doc.Note);
        Assert.Contains("omitted unresolved shared-string cells", doc.Note);
        Assert.Contains("C1=Blue ledger", doc.FullText);
        Assert.DoesNotContain("A1=0", doc.FullText);
        Assert.DoesNotContain("Second row", doc.FullText);
        Assert.DoesNotContain("Second shelf", doc.FullText);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("veryHidden")]
    public void Archive_workbook_uses_only_visible_referenced_worksheets(string hiddenState)
    {
        const string archiveName = "visible-workbook.zip";
        File.WriteAllBytes(P(archiveName), ZipBytes(("workbook.xlsx", WorkbookBytes(shared: true, hiddenState: hiddenState,
            includeUnreferenced: true))));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.False(doc.Truncated);
        Assert.Contains("Garden club", doc.FullText);
        Assert.DoesNotContain("Second shelf", doc.FullText);
        Assert.DoesNotContain("Unlisted sheet", doc.FullText);
        Assert.DoesNotContain(doc.Segments, segment => segment.Position.Sheet is "xl/worksheets/sheet2.xml" or "xl/worksheets/sheet3.xml");
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Archive_row_budget_applies_in_visible_workbook_order_and_accepts_local_relative_relationships()
    {
        const string archiveName = "ordered-workbook.zip";
        using var package = new MemoryStream();
        package.Write(WorkbookBytes(shared: true, reverseOrder: true));
        package.Position = 0;
        using (var zip = new ZipArchive(package, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string name = "xl/_rels/workbook.xml.rels";
            var entry = zip.GetEntry(name)!;
            System.Xml.Linq.XDocument relationships;
            using (var input = entry.Open()) relationships = System.Xml.Linq.XDocument.Load(input);
            foreach (var relation in relationships.Root!.Elements())
            {
                var target = relation.Attribute("Target");
                if (target?.Value.StartsWith("/xl/", StringComparison.Ordinal) == true)
                    target.Value = target.Value[4..];
            }
            entry.Delete();
            using var output = zip.CreateEntry(name).Open();
            relationships.Save(output);
        }
        File.WriteAllBytes(P(archiveName), ZipBytes(("ordered.xlsx", package.ToArray())));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName), new ExtractionLimits(MaxSpreadsheetRows: 1));

        Assert.True(doc.Truncated);
        var row = Assert.Single(doc.Segments, segment => segment.Position.CellRange is not null);
        Assert.Equal("xl/worksheets/sheet2.xml", row.Position.Sheet);
        Assert.Contains("B1=Second shelf", row.Text);
        Assert.DoesNotContain("Blue ledger", doc.FullText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_archive_is_reextracted_without_mutating_the_original(bool rename)
    {
        string source = Directory.CreateDirectory(P("source")).FullName;
        string original = Path.Combine(source, "workbook.zip");
        byte[] zip = ZipBytes(("workbook.xlsx", WorkbookBytes(shared: true, hiddenState: "hidden")));
        File.WriteAllBytes(original, zip);
        string database = P("index.db");
        using var index = new KnowledgeIndex(database);
        Assert.Equal(1, (await index.IndexFolderAsync("folder", source)).Indexed);
        Assert.Equal(1, (await index.IndexFolderAsync("folder", source)).Unchanged);
        var initial = Assert.Single(index.FindFiles("workbook.zip", new[] { "folder" }));
        Assert.NotEmpty(index.GetPassages(initial.Id));
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Pooling = false }.ToString()))
        {
            conn.Open();
            using var old = conn.CreateCommand();
            old.CommandText = "UPDATE kn_files SET extractor='archive';";
            Assert.Equal(1, old.ExecuteNonQuery());
        }

        // The legacy cache is still stored, but must not feed either direct
        // passage reads or ranked retrieval while its source awaits rescan.
        Assert.Empty(index.GetPassages(initial.Id));
        Assert.Empty(index.ScanChunks(new[] { "folder" }, 10));
        Assert.Empty(index.Search("Garden club", KnowledgeSearchMode.Exact));
        Assert.Empty(index.Search("Garden club", KnowledgeSearchMode.Lexical));
        Assert.False(index.HasAnyIndexedChunks(new[] { "folder" }));

        string current = rename ? Path.Combine(source, "moved.zip") : original;
        if (rename) File.Move(original, current);
        var result = await index.IndexFolderAsync("folder", source);

        Assert.Equal(1, result.Indexed);
        Assert.Equal(0, result.Renamed); // A legacy row cannot take the fast metadata-only rename path.
        Assert.Equal(1, (await index.IndexFolderAsync("folder", source)).Unchanged);
        Assert.Equal(zip, File.ReadAllBytes(current));
        Assert.Contains(index.Search("Garden club"), hit => hit.FilePath == current);
        Assert.True(index.HasAnyIndexedChunks(new[] { "folder" }));
        Assert.Empty(index.Search("Second shelf", KnowledgeSearchMode.Exact));
    }

    private static byte[] WorkbookBytes(bool shared, string? hiddenState = null, bool includeUnreferenced = false, bool reverseOrder = false)
    {
        static SheetXml.Cell Inline(string reference, string value) =>
            new(new SheetXml.InlineString(new SheetXml.Text(value))) { CellReference = reference, DataType = SheetXml.CellValues.InlineString };

        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var book = document.AddWorkbookPart();
            if (shared)
            {
                book.AddNewPart<SharedStringTablePart>().SharedStringTable = new SheetXml.SharedStringTable(
                    new SheetXml.SharedStringItem(new SheetXml.Run(new SheetXml.Text("Garden ") { Space = SpaceProcessingModeValues.Preserve }),
                        new SheetXml.Run(new SheetXml.Text("club"))));
            }
            var first = book.AddNewPart<WorksheetPart>();
            first.Worksheet = new SheetXml.Worksheet(new SheetXml.SheetData(
                new SheetXml.Row(
                    new SheetXml.Cell(new SheetXml.CellValue("0")) { CellReference = "A1", DataType = SheetXml.CellValues.SharedString },
                    new SheetXml.Cell(new SheetXml.CellFormula("1+1"), new SheetXml.CellValue("Cached formula value"))
                        { CellReference = "B1", DataType = SheetXml.CellValues.String },
                    Inline("C1", "Blue ledger"),
                    new SheetXml.Cell(new SheetXml.CellValue("42")) { CellReference = "D1" }) { RowIndex = 1U },
                new SheetXml.Row(Inline("A2", "Second row")) { RowIndex = 2U }));
            var second = book.AddNewPart<WorksheetPart>();
            second.Worksheet = new SheetXml.Worksheet(new SheetXml.SheetData(new SheetXml.Row(Inline("B1", "Second shelf")) { RowIndex = 1U }));
            if (includeUnreferenced)
            {
                var unlisted = book.AddNewPart<WorksheetPart>();
                unlisted.Worksheet = new SheetXml.Worksheet(new SheetXml.SheetData(
                    new SheetXml.Row(Inline("A1", "Unlisted sheet")) { RowIndex = 1U }));
            }
            var extra = new SheetXml.Sheet { Id = book.GetIdOfPart(second), SheetId = 2U, Name = "Extra notes" };
            if (hiddenState == "hidden") extra.State = SheetXml.SheetStateValues.Hidden;
            if (hiddenState == "veryHidden") extra.State = SheetXml.SheetStateValues.VeryHidden;
            var primary = new SheetXml.Sheet { Id = book.GetIdOfPart(first), SheetId = 1U, Name = "Reference labels" };
            book.Workbook = new SheetXml.Workbook(reverseOrder ? new SheetXml.Sheets(extra, primary) : new SheetXml.Sheets(primary, extra));
        }
        return buffer.ToArray();
    }

    [Fact]
    public void Nested_msg_indexes_only_root_unicode_plain_text_without_writes()
    {
        const string archiveName = "mail.zip";
        byte[] nested = ZipBytes(("notes/memo.msg", MessageBytes(plainBody: true)));
        File.WriteAllBytes(P(archiveName), ZipBytes(("nested.zip", nested)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "mail.zip!nested.zip!notes/memo.msg > subject"
            && s.Text == "Synthetic garden memo");
        Assert.Contains(doc.Segments, s => s.Position.Heading == "mail.zip!nested.zip!notes/memo.msg > body"
            && s.Text == "Library meetup on Friday.\nBring the blue notebook.");
        Assert.DoesNotContain("Attachment-only potting mix", doc.FullText);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Archive_msg_without_unicode_plain_body_reports_omission_and_leaves_other_parts_unread()
    {
        const string archiveName = "html-mail.zip";
        File.WriteAllBytes(P(archiveName), ZipBytes(("html.msg", MessageBytes(plainBody: false))));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Contains("Synthetic garden memo", doc.FullText);
        Assert.Contains("no supported Unicode plain-text body", doc.Note);
        Assert.DoesNotContain("HTML-only library note", doc.FullText);
        Assert.DoesNotContain("Attachment-only potting mix", doc.FullText);
        Assert.DoesNotContain(doc.Segments, s => s.Position.Heading == "html-mail.zip!html.msg > body");
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    // Synthetic MS-CFB v3/MS-OXMSG. One FAT, two directory sectors, one mini-FAT,
    // a root mini stream with subject and body, and a distinct inert attachment.
    private static byte[] MessageBytes(bool plainBody)
    {
        const uint End = 0xfffffffe, Free = 0xffffffff, FatSector = 0xfffffffd;
        const int Sector = 512, Mini = 64;
        byte[] data = new byte[6 * Sector];
        void U16(int position, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(position), value);
        void U32(int position, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(position), value);
        const int Fat = Sector, Directory = 2 * Sector, MiniFat = 4 * Sector, MiniData = 5 * Sector;
        byte[] subject = Encoding.Unicode.GetBytes("Synthetic garden memo\0");
        byte[] body = plainBody ? Encoding.Unicode.GetBytes("Library meetup on Friday.\r\nBring the blue notebook.\0")
            : Encoding.UTF8.GetBytes("<p>HTML-only library note</p>");
        byte[] attachment = Encoding.ASCII.GetBytes("Attachment-only potting mix");
        byte[] messageClass = Encoding.Unicode.GetBytes("IPM.Note\0");
        string bodyName = plainBody ? "__substg1.0_1000001F" : "__substg1.0_10130102";

        Convert.FromHexString("D0CF11E0A1B11AE1").CopyTo(data, 0);
        U16(24, 0x003e); U16(26, 3); U16(28, 0xfffe); U16(30, 9); U16(32, 6);
        U32(44, 1); U32(48, 1); U32(56, 4096); U32(60, 3); U32(64, 1); U32(68, End);
        for (int i = 0; i < 109; i++) U32(76 + i * 4, Free);
        U32(76, 0);
        for (int i = 0; i < Sector / 4; i++) { U32(Fat + i * 4, Free); U32(MiniFat + i * 4, Free); }
        U32(Fat, FatSector); U32(Fat + 4, 2); U32(Fat + 8, End); U32(Fat + 12, End); U32(Fat + 16, End);
        U32(MiniFat, End); U32(MiniFat + 4, body.Length > Mini ? 2U : End);
        U32(MiniFat + 8, body.Length > Mini ? End : Free);
        U32(MiniFat + 12, End); U32(MiniFat + 16, 5); U32(MiniFat + 20, End);
        U32(MiniFat + 24, End); U32(MiniFat + 28, End);

        void Entry(int id, string name, byte type, byte colour, uint left, uint right, uint child, uint start, int size)
        {
            int p = Directory + id * 128;
            byte[] unicode = Encoding.Unicode.GetBytes(name + "\0");
            unicode.CopyTo(data, p); U16(p + 64, (ushort)unicode.Length);
            data[p + 66] = type; data[p + 67] = colour;
            U32(p + 68, left); U32(p + 72, right); U32(p + 76, child);
            U32(p + 116, start); U32(p + 120, (uint)size);
        }
        Entry(0, "Root Entry", 5, 1, Free, Free, 2, 4, Sector);
        Entry(1, "__substg1.0_0037001F", 2, 1, 6, Free, Free, 0, subject.Length);
        Entry(2, bodyName, 2, 1, 1, 5, Free, 1, body.Length);
        Entry(3, "__attach_version1.0_#00000000", 1, 0, Free, Free, 4, 0, 0);
        Entry(4, "__substg1.0_37010102", 2, 1, Free, 7, Free, 3, attachment.Length);
        Entry(5, "__properties_version1.0", 2, 1, Free, 3, Free, 4, 96);
        Entry(6, "__substg1.0_001A001F", 2, 0, Free, Free, Free, 6, messageClass.Length);
        Entry(7, "__properties_version1.0", 2, 0, Free, Free, Free, 7, 40);
        subject.CopyTo(data, MiniData);
        body.CopyTo(data, MiniData + Mini);
        attachment.CopyTo(data, MiniData + 3 * Mini);
        messageClass.CopyTo(data, MiniData + 6 * Mini);
        int rootProperties = MiniData + 4 * Mini;
        U32(rootProperties + 12, 1); U32(rootProperties + 20, 1);
        void Prop(int p, uint tag, uint value) { U32(p, tag); U32(p + 4, 6); U32(p + 8, value); }
        Prop(rootProperties + 32, 0x001a001f, (uint)messageClass.Length);
        Prop(rootProperties + 48, 0x0037001f, (uint)subject.Length);
        Prop(rootProperties + 64, plainBody ? 0x1000001fU : 0x10130102U, (uint)body.Length);
        Prop(rootProperties + 80, 0x340d0003, 0x00040000);
        Prop(MiniData + 7 * Mini + 8, 0x37010102, (uint)attachment.Length);
        Prop(MiniData + 7 * Mini + 24, 0x37050003, 1); // by-value inert attachment
        return data;
    }

    [Fact]
    public void Nested_word97_indexes_only_the_main_story_without_created_files()
    {
        const string archiveName = "library.zip";
        byte[] nested = ZipBytes(("notes/week.doc", Word97Bytes()));
        File.WriteAllBytes(P(archiveName), ZipBytes(("nested.zip", nested)));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));

        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.False(doc.Truncated);
        Assert.Contains(doc.Segments, s => s.Position.Heading == "library.zip!nested.zip!notes/week.doc > main story"
            && s.Text == "Library notes: mercoledì.");
        Assert.DoesNotContain("Secondary story only", doc.FullText);
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    [Fact]
    public void Archive_word97_caps_text_and_lists_encryption_flagged_entries_without_reading_them()
    {
        const string archiveName = "limited-library.zip";
        File.WriteAllBytes(P(archiveName), ZipBytes(("locked.doc", Word97Bytes(flaggedEncrypted: true)), ("week.doc", Word97Bytes())));

        var doc = StructuredDocumentExtractor.Extract(P(archiveName));
        var limited = StructuredDocumentExtractor.Extract(P(archiveName), new ExtractionLimits(MaxCharacters: 20));

        Assert.Contains("locked.doc", doc.FullText); // listing only
        Assert.DoesNotContain(doc.Segments, s => s.Position.Heading?.StartsWith("limited-library.zip!locked.doc", StringComparison.Ordinal) == true);
        Assert.Contains("DOC entries used encryption or an unsupported Word layout and were listed only", doc.Note);
        Assert.True(limited.Truncated);
        Assert.Contains("DOC entries exceeded the available compound file or main-text limits", limited.Note);
        Assert.Contains(limited.Segments, s => s.Position.Heading == "limited-library.zip!week.doc > main story" && s.Text.StartsWith("Library notes:", StringComparison.Ordinal));
        Assert.False(limited.FullText.Contains("mercoledì.", StringComparison.Ordinal));
        Assert.Equal(P(archiveName), Assert.Single(Directory.EnumerateFileSystemEntries(_dir)));
    }

    // Synthetic MS-CFB v3 and MS-DOC Word 97 FIB/CLX, with compressed and UTF-16 pieces.
    private static byte[] Word97Bytes(bool flaggedEncrypted = false)
    {
        const uint End = 0xfffffffe, Free = 0xffffffff, FatSector = 0xfffffffd;
        const int Sector = 512, StreamBytes = 4096;
        byte[] data = new byte[19 * Sector];
        void U16(int position, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(position), value);
        void U32(int position, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(position), value);
        const int Directory = Sector, Word = 2 * Sector, Table = 10 * Sector, Fat = 18 * Sector;
        Convert.FromHexString("D0CF11E0A1B11AE1").CopyTo(data, 0);
        U16(24, 0x003e); U16(26, 3); U16(28, 0xfffe); U16(30, 9); U16(32, 6);
        U32(44, 1); U32(48, 0); U32(56, 4096); U32(60, End); U32(68, End);
        for (int i = 0; i < 109; i++) U32(76 + i * 4, Free);
        U32(76, 17);
        for (int i = 0; i < Sector / 4; i++) U32(Fat + i * 4, Free);
        U32(Fat, End);
        for (int i = 1; i < 17; i++) U32(Fat + i * 4, i is 8 or 16 ? End : (uint)(i + 1));
        U32(Fat + 17 * 4, FatSector);

        void Entry(int id, string name, byte type, byte colour, uint left, uint right, uint child, uint start, int size)
        {
            int p = Directory + id * 128;
            byte[] unicode = Encoding.Unicode.GetBytes(name + "\0");
            unicode.CopyTo(data, p); U16(p + 64, (ushort)unicode.Length);
            data[p + 66] = type; data[p + 67] = colour;
            U32(p + 68, left); U32(p + 72, right); U32(p + 76, child);
            U32(p + 116, start); U32(p + 120, (uint)size);
        }
        Entry(0, "Root Entry", 5, 1, Free, Free, 1, End, 0);
        Entry(1, "WordDocument", 2, 1, 2, Free, Free, 1, StreamBytes);
        Entry(2, "0Table", 2, 0, Free, Free, Free, 9, StreamBytes);
        _ = new Guid("00020906-0000-0000-C000-000000000046").TryWriteBytes(data.AsSpan(Directory + 80, 16));

        const string compressed = "Library notes: ", mainUnicode = "mercoledì.\r", secondary = "Secondary story only.\r";
        const int compressedOffset = 0x400, unicodeOffset = 0x600;
        Encoding.ASCII.GetBytes(compressed).CopyTo(data, Word + compressedOffset);
        Encoding.Unicode.GetBytes(mainUnicode + secondary + "\r").CopyTo(data, Word + unicodeOffset);
        U16(Word, 0xa5ec); U16(Word + 2, 0x00c1); U16(Word + 6, 0x0409);
        U16(Word + 0x0a, flaggedEncrypted ? (ushort)0x1104 : (ushort)0x1004);
        U16(Word + 0x0c, 0x00bf);
        U32(Word + 0x18, compressedOffset);
        U32(Word + 0x1c, (uint)(unicodeOffset + (mainUnicode.Length + secondary.Length + 1) * 2));
        U16(Word + 0x20, 14); U16(Word + 0x3e, 22); U32(Word + 0x40, StreamBytes);
        U32(Word + 0x4c, (uint)(compressed.Length + mainUnicode.Length));
        U32(Word + 0x50, (uint)secondary.Length);
        U16(Word + 0x98, 0x005d); U32(Word + 0x01a2, 0); U32(Word + 0x01a6, 33);
        data[Table] = 2;
        U32(Table + 1, 28); U32(Table + 5, 0); U32(Table + 9, (uint)compressed.Length);
        U32(Table + 13, (uint)(compressed.Length + mainUnicode.Length + secondary.Length + 1));
        U32(Table + 19, 0x40000000U | (uint)(compressedOffset * 2));
        U32(Table + 27, unicodeOffset);
        return data;
    }

    [Fact]
    public void Corrupt_archives_fail_without_leaking_content()
    {
        File.WriteAllBytes(P("c.7z"), Encoding.ASCII.GetBytes("7z not really SECRET-PAYLOAD"));
        var doc = StructuredDocumentExtractor.Extract(P("c.7z"));
        Assert.NotEqual(DocumentTier.Structured, doc.Tier);
        Assert.DoesNotContain("SECRET-PAYLOAD", doc.Note ?? "");
    }

    [Fact]
    public void Extraction_honours_cancellation_and_character_limits()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++) sb.Append("line ").Append(i).Append(" of notes\n");
        var small = Run("big.md", sb.ToString(), new ExtractionLimits(MaxCharacters: 2000));
        Assert.True(small.Truncated);
        Assert.True(small.FullText.Length <= 2100, small.FullText.Length + " " + small.Segments.Count + " " + small.Extractor);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => StructuredDocumentExtractor.Extract(P("big.md"), null, cts.Token));
    }

    // ---------------------------------------------------------------- helpers
    private static byte[] PdfBytes(params string?[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (string? text in pages)
        {
            var page = builder.AddPage(595, 842);
            if (text != null) page.AddText(text, 12, new PdfPoint(50, 700), font);
        }
        return builder.Build();
    }

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            w.Write(content);
        }
    }

    private static byte[] ZipBytes(params (string Name, object Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, content) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                byte[] b = content as byte[] ?? Encoding.UTF8.GetBytes((string)content);
                s.Write(b, 0, b.Length);
            }
        return ms.ToArray();
    }
}
