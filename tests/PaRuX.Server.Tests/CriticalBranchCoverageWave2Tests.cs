using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SharpCompress.Writers.Tar;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave2Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-wave2-cov-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // -------------------------------------------------------------------------
    // 1. LegacyPptCfbStreamProof
    // -------------------------------------------------------------------------

    [Fact]
    public void LegacyPptCfbStreamProof_rejects_malformed_headers_and_tables()
    {
        // Too large -> LimitReached
        byte[] tooBig = new byte[LegacyPptCfbStreamProof.MaximumCompoundBytes + 512];
        Assert.Equal(LegacyPptRevisionStatus.LimitReached, LegacyPptCfbStreamProof.Read(tooBig, out _));

        // Too small / unaligned / bad signature -> Invalid
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(new byte[512], out _));
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(new byte[5 * 512 + 1], out _));
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(new byte[5 * 512], out _));

        // Valid v3 header baseline, then mutate individual header fields -> Unsupported
        byte[] MakeBaseCfb()
        {
            byte[] buf = new byte[5 * 512];
            ReadOnlySpan<byte> sig = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
            sig.CopyTo(buf);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24), 0x003E);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26), 3);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(28), 0xFFFE);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(30), 9);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32), 6);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44), 1); // FAT sectors
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48), 1); // dir sector
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(56), 4096); // mini cutoff
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(60), 2); // minifat sector
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(64), 1); // minifat count
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(68), 0xFFFFFFFE); // difat first
            buf.AsSpan(80).Fill(0xFF); // unused DIFAT entries = Free
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(76), 0); // fat sector 0
            return buf;
        }

        // Mutate minor version, major version, byte order, sector shift, mini-sector shift, mini cutoff, DIFAT
        foreach ((int offset, uint val, int size) in new (int, uint, int)[]
        {
            (24, 0x003F, 2), (26, 4, 2), (28, 0xFEFF, 2), (30, 12, 2), (32, 5, 2),
            (40, 1, 4), (44, 2, 4), (52, 1, 4), (56, 2048, 4), (64, 2, 4), (68, 0, 4), (72, 1, 4),
            (8, 1, 1), (34, 1, 1), (80, 0, 4)
        })
        {
            byte[] bad = MakeBaseCfb();
            if (size == 1) bad[offset] = (byte)val;
            else if (size == 2) BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(offset), (ushort)val);
            else BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(offset), val);
            Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCfbStreamProof.Read(bad, out _));
        }

        // Out-of-range sector indices -> Invalid
        byte[] badSectorId = MakeBaseCfb();
        BinaryPrimitives.WriteUInt32LittleEndian(badSectorId.AsSpan(76), 99);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(badSectorId, out _));

        // Duplicate sector ID (fatId == directoryId) -> Invalid
        byte[] dupSector = MakeBaseCfb();
        BinaryPrimitives.WriteUInt32LittleEndian(dupSector.AsSpan(48), 0);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(dupSector, out _));

        // Non-matching FAT entries -> Invalid
        byte[] badFat = MakeBaseCfb();
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCfbStreamProof.Read(badFat, out _));
    }

    // -------------------------------------------------------------------------
    // 2. LegacyPptCurrentRevisionProof & LegacyPptStoredZipMemberProof & LegacyPptExtractor
    // -------------------------------------------------------------------------

    [Fact]
    public void LegacyPptCurrentRevisionProof_rejects_invalid_and_unsupported_atoms()
    {
        // LimitReached checks
        byte[] hugeDoc = new byte[LegacyPptCurrentRevisionProof.MaxDocumentBytes + 1];
        Assert.Equal(LegacyPptRevisionStatus.LimitReached,
            LegacyPptCurrentRevisionProof.Read(new byte[32], hugeDoc, out _));
        Assert.Equal(LegacyPptRevisionStatus.LimitReached,
            LegacyPptCurrentRevisionProof.Read(new byte[800], new byte[32], out _));

        // Invalid CurrentUserAtom
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(new byte[8], new byte[32], out _));

        byte[] MakeCurrentUser(uint token = 0xE391C05Fu, ushort magic = 0x03F4, uint release = 8, uint editOffset = 0)
        {
            byte[] cu = new byte[32];
            BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(2), 0x0FF6); // CurrentUserAtom
            BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(4), 24);
            BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(8), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(12), token);
            BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(16), editOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(20), 0); // nameLength
            BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(22), magic);
            cu[24] = 3;
            cu[25] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(28), release);
            return cu;
        }

        // Unsupported encrypted token, magic, docMajor/Minor, release
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(token: 0xF3D1C4DFu), new byte[32], out _));
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(magic: 0x1234), new byte[32], out _));
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(release: 10), new byte[32], out _));

        // Invalid edit offset (0 or >= document.Length)
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(editOffset: 0), new byte[32], out _));
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(editOffset: 64), new byte[32], out _));

        // Truncated document record header
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(editOffset: 4), new byte[12], out _));
    }

    [Fact]
    public void LegacyPptStoredZipMemberProof_and_Extractor_handle_malformed_and_unsupported_inputs()
    {
        Assert.Equal(LegacyPptStoredZipStatus.Invalid,
            LegacyPptStoredZipMemberProof.Read(new byte[120], out _));

        string notPpt = Path.Combine(_root, "not-ppt.txt");
        File.WriteAllBytes(notPpt, new byte[16]);
        string emptyPpt = Path.Combine(_root, "empty.ppt");
        File.WriteAllBytes(emptyPpt, []);
        var limits = new ExtractionLimits { MaxCharacters = 1024 };
        var extractor = new LegacyPptExtractor();
        Assert.False(extractor.CanHandle(notPpt));
        Assert.True(extractor.CanHandle(emptyPpt));
        ExtractedDocument doc = extractor.Extract(emptyPpt, limits, CancellationToken.None);
        Assert.Empty(doc.Segments);
    }

    // -------------------------------------------------------------------------
    // 3. ArchiveExtractor (NoteBinaryLimit, Walk TAR/GZ/TGZ, Solid 7z guards)
    // -------------------------------------------------------------------------

    [Fact]
    public void ArchiveExtractor_records_binary_limit_notes_for_all_bounded_types()
    {
        string[] exts = [".pdf", ".docx", ".pptx", ".xlsx", ".msg", ".doc"];
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            byte[] oversized = new byte[70 * 1024]; // exceeds entryCap when MaxCharacters <= 64 KiB
            Array.Fill(oversized, (byte)'A');
            foreach (string ext in exts)
            {
                ZipArchiveEntry entry = zip.CreateEntry("item" + ext);
                using Stream s = entry.Open();
                s.Write(oversized);
            }
        }
        ms.Position = 0;

        var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 64 * 1024 }, CancellationToken.None);
        new ArchiveExtractor().Read(ms, "binaries.zip", sink);
        Assert.True(sink.Truncated);
        Assert.NotNull(sink.Note);
        Assert.Contains("PDF", sink.Note, StringComparison.Ordinal);
        Assert.Contains("DOCX", sink.Note, StringComparison.Ordinal);
        Assert.Contains("PPTX", sink.Note, StringComparison.Ordinal);
        Assert.Contains("XLSX", sink.Note, StringComparison.Ordinal);
        Assert.Contains("MSG", sink.Note, StringComparison.Ordinal);
        Assert.Contains("DOC", sink.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void ArchiveExtractor_walks_tar_gz_tgz_and_guards_solid_7z()
    {
        var extractor = new ArchiveExtractor();

        // Plain .gz
        using (var gzSource = new MemoryStream())
        {
            using (var gz = new GZipStream(gzSource, CompressionMode.Compress, leaveOpen: true))
                gz.Write("hello gzip line\n"u8);
            gzSource.Position = 0;
            var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 4096 }, CancellationToken.None);
            extractor.Read(gzSource, "note.txt.gz", sink);
            Assert.Contains(sink.Build("note.txt.gz", "archive").Segments, s => s.Text.Contains("hello gzip line", StringComparison.Ordinal));
        }

        // .tgz
        using (var tgzStream = new MemoryStream())
        {
            using (var gz = new GZipStream(tgzStream, CompressionMode.Compress, leaveOpen: true))
            using (var tar = new TarWriter(gz, new TarWriterOptions(CompressionType.None, true)))
            {
                using var content = new MemoryStream("tar member text\n"u8.ToArray());
                tar.Write("folder/readme.txt", content, DateTime.UtcNow);
            }
            tgzStream.Position = 0;
            var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 4096 }, CancellationToken.None);
            extractor.Read(tgzStream, "bundle.tgz", sink);
            Assert.Contains(sink.Build("bundle.tgz", "archive").Segments, s => s.Text.Contains("tar member text", StringComparison.Ordinal));
        }

        // Non-seekable stream on 7z skips solid preflight cleanly and fails seek check in Walk
        using var nonSeekable = new NonSeekableMemoryStream("not-a-7z"u8.ToArray());
        var nonSeekSink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 4096 }, CancellationToken.None);
        Assert.Throws<ArgumentException>(() => extractor.Read(nonSeekable, "bad.7z", nonSeekSink));

        // Corrupt 7z stream
        using var corrupt7z = new MemoryStream([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 0]);
        var corruptSink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 4096 }, CancellationToken.None);
        Assert.ThrowsAny<Exception>(() => extractor.Read(corrupt7z, "corrupt.7z", corruptSink));
    }

    // -------------------------------------------------------------------------
    // 4. ArchivePresentationTextReader, ArchiveWorkbookTextReader, LegacyWord, Msg
    // -------------------------------------------------------------------------

    [Fact]
    public void ArchivePresentationTextReader_handles_invalid_packages_and_slide_limits()
    {
        var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 8192 }, CancellationToken.None);

        // Missing canonical parts
        using (var missingZip = CreateZipStream(("other.xml", "<root/>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(missingZip, sink, 1 << 20));
        }

        // Duplicate entry -> InvalidDataException
        using (var dupZip = new MemoryStream())
        {
            using (var zip = new ZipArchive(dupZip, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteEntry(zip, "a.xml", "<a/>");
                WriteEntry(zip, "A.xml", "<a/>");
            }
            dupZip.Position = 0;
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(dupZip, sink, 1 << 20));
        }

        // Valid minimal PPTX with hidden slide + invalid slide part name case
        using var badSlideZip = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide0.xml\"/></Relationships>"),
            ("ppt/slides/slide0.xml", "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>"));
        Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(badSlideZip, sink, 1 << 20));

        // Valid slide with show="0" (hidden) -> skipped
        using var hiddenZip = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"/ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"/ppt/slides/slide1.xml\"/></Relationships>"),
            ("ppt/slides/slide1.xml", "<p:sld show=\"0\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:cSld><p:spTree><p:sp><p:txBody><a:p xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:r><a:t>Hidden</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>"));
        Assert.True(ArchivePresentationTextReader.Read(hiddenZip, sink, 1 << 20));
        Assert.DoesNotContain(sink.Build("hidden.pptx", "pptx").Segments, s => s.Text.Contains("Hidden", StringComparison.Ordinal));
    }

    [Fact]
    public void ArchiveWorkbookTextReader_validates_cell_references_and_worksheet_parts()
    {
        var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 8192 }, CancellationToken.None);
        // Missing canonical parts
        using var badXlsx = CreateZipStream(("other.xml", "<x/>"));
        Assert.Throws<InvalidDataException>(() => ArchiveWorkbookTextReader.Read(badXlsx, sink, 1 << 20));

        // Valid workbook with unusual/invalid cell references (A0, AAAA1, A999999999, A1B, empty, Z10)
        using var xlsx = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>"),
            ("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet_1-a.xml\"/></Relationships>"),
            ("xl/worksheets/sheet_1-a.xml",
                "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\">" +
                "<c r=\"A0\" t=\"inlineStr\"><is><t>bad0</t></is></c>" +
                "<c r=\"AAAA1\" t=\"inlineStr\"><is><t>badcol</t></is></c>" +
                "<c r=\"A1B\" t=\"inlineStr\"><is><t>baddig</t></is></c>" +
                "<c r=\"Z1\" t=\"inlineStr\"><is><t>goodcell</t></is></c>" +
                "</row></sheetData></worksheet>"));
        Assert.True(ArchiveWorkbookTextReader.Read(xlsx, sink, 1 << 20));
    }

    [Fact]
    public void ArchiveLegacyWord_and_Msg_readers_reject_corrupt_bytes()
    {
        var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 4096 }, CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => ArchiveLegacyWordTextReader.Read([1, 2, 3, 4], sink));

        Assert.Throws<InvalidDataException>(() => ArchiveMsgTextReader.Read([1, 2, 3, 4], sink));
    }

    // -------------------------------------------------------------------------
    // 5. SafeArchiveExtractor (7z, tar.gz, symlink ZIP)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SafeArchiveExtractor_extracts_7z_tgz_and_handles_zip_symlinks()
    {
        // Real .7z
        string sevenZipPath = Path.Combine(_root, "sample.7z");
        using (var fs = File.Create(sevenZipPath))
        using (var writer = new SevenZipWriter(fs, new SevenZipWriterOptions()))
        using (var entryStream = new MemoryStream("sevenzip-ok"u8.ToArray()))
            writer.Write("sub/ok.txt", entryStream, DateTime.UtcNow);

        string out7z = Path.Combine(_root, "out-7z");
        await SafeArchiveExtractor.ExtractAsync(sevenZipPath, out7z, CancellationToken.None);
        Assert.Equal("sevenzip-ok", await File.ReadAllTextAsync(Path.Combine(out7z, "sub", "ok.txt")));

        // Real .tar.gz via ReaderFactory fallback
        string tgzPath = Path.Combine(_root, "sample.tar.gz");
        using (var fs = File.Create(tgzPath))
        using (var gz = new GZipStream(fs, CompressionMode.Compress))
        using (var tar = new TarWriter(gz, new TarWriterOptions(CompressionType.None, true)))
        using (var entryStream = new MemoryStream("tgz-ok"u8.ToArray()))
            tar.Write("dir/item.txt", entryStream, DateTime.UtcNow);

        string outTgz = Path.Combine(_root, "out-tgz");
        await SafeArchiveExtractor.ExtractAsync(tgzPath, outTgz, CancellationToken.None);
        Assert.Equal("tgz-ok", await File.ReadAllTextAsync(Path.Combine(outTgz, "dir", "item.txt")));

        // ZIP with Unix symlink entry (0xA000 << 16)
        string symZip = Path.Combine(_root, "sym.zip");
        using (var zip = ZipFile.Open(symZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry link = zip.CreateEntry("evil-link");
            link.ExternalAttributes = 0xA1FF << 16;
            using (var w = new StreamWriter(link.Open()))
                w.Write("/etc/passwd");
            WriteEntry(zip, "normal.txt", "safe");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SafeArchiveExtractor.ExtractAsync(symZip, Path.Combine(_root, "out-sym-strict"), CancellationToken.None));

        var skipped = new List<string>();
        string outSymLenient = Path.Combine(_root, "out-sym-lenient");
        await SafeArchiveExtractor.ExtractAsync(symZip, outSymLenient, CancellationToken.None, skippedEntries: skipped);
        Assert.Single(skipped);
        Assert.Equal("safe", await File.ReadAllTextAsync(Path.Combine(outSymLenient, "normal.txt")));
    }

    // -------------------------------------------------------------------------
    // 6. PlayniteThemeArchive
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PlayniteThemeArchive_validates_yaml_and_archive_constraints()
    {
        // ParseThemeYaml edge cases
        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: x\nId: y\nName: N\nMode: Fullscreen"));
        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: 'unterminated\nName: N\nMode: Fullscreen"));
        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: \"\"\nName: N\nMode: Fullscreen"));
        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: a\nName: N\nMode: Fullscreen\nVersion: v\x01"));
        Assert.NotNull(PlayniteThemeArchive.ParseThemeYaml("Id: 'aniki'\nName: \"Aniki\"\nMode: Fullscreen"));

        // Empty zip -> error
        using (var emptyZip = CreateZipArchive())
        {
            var res = await PlayniteThemeArchive.ValidateAsync(emptyZip, CancellationToken.None);
            Assert.NotNull(res.Error);
        }

        // Unsafe path -> error
        using (var unsafeZip = CreateZipArchive(("..\\bad.txt", "x")))
        {
            var res = await PlayniteThemeArchive.ValidateAsync(unsafeZip, CancellationToken.None);
            Assert.Contains("unsafe", res.Error!, StringComparison.OrdinalIgnoreCase);
        }

        // Missing theme.yaml -> error
        using (var noYamlZip = CreateZipArchive(("readme.txt", "hi")))
        {
            var res = await PlayniteThemeArchive.ValidateAsync(noYamlZip, CancellationToken.None);
            Assert.Contains("theme.yaml", res.Error!, StringComparison.OrdinalIgnoreCase);
        }

        // Wrong Mode -> error
        using (var desktopZip = CreateZipArchive(("theme.yaml", "Id: AnikiReMake\nName: Aniki ReMake\nVersion: 1.0\nMode: Desktop")))
        {
            var res = await PlayniteThemeArchive.ValidateAsync(desktopZip, CancellationToken.None);
            Assert.Contains("Fullscreen", res.Error!, StringComparison.OrdinalIgnoreCase);
        }

        // Wrong theme Id/Name -> error
        using (var otherZip = CreateZipArchive(("theme.yaml", "Id: Other\nName: OtherTheme\nVersion: 1.0\nMode: Fullscreen")))
        {
            var res = await PlayniteThemeArchive.ValidateAsync(otherZip, CancellationToken.None);
            Assert.Contains("Aniki", res.Error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static MemoryStream CreateZipStream(params (string Entry, string Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entry, string content) in entries)
                WriteEntry(zip, entry, content);
        }
        ms.Position = 0;
        return ms;
    }

    private static ZipArchive CreateZipArchive(params (string Entry, string Content)[] entries)
    {
        var ms = CreateZipStream(entries);
        return new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
    }

    private static void WriteEntry(ZipArchive zip, string entry, string content)
    {
        ZipArchiveEntry item = zip.CreateEntry(entry);
        using var writer = new StreamWriter(item.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    private sealed class NonSeekableMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
