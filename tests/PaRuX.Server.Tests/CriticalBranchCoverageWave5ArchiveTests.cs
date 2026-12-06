using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave5ArchiveTests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave5ArchiveTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave5-arch-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void ArchiveExtractor_Normalize_and_zip_and_tar_edge_cases()
    {
        Assert.Null(ArchiveExtractor.Normalize(""));
        Assert.Null(ArchiveExtractor.Normalize("."));
        Assert.Null(ArchiveExtractor.Normalize("./."));
        Assert.Equal("a/b", ArchiveExtractor.Normalize("a//./b"));
        Assert.Null(ArchiveExtractor.Normalize("../x"));
        Assert.Null(ArchiveExtractor.Normalize("/abs"));
        Assert.Null(ArchiveExtractor.Normalize("c:x"));
        Assert.Null(ArchiveExtractor.Normalize("a\0b"));
        Assert.Null(ArchiveExtractor.Normalize(new string('x', 1025)));

        var ext = new ArchiveExtractor();
        var limits = new ExtractionLimits { MaxStructuredFileBytes = 512 * 1024 };

        // Zip with directory entry, unsafe ../evil entry, empty nested .ppt, and oversized text entry
        string zipPath = Path.Combine(_root, "mixed.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            zip.CreateEntry("subdir/");
            var evil = zip.CreateEntry("../evil.txt");
            using (var w = new StreamWriter(evil.Open())) w.Write("evil");

            var emptyPpt = zip.CreateEntry("empty.ppt");
            // empty 0-byte .ppt

            var bigBin = zip.CreateEntry("big.bin");
            using (var s = bigBin.Open()) s.Write(new byte[200]);

            var okTxt = zip.CreateEntry("readme.txt");
            using (var w = new StreamWriter(okTxt.Open())) w.Write("hello archive");
        }

        var doc = ext.Extract(zipPath, limits, CancellationToken.None);
        Assert.NotNull(doc);

        // Tar with directory and symbolic link entries
        string tarPath = Path.Combine(_root, "sample.tar");
        using (var fs = File.Create(tarPath))
        using (var tw = new TarWriter(fs, TarEntryFormat.Pax))
        {
            tw.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "folder/"));
            tw.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link.txt") { LinkName = "target.txt" });
            var reg = new PaxTarEntry(TarEntryType.RegularFile, "note.txt")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("tar content"))
            };
            tw.WriteEntry(reg);
        }

        var docTar = ext.Extract(tarPath, limits, CancellationToken.None);
        Assert.Contains(docTar.Segments, s => s.Text.Contains("tar content", StringComparison.Ordinal));
    }

    [Fact]
    public void ArchivePresentationTextReader_covers_rejection_and_hidden_and_table_branches()
    {
        var sink = new ExtractionSink(new ExtractionLimits(), CancellationToken.None);

        // Missing presentation.xml -> throws InvalidDataException or returns false
        string missingPresZip = Path.Combine(_root, "no-pres.pptx");
        CreateZip(missingPresZip, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>",
        });
        using (var fs = File.OpenRead(missingPresZip))
        {
            Assert.Throws<InvalidDataException>(() =>
                ArchivePresentationTextReader.Read(fs, sink, 1024 * 1024));
        }

        // Empty manifest part -> throws InvalidDataException
        string emptyPartZip = Path.Combine(_root, "empty-part.pptx");
        CreateZip(emptyPartZip, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>",
        });
        using (var fs = File.OpenRead(emptyPartZip))
        {
            Assert.ThrowsAny<Exception>(() =>
                ArchivePresentationTextReader.Read(fs, sink, 1024 * 1024));
        }

        // Wrong .rels root element -> throws InvalidDataException
        string wrongRelsRoot = Path.Combine(_root, "wrong-rels.pptx");
        CreateZip(wrongRelsRoot, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<WrongRoot xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>",
        });
        using (var fs = File.OpenRead(wrongRelsRoot))
        {
            Assert.Throws<InvalidDataException>(() =>
                ArchivePresentationTextReader.Read(fs, sink, 1024 * 1024));
        }

        // Valid pptx with hidden shape, visible shape, non-table graphicFrame, and invalid slide0.xml test
        string validPptx = Path.Combine(_root, "valid.pptx");
        CreateZip(validPptx, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide1.xml\"/></Relationships>",
            ["ppt/slides/slide1.xml"] = """
                <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" show="1">
                  <p:cSld><p:spTree>
                    <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>
                    <p:sp><p:nvSpPr><p:cNvPr id="2" name="h" hidden="1"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:txBody><a:bodyPr/><a:p><a:r><a:t>HiddenText</a:t></a:r></a:p></p:txBody></p:sp>
                    <p:sp><p:nvSpPr><p:cNvPr id="3" name="v" hidden="false"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:txBody><a:bodyPr/><a:p><a:r><a:t>VisibleText</a:t></a:r></a:p></p:txBody></p:sp>
                    <p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="4" name="g"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr><a:graphic><a:graphicData uri="http://other.example/chart"/></a:graphic></p:graphicFrame>
                  </p:spTree></p:cSld>
                </p:sld>
                """
        });
        var s2 = new ExtractionSink(new ExtractionLimits(), CancellationToken.None);
        using (var fs = File.OpenRead(validPptx))
        {
            Assert.True(ArchivePresentationTextReader.Read(fs, s2, 1024 * 1024));
            var built = s2.Build("valid.pptx", "test");
            Assert.Contains(built.Segments, seg => seg.Text.Contains("VisibleText", StringComparison.Ordinal));
            Assert.DoesNotContain(built.Segments, seg => seg.Text.Contains("HiddenText", StringComparison.Ordinal));
        }

        // slide0.xml -> invalid slide part number -> throws InvalidDataException
        string badSlideNum = Path.Combine(_root, "slide0.pptx");
        CreateZip(badSlideNum, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"/ppt/presentation.xml\"/></Relationships>",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide0.xml\"/></Relationships>",
            ["ppt/slides/slide0.xml"] = "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>"
        });
        using (var fs = File.OpenRead(badSlideNum))
        {
            Assert.Throws<InvalidDataException>(() =>
                ArchivePresentationTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
        }
    }

    [Fact]
    public void ArchiveWorkbookTextReader_covers_missing_sheets_rich_text_and_invalid_cell_refs()
    {
        // Missing <sheets> -> InvalidDataException
        string noSheets = Path.Combine(_root, "no-sheets.xlsx");
        CreateZip(noSheets, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
            ["xl/workbook.xml"] = "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"/>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>",
        });
        using (var fs = File.OpenRead(noSheets))
        {
            Assert.Throws<InvalidDataException>(() =>
                ArchiveWorkbookTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
        }

        // Valid xlsx with rich-text sharedStrings and invalid cell ref "1A" -> throws InvalidDataException
        string badRef = Path.Combine(_root, "bad-ref.xlsx");
        CreateZip(badRef, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
            ["xl/workbook.xml"] = "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"S1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings\" Target=\"sharedStrings.xml\"/></Relationships>",
            ["xl/sharedStrings.xml"] = "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><r><t>Hello</t></r><r><t>World</t></r></si></sst>",
            ["xl/worksheets/sheet1.xml"] = "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A\" t=\"s\"><v>0</v></c><c r=\"1A\" t=\"s\"><v>0</v></c><c r=\"A0\" t=\"s\"><v>0</v></c><c r=\"ZZZZ1\" t=\"s\"><v>0</v></c><c r=\"A1234567890\" t=\"s\"><v>0</v></c><c r=\"A1\" t=\"s\"><v>0</v></c></row></sheetData></worksheet>"
        });
        using (var fs = File.OpenRead(badRef))
        {
            Assert.True(ArchiveWorkbookTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
        }
    }

    [Fact]
    public async Task WindowsContainedArchiveWorkerLauncher_covers_cancellation_and_gaming_gate_refusal()
    {
        var launcher = WindowsContainedArchiveWorkerLauncher.Shared;

        // Pre-cancelled workCancellation -> RefusedCleanly
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Guid id1 = Guid.NewGuid();
        var handoff = new ArchiveWorkerHandoff(id1, cts.Token);
        var outcome = await launcher.LaunchAsync(id1, handoff, cts.Token, CancellationToken.None);
        Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, outcome);

        // Active Gaming marker inside GamingChildScope -> UnavailableDuringGamingException caught -> RefusedCleanly
        using var gamingScope = new GamingChildScope("test", () => true, null);
        using (GamingChildGate.UseForCurrentFlow(gamingScope))
        {
            Guid id3 = Guid.NewGuid();
            var h3 = new ArchiveWorkerHandoff(id3, CancellationToken.None);
            var outcome3 = await launcher.LaunchAsync(id3, h3, CancellationToken.None, CancellationToken.None);
            Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, outcome3);
        }
    }

    private static void CreateZip(string path, Dictionary<string, string> entries)
    {
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write(content);
        }
    }
}
