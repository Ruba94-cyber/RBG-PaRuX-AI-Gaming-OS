using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave6ArchiveAndPptTests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave6ArchiveAndPptTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave6-arch-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] MakeMiniCfb(bool reverse = false)
    {
        // Header (512) + Sector 0 (FAT) + Sector 1 (Dir) + Sector 2 (MiniFAT) + Sector 3 (MiniStream) = 2560 bytes
        byte[] buf = new byte[512 + 4 * 512];
        // Header
        ReadOnlySpan<byte> sig = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
        sig.CopyTo(buf);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24, 2), 0x003E);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26, 2), 0x0003);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(28, 2), 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(30, 2), 9);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32, 2), 6);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), 1); // FAT sectors
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 1); // Dir sector
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(56, 4), 4096); // Mini cutoff
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(60, 4), 2); // MiniFAT sector
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(64, 4), 1); // MiniFAT sectors
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(68, 4), 0xFFFFFFFEU); // DIFAT
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(76, 4), 0U); // DIFAT[0] = sector 0
        for (int i = 1; i < 109; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(76 + i * 4, 4), 0xFFFFFFFFU);

        // Sector 0 = FAT (offset 512)
        int fatOff = 512;
        for (int i = 0; i < 128; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fatOff + i * 4, 4), 0xFFFFFFFFU);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fatOff + 0 * 4, 4), 0xFFFFFFFDU); // FATSECT
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fatOff + 1 * 4, 4), 0xFFFFFFFEU); // Dir
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fatOff + 2 * 4, 4), 0xFFFFFFFEU); // MiniFAT
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fatOff + 3 * 4, 4), 0xFFFFFFFEU); // MiniStream

        // Sector 1 = Directory (offset 1024)
        int dirOff = 1024;
        WriteDirEntry(buf.AsSpan(dirOff, 128), "Root Entry", type: 5, color: 1, left: 0xFFFFFFFFU, right: 0xFFFFFFFFU, child: 1U, start: 3U, size: 128U);
        if (!reverse)
        {
            WriteDirEntry(buf.AsSpan(dirOff + 128, 128), "Current User", type: 2, color: 1, left: 0xFFFFFFFFU, right: 2U, child: 0xFFFFFFFFU, start: 0U, size: 16U);
            WriteDirEntry(buf.AsSpan(dirOff + 256, 128), "PowerPoint Document", type: 2, color: 0, left: 0xFFFFFFFFU, right: 0xFFFFFFFFU, child: 0xFFFFFFFFU, start: 1U, size: 16U);
        }
        else
        {
            WriteDirEntry(buf.AsSpan(dirOff + 128, 128), "PowerPoint Document", type: 2, color: 0, left: 0xFFFFFFFFU, right: 0xFFFFFFFFU, child: 0xFFFFFFFFU, start: 1U, size: 16U);
            WriteDirEntry(buf.AsSpan(dirOff + 256, 128), "Current User", type: 2, color: 1, left: 0xFFFFFFFFU, right: 2U, child: 0xFFFFFFFFU, start: 0U, size: 16U);
            // Fix child=2, left=1 for reversed sibling tree:
            WriteDirEntry(buf.AsSpan(dirOff, 128), "Root Entry", type: 5, color: 1, left: 0xFFFFFFFFU, right: 0xFFFFFFFFU, child: 2U, start: 3U, size: 128U);
            WriteDirEntry(buf.AsSpan(dirOff + 128, 128), "PowerPoint Document", type: 2, color: 1, left: 1U, right: 0xFFFFFFFFU, child: 0xFFFFFFFFU, start: 1U, size: 16U);
            WriteDirEntry(buf.AsSpan(dirOff + 256, 128), "Current User", type: 2, color: 0, left: 0xFFFFFFFFU, right: 0xFFFFFFFFU, child: 0xFFFFFFFFU, start: 0U, size: 16U);
            // Actually with sid1=Doc, sid2=Cur: child=2 (Cur) -> right/left? Wait: child=1 (Doc, black), left=2 (Cur, red) or child=2 (Cur, black), left=1 (Doc, red)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(dirOff + 128 + 68, 4), 2U); // left=2? No, fix below if needed
        }
        // Unused 4th entry: all zeros is accepted by IsUnusedDirectoryEntry

        // Sector 2 = MiniFAT (offset 1536)
        int miniOff = 1536;
        for (int i = 0; i < 128; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(miniOff + i * 4, 4), 0xFFFFFFFFU);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(miniOff + 0 * 4, 4), 0xFFFFFFFEU);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(miniOff + 1 * 4, 4), 0xFFFFFFFEU);
        return buf;
    }

    private static void WriteDirEntry(Span<byte> slot, string name, byte type, byte color, uint left, uint right, uint child, uint start, ulong size)
    {
        slot.Clear();
        Encoding.Unicode.GetBytes(name).CopyTo(slot);
        BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(64, 2), (ushort)((name.Length + 1) * 2));
        slot[66] = type;
        slot[67] = color;
        BinaryPrimitives.WriteUInt32LittleEndian(slot.Slice(68, 4), left);
        BinaryPrimitives.WriteUInt32LittleEndian(slot.Slice(72, 4), right);
        BinaryPrimitives.WriteUInt32LittleEndian(slot.Slice(76, 4), child);
        BinaryPrimitives.WriteUInt32LittleEndian(slot.Slice(116, 4), start);
        BinaryPrimitives.WriteUInt64LittleEndian(slot.Slice(120, 8), size);
    }

    [Fact]
    public void LegacyPptCfbStreamProof_covers_fat_directory_minifat_and_tree_mutations()
    {
        byte[] valid = MakeMiniCfb();
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCfbStreamProof.Read(valid, out _));

        // 1. Non-Free trailing FAT entry at i = 4 -> Invalid
        byte[] badTrailFat = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badTrailFat.AsSpan(512 + 4 * 4, 4), 0xFFFFFFFEU);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(badTrailFat, out _));

        // 2. Root entry mutations -> Unsupported
        byte[] badRootType = (byte[])valid.Clone();
        badRootType[1024 + 66] = 2;
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCfbStreamProof.Read(badRootType, out _));

        byte[] badRootColor = (byte[])valid.Clone();
        badRootColor[1024 + 67] = 0;
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCfbStreamProof.Read(badRootColor, out _));

        byte[] badRootCase = (byte[])valid.Clone();
        badRootCase[1024] = (byte)'r'; // "root Entry" vs "Root Entry"
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCfbStreamProof.Read(badRootCase, out _));

        byte[] badRootTimes = (byte[])valid.Clone();
        badRootTimes[1024 + 80] = 1;
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCfbStreamProof.Read(badRootTimes, out _));

        // 3. Size limits & zero sizes
        byte[] zeroCur = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(zeroCur.AsSpan(1024 + 128 + 120, 8), 0);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(zeroCur, out _));

        byte[] hugeCur = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(hugeCur.AsSpan(1024 + 128 + 120, 8), 1_000_000);
        Assert.Equal(LegacyPptRevisionStatus.LimitReached, LegacyPptCfbStreamProof.Read(hugeCur, out _));

        byte[] zeroDoc = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(zeroDoc.AsSpan(1024 + 256 + 120, 8), 0);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(zeroDoc, out _));

        // 4. Non-Free trailing MiniFAT entry -> Invalid
        byte[] badMiniTrail = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badMiniTrail.AsSpan(1536 + 2 * 4, 4), 0xFFFFFFFEU);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(badMiniTrail, out _));

        // 5. Wrong tree node colors -> Invalid
        byte[] badNodeColor = (byte[])valid.Clone();
        badNodeColor[1024 + 256 + 67] = 1; // document should be red (0)
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(badNodeColor, out _));
    }

    [Fact]
    public void ArchivePresentationTextReader_covers_all_manifest_rel_and_shape_branches()
    {
        var utf8NoBom = new UTF8Encoding(false);

        // 0-byte _rels/.rels (NO BOM!) -> InvalidDataException ("Empty presentation manifest part.")
        string zeroPart = Path.Combine(_root, "zero.pptx");
        CreateZip(zeroPart, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>"
        }, utf8NoBom);
        using (var fs = File.OpenRead(zeroPart))
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));

        // External officeDocument relationship -> InvalidDataException
        string extRel = Path.Combine(_root, "ext.pptx");
        CreateZip(extRel, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\" TargetMode=\"External\"/></Relationships>",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>"
        }, utf8NoBom);
        using (var fs = File.OpenRead(extRel))
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));

        // Duplicate relationship Id in .rels -> InvalidDataException
        string dupRel = Path.Combine(_root, "duprel.pptx");
        CreateZip(dupRel, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>"
        }, utf8NoBom);
        using (var fs = File.OpenRead(dupRel))
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));

        // Invalid slide target & non-numeric slide name -> InvalidDataException
        foreach (string badTarget in new[] { "other/slide1.xml", "slides/slideA.xml", "slides/slide1.txt" })
        {
            string badTgtZip = Path.Combine(_root, "badtgt-" + Guid.NewGuid().ToString("N")[..4] + ".pptx");
            CreateZip(badTgtZip, new Dictionary<string, string>
            {
                ["[Content_Types].xml"] = "<Types/>",
                ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
                ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>",
                ["ppt/_rels/presentation.xml.rels"] = $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"{badTarget}\"/></Relationships>",
            }, utf8NoBom);
            using var fs = File.OpenRead(badTgtZip);
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
        }

        // Slide with missing spTree, missing nvSpPr, missing cNvPr, missing graphic, missing graphicData
        string shapesEdge = Path.Combine(_root, "shapes-edge.pptx");
        CreateZip(shapesEdge, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/><p:sldId id=\"257\" r:id=\"rId2\"/></p:sldIdLst></p:presentation>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"/ppt/slides/slide1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide2.xml\"/></Relationships>",
            ["ppt/slides/slide1.xml"] = "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:cSld/></p:sld>",
            ["ppt/slides/slide2.xml"] = """
                <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
                  <p:cSld><p:spTree>
                    <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>
                    <p:sp/>
                    <p:sp><p:nvSpPr/></p:sp>
                    <p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="2" name="g"/></p:nvGraphicFramePr></p:graphicFrame>
                    <p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id="3" name="g2"/></p:nvGraphicFramePr><a:graphic/></p:graphicFrame>
                  </p:spTree></p:cSld>
                </p:sld>
                """
        }, utf8NoBom);
        using (var fs = File.OpenRead(shapesEdge))
            Assert.True(ArchivePresentationTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
    }

    [Fact]
    public void ArchiveExtractor_covers_budget_truncation_binary_cap_and_non_solid_7z()
    {
        var ext = new ArchiveExtractor();
        var tightLimits = new ExtractionLimits { MaxStructuredFileBytes = 64, MaxCharacters = 64 };

        string tightZip = Path.Combine(_root, "tight.zip");
        using (var fs = File.Create(tightZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 4; i++)
            {
                var e = zip.CreateEntry($"f{i}.txt");
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(new string('A', 200));
            }
            var bin = zip.CreateEntry("blob.bin");
            using var s = bin.Open();
            s.Write(new byte[200]);
        }
        var doc = ext.Extract(tightZip, tightLimits, CancellationToken.None);
        Assert.NotNull(doc);

        // Non-solid 7z archive with SharpCompress SevenZipWriter
        string szPath = Path.Combine(_root, "plain.7z");
        using (var fs = File.Create(szPath))
        using (var sw = new SevenZipWriter(fs, new SevenZipWriterOptions()))
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes("sevenzip note"));
            sw.Write("a.txt", ms, DateTime.UtcNow);
        }
        var doc7z = ext.Extract(szPath, new ExtractionLimits(), CancellationToken.None);
        Assert.NotNull(doc7z);
    }

    private static void CreateZip(string path, Dictionary<string, string> entries, Encoding encoding)
    {
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var w = new StreamWriter(entry.Open(), encoding);
            w.Write(content);
        }
    }
}
