using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Server.Knowledge;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveOfficePackageReaderTests
{
    private const string PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRel = "http://purl.oclc.org/ooxml/officeDocument/relationships";
    private const string SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string StrictSheetNs = "http://purl.oclc.org/ooxml/spreadsheetml/main";
    private const string PptNs = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string StrictPptNs = "http://purl.oclc.org/ooxml/presentationml/main";
    private const string StrictDrawingNs = "http://purl.oclc.org/ooxml/drawingml/main";
    private const string SheetPart = "xl/worksheets/report.xml";
    private const string BookRels = "xl/_rels/workbook.xml.rels";
    private const string SharedPart = "xl/sharedStrings.xml";

    private static MemoryStream Zip(IEnumerable<KeyValuePair<string, string>> parts)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var part in parts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(part.Key).Open(), new UTF8Encoding(false));
                writer.Write(part.Value);
            }
        stream.Position = 0;
        return stream;
    }

    private static string Rels(string items) => $"<Relationships xmlns='{PackageRel}'>{items}</Relationships>";
    private static string Relation(string id, string kind, string target, string ns = Rel) =>
        $"<Relationship Id='{id}' Type='{ns}/{kind}' Target='{target}'/>";
    private static string Sheet(string rows, string ns = SheetNs) =>
        $"<worksheet xmlns='{ns}'><sheetData>{rows}</sheetData></worksheet>";
    private static string NamedSheet(string id, string state = "") =>
        $"<sheet name='{id}' sheetId='1' r:id='{id}'{state}/>";
    private static string Book(string sheets, string ns = SheetNs, string rel = Rel) =>
        $"<workbook xmlns='{ns}' xmlns:r='{rel}'><sheets>{sheets}</sheets></workbook>";

    private static Dictionary<string, string> Workbook(string rows = "<row r='1'><c r='A1'><v>17</v></c></row>") =>
        new()
        {
            ["[Content_Types].xml"] = "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'/>",
            ["_rels/.rels"] = Rels(Relation("book", "officeDocument", "xl/workbook.xml")),
            ["xl/workbook.xml"] = Book(NamedSheet("report")),
            [BookRels] = Rels(Relation("report", "worksheet", "worksheets/report.xml")),
            [SheetPart] = Sheet(rows)
        };

    private const string StyledReportPart = "xl/worksheets/Report_2026-Q4.xml";

    private static Dictionary<string, string> StyledWorkbook(string firstRows, string laterRows)
    {
        var parts = Workbook(firstRows);
        parts["[Content_Types].xml"] =
            "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'>" +
            "<Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>" +
            "<Default Extension='xml' ContentType='application/xml'/>" +
            "<Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/>" +
            "<Override PartName='/xl/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml'/>" +
            "<Override PartName='/" + SheetPart + "' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/>" +
            "<Override PartName='/" + StyledReportPart + "' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/>" +
            "</Types>";
        parts["xl/workbook.xml"] = Book(NamedSheet("report") +
            "<sheet name='Quarterly report' sheetId='2' r:id='quarter' state='visible'/>");
        parts[BookRels] = Rels(Relation("report", "worksheet", "worksheets/report.xml") +
            $"<Relationship Id='quarter' Type='{Rel}/worksheet' TargetMode='Internal' Target='worksheets/Report_2026-Q4.xml'/>" +
            Relation("styles", "styles", "styles.xml"));
        parts["xl/styles.xml"] = $"<styleSheet xmlns='{SheetNs}'>" +
            "<fonts count='1'><font/></fonts>" +
            "<fills count='2'><fill><patternFill patternType='none'/></fill><fill><patternFill patternType='gray125'/></fill></fills>" +
            "<borders count='1'><border/></borders>" +
            "<cellStyleXfs count='1'><xf numFmtId='0' fontId='0' fillId='0' borderId='0'/></cellStyleXfs>" +
            "<cellXfs count='2'><xf numFmtId='0' fontId='0' fillId='0' borderId='0' xfId='0'/>" +
            "<xf numFmtId='9' fontId='0' fillId='0' borderId='0' xfId='0' applyNumberFormat='1'/></cellXfs>" +
            "<cellStyles count='1'><cellStyle name='Normal' xfId='0' builtinId='0'/></cellStyles></styleSheet>";
        parts[StyledReportPart] = Sheet(laterRows);
        return parts;
    }

    [Fact]
    public void Workbook_styled_empty_and_formula_only_rows_do_not_create_citations()
    {
        var parts = StyledWorkbook(
            "<row r='1'><c r='A1' s='1'/><c r='C1'><f>1+2</f><v>3</v></c>" +
            "<c r='D1' t='inlineStr'><is><t/></is></c></row>",
            "<row r='12'><c s='1'/><c t='inlineStr'><is><t>Quarterly stationery</t></is></c></row>");
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default) { ArchiveMemberPath = ["report.xlsx"] };
        Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        var segment = Assert.Single(sink.Build("fixture.xlsx", "archive").Segments);
        Assert.Equal("B12=Quarterly stationery", segment.Text);
        Assert.Equal("B12", segment.Position.CellRange);
        Assert.Equal(StyledReportPart, segment.Position.Sheet);
        Assert.Equal(new[] { "report.xlsx" }, segment.Position.ArchiveMemberPath.ToArray());
        long visitedXmlBytes = new[] { "_rels/.rels", "xl/workbook.xml", BookRels, SheetPart, StyledReportPart }
            .Sum(name => (long)Encoding.UTF8.GetByteCount(parts[name]));
        Assert.Equal(visitedXmlBytes, sink.ExpandedBytes); // the stylesheet was not opened
    }

    [Theory]
    [InlineData(SheetNs, Rel)]
    [InlineData(StrictSheetNs, StrictRel)]
    public void Workbook_excludes_hidden_rows_and_columns_without_moving_cell_citations(string ns, string rel)
    {
        var parts = Workbook();
        parts["xl/workbook.xml"] = Book(NamedSheet("report"), ns, rel);
        parts[SheetPart] = Sheet(
            "<row r='4' hidden='true'><c r='A4' t='inlineStr'><is><t>Hidden row</t></is></c></row>" +
            "<row r='7' hidden='false'><c t='inlineStr'><is><t>Visible first</t></is></c>" +
            "<c t='inlineStr'><is><t>Hidden B</t></is></c><c r='C7' t='inlineStr'><is><t>Hidden C</t></is></c>" +
            "<c t='inlineStr'><is><t>Hidden D</t></is></c><c t='inlineStr'><is><t>Visible E</t></is></c></row>" +
            "<row r='8' hidden='0'><c r='XFC8'><v>23</v></c><c r='XFD8'><v>24</v></c></row>", ns)
            .Replace("<sheetData>", "<cols><col min='2' max='3' hidden='1'/>" +
                "<col min='3' max='4' hidden='true'/><col min='3' max='3' hidden='false'/>" +
                "<col min='16384' max='16384' hidden='1'/></cols><sheetData>", StringComparison.Ordinal);

        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default) { ArchiveMemberPath = ["notes.zip", "report.xlsx"] };
        Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        var doc = sink.Build("fixture.xlsx", "archive");
        Assert.Equal("A7=Visible first | E7=Visible E\nXFC8=23", doc.FullText);
        Assert.Equal(new[] { "A7:E7", "XFC8" }, doc.Segments.Select(segment => segment.Position.CellRange));
        Assert.All(doc.Segments, segment =>
        {
            Assert.Equal(SheetPart, segment.Position.Sheet);
            Assert.Equal(new[] { "notes.zip", "report.xlsx" }, segment.Position.ArchiveMemberPath.ToArray());
        });
    }

    [Theory]
    [InlineData("min='2' max='1' hidden='true'")]
    [InlineData("min='2' max='16385' hidden='1'")]
    [InlineData("min='1' max='1' hidden='unknown'")]
    public void Workbook_ambiguous_column_visibility_omits_only_that_worksheet(string attributes)
    {
        var parts = StyledWorkbook("<row r='1'><c r='A1'><v>17</v></c></row>",
            "<row r='4'><c r='E4'><v>23</v></c></row>");
        parts[SheetPart] = parts[SheetPart].Replace("<sheetData>",
            "<cols><col " + attributes + "/></cols><sheetData>", StringComparison.Ordinal);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        var doc = sink.Build("fixture.xlsx", "archive");
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("E4=23", segment.Text);
        Assert.Equal(StyledReportPart, segment.Position.Sheet);
        Assert.Contains("ambiguous column visibility", doc.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Workbook_exhausted_shared_text_budget_does_not_open_a_later_visible_sheet()
    {
        const string unread = "xl/worksheets/later.xml";
        var parts = StyledWorkbook(
            "<row r='1'><c r='A1' t='inlineStr'><is><t>first</t></is></c></row>",
            "<row r='3'><c r='A3' t='inlineStr'><is><t>retained prefix and remainder</t></is></c></row>");
        parts["xl/workbook.xml"] = parts["xl/workbook.xml"].Replace("</sheets>",
            "<sheet name='Later' sheetId='3' r:id='later' state='visible'/></sheets>", StringComparison.Ordinal);
        parts[BookRels] = parts[BookRels].Replace("</Relationships>",
            Relation("later", "worksheet", "worksheets/later.xml") + "</Relationships>", StringComparison.Ordinal);
        parts["[Content_Types].xml"] = parts["[Content_Types].xml"].Replace("</Types>",
            "<Override PartName='/" + unread + "' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>",
            StringComparison.Ordinal);
        parts[unread] = Sheet("<row r='1'><c r='A1' t='inlineStr'><is><t>later visible text</t></is></c></row>");
        using var zip = Zip(parts);
        var sink = new ExtractionSink(new ExtractionLimits(MaxCharacters: 20), default);
        Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.True(sink.Exhausted);
        var doc = sink.Build("fixture.xlsx", "archive");
        Assert.True(doc.Truncated);
        Assert.Collection(doc.Segments,
            first => { Assert.Equal("A1=first", first.Text); Assert.Equal(SheetPart, first.Position.Sheet); },
            second => { Assert.Equal("A3=retained", second.Text); Assert.Equal("A3", second.Position.CellRange);
                Assert.Equal(StyledReportPart, second.Position.Sheet); });
        long visitedXmlBytes = new[] { "_rels/.rels", "xl/workbook.xml", BookRels, SheetPart, StyledReportPart }
            .Sum(name => (long)Encoding.UTF8.GetByteCount(parts[name]));
        Assert.Equal(visitedXmlBytes, sink.ExpandedBytes); // later sheet must not be opened
    }

    private static string Slide(string data, string p = PptNs, string a = DrawingNs) =>
        $"<p:sld xmlns:p='{p}' xmlns:a='{a}'>{data}</p:sld>";
    private static string Paragraph(string text) => $"<a:p><a:r><a:t>{text}</a:t></a:r></a:p>";
    private static string ShapeMarkup(string paragraphs) =>
        "<p:sp><p:nvSpPr><p:cNvPr id='2' name='Text'/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/>" +
        "<p:txBody><a:bodyPr/><a:lstStyle/>" + paragraphs + "</p:txBody></p:sp>";
    private static string ShapeTreeMarkup(string owners) =>
        "<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id='1' name=''/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>" +
        "<p:grpSpPr/>" + owners + "</p:spTree></p:cSld>";
    private static string ShapeSlide(string paragraphs, string p = PptNs, string a = DrawingNs) =>
        Slide(ShapeTreeMarkup(ShapeMarkup(paragraphs)), p, a);

    private const string PresentationRels = "ppt/_rels/presentation.xml.rels";
    private static Dictionary<string, string> Presentation(IEnumerable<int> liveSlides, bool strict = false)
    {
        string p = strict ? StrictPptNs : PptNs, r = strict ? StrictRel : Rel;
        string ids = string.Concat(liveSlides.Select((n, i) => $"<p:sldId id='{256 + i}' r:id='rSlide{n}'/>"));
        string links = string.Concat(liveSlides.Select(n => $"<Relationship Id='rSlide{n}' Type='{r}/slide' Target='slides/slide{n}.xml'/>"));
        return new()
        {
            ["[Content_Types].xml"] = "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'/>",
            ["_rels/.rels"] = $"<Relationships xmlns='{PackageRel}'><Relationship Id='rRoot' Type='{r}/officeDocument' Target='ppt/presentation.xml'/></Relationships>",
            ["ppt/presentation.xml"] = $"<p:presentation xmlns:p='{p}' xmlns:r='{r}'><p:sldIdLst>{ids}</p:sldIdLst></p:presentation>",
            [PresentationRels] = $"<Relationships xmlns='{PackageRel}'>{links}</Relationships>"
        };
    }

    private static long PresentationMetadataBytes(Dictionary<string, string> parts) =>
        new[] { "_rels/.rels", "ppt/presentation.xml", PresentationRels }.Sum(name => (long)Encoding.UTF8.GetByteCount(parts[name]));

    [Theory]
    [InlineData("[Content_Types].xml")]
    [InlineData("_rels/.rels")]
    [InlineData("xl/workbook.xml")]
    [InlineData(BookRels)]
    public void Workbook_without_required_metadata_does_not_emit_rows(string missing)
    {
        var parts = Workbook();
        parts.Remove(missing);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.Throws<InvalidDataException>(() => ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.Empty(sink.Build("fixture.xlsx", "archive").Segments);
    }

    [Theory]
    [InlineData("no-selection")]
    [InlineData("other-selection")]
    [InlineData("wrong-workbook-root")]
    [InlineData("unknown-sheet")]
    [InlineData("repeated-sheet")]
    [InlineData("absent-worksheet")]
    [InlineData("empty-target")]
    [InlineData("different-worksheet-part")]
    [InlineData("repeated-relationship")]
    [InlineData("empty-worksheet")]
    public void Workbook_incomplete_metadata_cannot_cite_orphan_text(string scenario)
    {
        var parts = Workbook();
        switch (scenario)
        {
            case "no-selection": parts["_rels/.rels"] = Rels(""); break;
            case "other-selection": parts["_rels/.rels"] = Rels(Relation("book", "officeDocument", "xl/other.xml")); break;
            case "wrong-workbook-root": parts["xl/workbook.xml"] = "<other/>"; break;
            case "unknown-sheet": parts["xl/workbook.xml"] = Book(NamedSheet("notRecorded")); break;
            case "repeated-sheet": parts["xl/workbook.xml"] = Book(NamedSheet("report") + NamedSheet("report")); break;
            case "absent-worksheet": parts.Remove(SheetPart); break;
            case "empty-target": parts[BookRels] = Rels(Relation("report", "worksheet", "")); break;
            case "different-worksheet-part": parts[BookRels] = Rels(Relation("report", "worksheet", "charts/report.xml")); break;
            case "repeated-relationship": parts[BookRels] = Rels(Relation("report", "worksheet", "worksheets/report.xml") +
                Relation("report", "worksheet", "worksheets/other.xml")); break;
            case "empty-worksheet": parts[SheetPart] = ""; break;
        }
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.Throws<InvalidDataException>(() => ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.Empty(sink.Build("fixture.xlsx", "archive").Segments);
    }

    [Fact]
    public void Strict_workbook_uses_only_visible_worksheet_and_joined_literal_runs()
    {
        var parts = Workbook();
        parts["_rels/.rels"] = Rels(Relation("book", "officeDocument", "/xl/workbook.xml", StrictRel));
        parts["xl/workbook.xml"] = Book(NamedSheet("chart") + NamedSheet("hidden", " state='veryHidden'") +
            NamedSheet("report", " state='visible'"), StrictSheetNs, StrictRel);
        parts[BookRels] = Rels(Relation("chart", "chartsheet", "charts/chart.xml", StrictRel) +
            Relation("hidden", "worksheet", "worksheets/hidden.xml", StrictRel) +
            Relation("report", "worksheet", "/xl/worksheets/report.xml", StrictRel) +
            Relation("strings", "sharedStrings", "sharedStrings.xml", StrictRel));
        parts[SharedPart] = $"<sst xmlns='{StrictSheetNs}'><si><r><t>public </t></r><r><t>literal</t></r></si></sst>";
        parts["xl/worksheets/hidden.xml"] = Sheet("<row r='1'><c r='A1'><v>hidden</v></c></row>", StrictSheetNs);
        parts[SheetPart] = Sheet("<row r='1'><c r='A1' t='s'><v>0</v></c>" +
            "<c r='B1' t='inlineStr'/><c r='C1' t='e'><v>error</v></c></row>", StrictSheetNs);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        var row = Assert.Single(sink.Build("fixture.xlsx", "archive").Segments);
        Assert.Equal("A1=public literal", row.Text);
        Assert.Equal(SheetPart, row.Position.Sheet);
        Assert.Equal("A1", row.Position.CellRange);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Workbook_shared_table_failure_keeps_verified_literal_cells(bool wrongRoot)
    {
        var parts = Workbook("<row r='1'><c r='A1' t='s'><v>0</v></c>" +
            "<c r='B1' t='s'/><c r='C1' t='s'><v>invalid index</v></c><c r='D1'><v>47</v></c></row>");
        parts[BookRels] = Rels(Relation("report", "worksheet", "worksheets/report.xml") +
            Relation("strings", "sharedStrings", "sharedStrings.xml"));
        parts[SharedPart] = wrongRoot ? "<wrong/>" : "<sst";
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.Contains("shared-string data could not be read", sink.Note);
        Assert.Contains("omitted unresolved shared-string cells", sink.Note);
        Assert.Equal("D1=47", Assert.Single(sink.Build("fixture.xlsx", "archive").Segments).Text);
    }

    [Fact]
    public void Workbook_row_budget_and_ambiguous_coordinates_are_reported()
    {
        var parts = Workbook("<row r='0'><c r='A1'><v>ambiguous</v></c></row>" +
            "<row r='2'><c r='A2'><v>123456789012345</v></c><c r='B2'><v>not included</v></c></row>" +
            "<row r='3'><c r='A3'><v>over row budget</v></c></row>");
        using var zip = Zip(parts);
        var sink = new ExtractionSink(new ExtractionLimits(MaxSpreadsheetRows: 2, SegmentCharacters: 11), default);
        Assert.False(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.Contains("omitted ambiguous cell coordinates", sink.Note);
        var row = Assert.Single(sink.Build("fixture.xlsx", "archive").Segments);
        Assert.Equal("A2=12345678", row.Text);
        Assert.Equal("A2", row.Position.CellRange);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Workbook_XML_limits_do_not_publish_incomplete_worksheet(bool tooManyNodes)
    {
        string repetitive = tooManyNodes ? string.Concat(Enumerable.Repeat("<extra/>", 100_001)) :
            new string(' ', 4_194_304);
        var parts = Workbook();
        parts[SheetPart] = Sheet("<row r='1'><c r='A1'><v>not committed</v></c></row>" + repetitive);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchiveWorkbookTextReader.Read(zip, sink, 8_000_000));
        Assert.Empty(sink.Build("fixture.xlsx", "archive").Segments);
    }

    [Theory]
    [InlineData("duplicate-part")]
    [InlineData("wrong-relations-root")]
    [InlineData("empty-sheets")]
    [InlineData("no-sheet-data")]
    public void Workbook_package_disposition_distinguishes_empty_from_invalid(string scenario)
    {
        var parts = Workbook();
        IEnumerable<KeyValuePair<string, string>> entries = parts;
        switch (scenario)
        {
            case "duplicate-part": entries = entries.Append(new(SheetPart, parts[SheetPart])); break;
            case "wrong-relations-root": parts[BookRels] = "<other/>"; break;
            case "empty-sheets": parts["xl/workbook.xml"] = Book(""); break;
            case "no-sheet-data": parts[SheetPart] = $"<worksheet xmlns='{SheetNs}'/>"; break;
        }
        using var zip = Zip(entries);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        if (scenario == "empty-sheets")
            Assert.True(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        else
            Assert.Throws<InvalidDataException>(() => ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.Empty(sink.Build("fixture.xlsx", "archive").Segments);
    }

    [Theory]
    [InlineData("_rels/.rels")]
    [InlineData("xl/workbook.xml")]
    [InlineData(BookRels)]
    [InlineData(SharedPart)]
    public void Workbook_reports_over_budget_metadata_but_preserves_small_independent_rows_when_possible(string limited)
    {
        var parts = Workbook();
        parts[BookRels] = Rels(Relation("report", "worksheet", "worksheets/report.xml") +
            Relation("strings", "sharedStrings", "sharedStrings.xml"));
        parts[SharedPart] = $"<sst xmlns='{SheetNs}'/>";
        // XML permits trailing whitespace; this is a valid but too-large part
        // for the remaining archive expansion allowance of this request.
        parts[limited] += new string(' ', 4000);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchiveWorkbookTextReader.Read(zip, sink, 3000));
        Assert.InRange(sink.ExpandedBytes, 1, 3000);
        var segments = sink.Build("fixture.xlsx", "archive").Segments;
        if (limited == SharedPart)
            Assert.Equal("A1=17", Assert.Single(segments).Text);
        else
            Assert.Empty(segments);
    }

    [Fact]
    public void Workbook_sheet_cap_keeps_earliest_visible_sheet_citations()
    {
        var parts = Workbook();
        parts.Remove(SheetPart);
        var sheets = new StringBuilder();
        var relations = new StringBuilder();
        for (int i = 1; i <= 257; i++)
        {
            string key = $"sheet{i}";
            sheets.Append($"<sheet name='{key}' sheetId='{i}' r:id='{key}'/>");
            relations.Append(Relation(key, "worksheet", $"worksheets/{key}.xml"));
            parts[$"xl/worksheets/{key}.xml"] = Sheet("<row r='1'><c r='A1'><v>19</v></c></row>");
        }
        parts["xl/workbook.xml"] = Book(sheets.ToString());
        parts[BookRels] = Rels(relations.ToString());
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        var segments = sink.Build("fixture.xlsx", "archive").Segments;
        Assert.Equal(256, segments.Count);
        Assert.Equal("xl/worksheets/sheet1.xml", segments[0].Position.Sheet);
        Assert.Equal("xl/worksheets/sheet256.xml", segments[^1].Position.Sheet);
    }

    [Fact]
    public void Workbook_character_limits_skip_unpublishable_cells_and_stop_after_exhaustion()
    {
        var parts = Workbook("<row r='1'><c r='A1'><v>123456</v></c><c r='B1'><v>not included</v></c></row>" +
            "<row r='2'><c r='A2'><v>also excluded</v></c></row>" +
            "<row r='3'><c r='A3'><v>never reached</v></c></row>");
        using var zip = Zip(parts);
        var sink = new ExtractionSink(new ExtractionLimits(MaxCharacters: 14, SegmentCharacters: 10), default);
        Assert.False(ArchiveWorkbookTextReader.Read(zip, sink, 1_000_000));
        Assert.True(sink.Exhausted);
        var segments = sink.Build("fixture.xlsx", "archive").Segments;
        Assert.Equal("A1=123456", segments[0].Text);
        Assert.Equal("A2=a", segments[1].Text);
        Assert.Equal("A2", segments[1].Position.CellRange);
    }

    [Fact]
    public void Workbook_and_slides_deny_over_limit_part_lists_and_pre_cancelled_reads()
    {
        var parts = Enumerable.Range(1, 1025)
            .ToDictionary(i => $"unread/part{i}.xml", _ => "<other/>");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        foreach (bool workbook in new[] { true, false })
        {
            Func<Stream, ExtractionSink, long, bool> read = workbook
                ? ArchiveWorkbookTextReader.Read : ArchivePresentationTextReader.Read;
            using var zip = Zip(parts);
            Assert.False(read(zip, new ExtractionSink(ExtractionLimits.Default, default), 1_000_000));
            zip.Position = 0;
            Assert.Throws<OperationCanceledException>(() =>
                read(zip, new ExtractionSink(ExtractionLimits.Default, cancelled.Token), 1_000_000));
        }
    }

    [Theory]
    [InlineData("types")]
    [InlineData("presentation")]
    [InlineData("relationships")]
    [InlineData("missing-live-slide")]
    [InlineData("empty-slide")]
    [InlineData("wrong-root")]
    [InlineData("wrong-namespace")]
    [InlineData("nested-text")]
    [InlineData("no-common")]
    [InlineData("duplicate-common")]
    [InlineData("duplicate-part")]
    public void Slides_reject_incomplete_or_ambiguous_parts_without_publishing_text(string condition)
    {
        var parts = Presentation([1]);
        const string part = "ppt/slides/slide1.xml";
        parts[part] = ShapeSlide(Paragraph("unpublished"));
        switch (condition)
        {
            case "types": parts.Remove("[Content_Types].xml"); break;
            case "presentation": parts.Remove("ppt/presentation.xml"); break;
            case "relationships": parts.Remove(PresentationRels); break;
            case "missing-live-slide": parts.Remove(part); break;
            case "empty-slide": parts[part] = ""; break;
            case "wrong-root": parts[part] = $"<p:layout xmlns:p='{PptNs}'/>"; break;
            case "wrong-namespace": parts[part] = Slide("<p:cSld/>", "urn:fixture"); break;
            case "nested-text": parts[part] = ShapeSlide(Paragraph("ordinary <a:r/>")); break;
            case "no-common": parts[part] = Slide(Paragraph("outside slide data")); break;
            case "duplicate-common": parts[part] = parts[part].Replace("</p:sld>", "<p:cSld/></p:sld>", StringComparison.Ordinal); break;
        }
        IEnumerable<KeyValuePair<string, string>> entries = parts;
        if (condition == "duplicate-part") entries = entries.Append(new(part, parts[part]));
        using var zip = Zip(entries);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        Assert.Empty(sink.Build("fixture.pptx", "archive").Segments);
    }

    [Fact]
    public void Strict_slide_tracks_part_identity_and_preserves_run_and_line_breaks()
    {
        var parts = Presentation([12], strict: true);
        const string part = "ppt/slides/slide12.xml";
        parts[part] = Slide(ShapeTreeMarkup(ShapeMarkup("<a:p/><a:p><a:r><a:t>one</a:t></a:r><a:r><a:t/></a:r><a:br/>" +
            "<a:r><a:t><![CDATA[two]]></a:t></a:r><a:tab/><a:r><a:t>three</a:t></a:r></a:p>" +
            "<a:p><a:r><a:t/></a:r></a:p>")) + Paragraph("outside"), StrictPptNs, StrictDrawingNs);
        parts["ppt/slides/slide012.xml"] = ShapeSlide(Paragraph("noncanonical"));
        parts["ppt/slides/slide2147483648.xml"] = Slide("<p:cSld/>");
        parts["ppt/slides/slideextra.xml"] = Slide("<p:cSld/>");
        parts["ppt/slides/slide.xml"] = Slide("<p:cSld/>");
        parts["ppt/slides/slide3.xml"] = Slide("<p:cSld/>");
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        var segment = Assert.Single(sink.Build("fixture.pptx", "archive").Segments);
        Assert.Equal("one\ntwo\tthree", segment.Text);
        Assert.Equal(part, segment.Position.Heading);
    }

    [Fact]
    public void Slide_depth_and_expanded_budget_leave_a_small_valid_sibling()
    {
        var parts = Presentation([1, 2, 3]);
        parts["ppt/slides/slide1.xml"] = Slide("<p:cSld>" + string.Concat(Enumerable.Repeat("<p:group>", 128)) +
            Paragraph("too deep") + string.Concat(Enumerable.Repeat("</p:group>", 128)) + "</p:cSld>");
        parts["ppt/slides/slide2.xml"] = ShapeSlide(Paragraph(new string('x', 5000)));
        parts["ppt/slides/slide3.xml"] = ShapeSlide(Paragraph("small retained"));
        long depthBytes = Encoding.UTF8.GetByteCount(parts["ppt/slides/slide1.xml"]);
        long smallBytes = Encoding.UTF8.GetByteCount(parts["ppt/slides/slide3.xml"]);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        long metadataBytes = PresentationMetadataBytes(parts);
        Assert.False(ArchivePresentationTextReader.Read(zip, sink, metadataBytes + depthBytes + smallBytes));
        var segment = Assert.Single(sink.Build("fixture.pptx", "archive").Segments);
        Assert.Equal("small retained", segment.Text);
        Assert.Equal("ppt/slides/slide3.xml", segment.Position.Heading);
        Assert.Equal(metadataBytes + depthBytes + smallBytes, sink.ExpandedBytes);
    }

    [Fact]
    public void Slide_count_is_bounded_and_package_order_does_not_change_the_limit()
    {
        var parts = Presentation(Enumerable.Range(1, 257));
        for (int slide = 257; slide >= 1; slide--)
            parts.Add($"ppt/slides/slide{slide}.xml", ShapeSlide(Paragraph("example")));
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        var segments = sink.Build("fixture.pptx", "archive").Segments;
        Assert.Equal(256, segments.Count);
        Assert.Equal("ppt/slides/slide1.xml", segments[0].Position.Heading);
        Assert.Equal("ppt/slides/slide256.xml", segments[^1].Position.Heading);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    public void Live_hidden_slides_and_unlisted_slides_are_not_searchable(string hide)
    {
        var parts = Presentation([3, 2, 1]);
        const string visibleFirst = "ppt/slides/slide3.xml", hidden = "ppt/slides/slide2.xml";
        const string visibleSecond = "ppt/slides/slide1.xml", unlisted = "ppt/slides/slide4.xml";
        parts[visibleSecond] = ShapeSlide(Paragraph("visible later"));
        parts[unlisted] = ShapeSlide(Paragraph("deleted draft notes"));
        parts[hidden] = ShapeSlide(Paragraph("hidden meeting notes"))
            .Replace("<p:sld ", $"<p:sld show='{hide}' ", StringComparison.Ordinal);
        parts[visibleFirst] = ShapeSlide(Paragraph("visible first"))
            .Replace("<p:sld ", "<p:sld show='true' ", StringComparison.Ordinal);
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        var result = sink.Build("fixture.pptx", "archive");
        Assert.Collection(result.Segments,
            first => { Assert.Equal("visible first", first.Text); Assert.Equal(visibleFirst, first.Position.Heading); },
            second => { Assert.Equal("visible later", second.Text); Assert.Equal(visibleSecond, second.Position.Heading); });
        Assert.DoesNotContain("hidden meeting notes", result.FullText);
        Assert.DoesNotContain("deleted draft notes", result.FullText);
        Assert.Equal(PresentationMetadataBytes(parts) + new[] { visibleFirst, hidden, visibleSecond }
            .Sum(name => (long)Encoding.UTF8.GetByteCount(parts[name])), sink.ExpandedBytes);
    }

    [Fact]
    public void Metadata_budget_stops_before_publishing_slide_text()
    {
        var parts = Presentation([1]);
        parts["ppt/slides/slide1.xml"] = ShapeSlide(Paragraph("visible"));
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.False(ArchivePresentationTextReader.Read(zip, sink, PresentationMetadataBytes(parts) - 1));
        Assert.Empty(sink.Build("fixture.pptx", "archive").Segments);
    }

    [Fact]
    public void Sdk_slide_proves_shape_and_ancestor_group_visibility_before_indexing()
    {
        using var buffer = new MemoryStream();
        using (var document = PresentationDocument.Create(buffer, PresentationDocumentType.Presentation))
        {
            var deck = document.AddPresentationPart();
            var slide = deck.AddNewPart<SlidePart>();
            slide.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
                GroupProperties(1), new P.GroupShapeProperties(),
                SdkShape(2, "visible textbox", textBox: true),
                SdkShape(3, "hidden shape", hidden: true),
                new P.GroupShape(GroupProperties(4, hidden: true), new P.GroupShapeProperties(),
                    new P.GroupShape(GroupProperties(5), new P.GroupShapeProperties(),
                        SdkShape(6, "child of hidden ancestor", hidden: false))),
                new P.GroupShape(GroupProperties(7), new P.GroupShapeProperties(),
                    SdkShape(8, "visible grouped placeholder", placeholder: true)),
                SdkShape(9, "visible sibling", hidden: false))));
            deck.Presentation = new P.Presentation(new P.SlideIdList(
                new P.SlideId { Id = 256U, RelationshipId = deck.GetIdOfPart(slide) }));
        }
        buffer.Position = 0;
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchivePresentationTextReader.Read(buffer, sink, 1_000_000));
        var segment = Assert.Single(sink.Build("fixture.pptx", "archive").Segments);
        Assert.Equal("visible textbox\nvisible grouped placeholder\nvisible sibling", segment.Text);
        Assert.Equal("ppt/slides/slide1.xml", segment.Position.Heading);
    }

    private static P.NonVisualGroupShapeProperties GroupProperties(uint id, bool? hidden = null)
    {
        var descriptor = new P.NonVisualDrawingProperties { Id = id, Name = "Group " + id };
        if (hidden is bool hide) descriptor.Hidden = hide;
        return new(descriptor, new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties());
    }

    private static P.Shape SdkShape(uint id, string text, bool? hidden = null, bool textBox = false, bool placeholder = false)
    {
        var descriptor = new P.NonVisualDrawingProperties { Id = id, Name = "Shape " + id };
        if (hidden is bool hide) descriptor.Hidden = hide;
        var app = new P.ApplicationNonVisualDrawingProperties();
        if (placeholder) app.Append(new P.PlaceholderShape());
        return new(new P.NonVisualShapeProperties(descriptor, new P.NonVisualShapeDrawingProperties { TextBox = textBox }, app),
            new P.ShapeProperties(), new P.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(new A.Run(new A.Text(text)))));
    }

    [Fact]
    public void Only_visible_inline_table_cells_contribute_owned_text()
    {
        var parts = Presentation([1]);
        const string inline = "http://schemas.openxmlformats.org/drawingml/2006/table";
        string Frame(int id, bool hidden, string first, string covered) =>
            $"<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id='{id}' name='Table' hidden='{(hidden ? 1 : 0)}'/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr>" +
            "<p:xfrm><a:off x='0' y='0'/><a:ext cx='100000' cy='100000'/></p:xfrm>" +
            $"<a:graphic><a:graphicData uri='{inline}'><a:tbl><a:tblGrid><a:gridCol w='50000'/><a:gridCol w='50000'/></a:tblGrid><a:tr h='10000'>" +
            $"<a:tc gridSpan='2'><a:txBody><a:bodyPr/><a:lstStyle/>{Paragraph(first)}</a:txBody><a:tcPr/></a:tc>" +
            $"<a:tc hMerge='1'><a:txBody><a:bodyPr/><a:lstStyle/>{Paragraph(covered)}</a:txBody><a:tcPr/></a:tc>" +
            "</a:tr></a:tbl></a:graphicData></a:graphic></p:graphicFrame>";
        parts["ppt/slides/slide1.xml"] = Slide(ShapeTreeMarkup(
            Frame(2, false, "visible table cell", "covered merged cell") + Frame(3, true, "hidden table frame", "hidden merged cell")));
        using var zip = Zip(parts);
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.True(ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        Assert.Equal("visible table cell", Assert.Single(sink.Build("fixture.pptx", "archive").Segments).Text);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sdk_vertical_table_merge_has_one_text_owner_and_exact_expanded_budget(bool enoughBudget)
    {
        const string part = "ppt/slides/slide1.xml";
        using var buffer = SdkVerticallyMergedDeck();
        long metadata, slideBytes;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Read, leaveOpen: true))
        {
            metadata = new[] { "_rels/.rels", "ppt/presentation.xml", PresentationRels }
                .Sum(path => zip.GetEntry(path)!.Length);
            slideBytes = zip.GetEntry(part)!.Length;
        }
        buffer.Position = 0;
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        Assert.Equal(enoughBudget, ArchivePresentationTextReader.Read(buffer, sink,
            metadata + slideBytes - (enoughBudget ? 0 : 1)));
        var segments = sink.Build("fixture.pptx", "archive").Segments;
        Assert.Equal(metadata + (enoughBudget ? slideBytes : 0), sink.ExpandedBytes);
        if (!enoughBudget) { Assert.Empty(segments); return; }
        var segment = Assert.Single(segments);
        Assert.Equal(part, segment.Position.Heading);
        Assert.Equal("Merged agenda\nFirst item\nSecond item", segment.Text);
    }

    private static MemoryStream SdkVerticallyMergedDeck()
    {
        const string tableUri = "http://schemas.openxmlformats.org/drawingml/2006/table";
        static A.TableCell Cell(string text) => new(new A.TextBody(new A.BodyProperties(), new A.ListStyle(),
            new A.Paragraph(new A.Run(new A.Text(text)))), new A.TableCellProperties());

        var anchor = Cell("Merged agenda");
        anchor.RowSpan = 2;
        var covered = Cell("Covered continuation is not searchable");
        covered.VerticalMerge = true;
        var independent = Cell("Second item");
        independent.VerticalMerge = false;
        var table = new A.Table(new A.TableProperties(), new A.TableGrid(
            new A.GridColumn { Width = 100000L }, new A.GridColumn { Width = 100000L }),
            new A.TableRow(anchor, Cell("First item")) { Height = 50000L },
            new A.TableRow(covered, independent) { Height = 50000L });
        var frame = new P.GraphicFrame(new P.NonVisualGraphicFrameProperties(
            new P.NonVisualDrawingProperties { Id = 2U, Name = "Agenda table" },
            new P.NonVisualGraphicFrameDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = 200000L, Cy = 100000L }),
            new A.Graphic(new A.GraphicData(table) { Uri = tableUri }));
        var bytes = new MemoryStream();
        using (var document = PresentationDocument.Create(bytes, PresentationDocumentType.Presentation))
        {
            var deck = document.AddPresentationPart();
            var slide = deck.AddNewPart<SlidePart>();
            slide.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
                GroupProperties(1), new P.GroupShapeProperties(), frame)));
            deck.Presentation = new P.Presentation(new P.SlideIdList(
                new P.SlideId { Id = 256U, RelationshipId = deck.GetIdOfPart(slide) }));
        }
        bytes.Position = 0;
        return bytes;
    }
}
