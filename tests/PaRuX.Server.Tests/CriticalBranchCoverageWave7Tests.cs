using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using SharpCompress.Writers.SevenZip;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave7Tests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave7Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave7-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task StreamingMcpToolLoop_hits_invoke_throw_budget_exhausted_admission_and_empty_rounds()
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "echo",
                    ["parameters"] = new JsonObject { ["type"] = "object" }
                }
            }
        };

        // 1. Round 1 emits 3 tool calls: c1 consumes budget (20 chars > 5), c2 hits _toolResultCharactersRemaining <= 0, c3 ("unknown_tool") hits !admission.Allowed
        int round1 = 0;
        var loop1 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) =>
            {
                round1++;
                string sse = round1 switch
                {
                    1 => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}},{\"index\":1,\"id\":\"c2\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}},{\"index\":2,\"id\":\"c3\",\"function\":{\"name\":\"unknown_tool\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n",
                    _ => "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\n"
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
            },
            (_, _, _) => Task.FromResult("01234567890123456789"),
            (_, _) => Task.CompletedTask,
            maxCallsPerRound: 4,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 5);
        using var r1 = await loop1.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(r1);
        Assert.True(await loop1.RunAsync(r1!, CancellationToken.None));

        // 2. invokeTool throws > 400-char exception -> catch (Exception failure) + Trim(text)
        int round2 = 0;
        var loop2 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) =>
            {
                round2++;
                string sse = round2 switch
                {
                    1 => "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n",
                    _ => "data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\n"
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
            },
            (_, _, _) => throw new InvalidOperationException(new string('e', 500)),
            (_, _) => Task.CompletedTask,
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 100);
        using var r2 = await loop2.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(r2);
        Assert.True(await loop2.RunAsync(r2!, CancellationToken.None));

        // 3. Empty SSE stream (data: [DONE]) -> rounds.Count == 0
        var loop3 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (_, _) => Task.CompletedTask,
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 100);
        using var r3 = await loop3.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(r3);
        Assert.True(await loop3.RunAsync(r3!, CancellationToken.None));

        // 4. Error chunk on very first frame (holding == true) -> ReleaseHeldAsync + Errored
        var loop4 = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            (JsonArray)tools.DeepClone(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"error\":{\"message\":\"immediate\"}}\n\n", Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (_, _) => Task.CompletedTask,
            maxCallsPerRound: 2,
            maxCallsPerTurn: 10,
            maxToolResultCharactersPerTurn: 100);
        using var r4 = await loop4.OpenFirstAsync(CancellationToken.None);
        Assert.NotNull(r4);
        Assert.False(await loop4.RunAsync(r4!, CancellationToken.None));
    }

    [Fact]
    public void LegacyPptDirectTextboxProof_mutates_ArtDrawingData_ArtShape_and_Anchor()
    {
        var fx = LegacyPptDirectTextboxProofTests.MakeFixture();
        byte[] d = fx.Document;

        int dataIdx = FindLastType(d, 0xF008);
        Assert.True(dataIdx >= 0);
        foreach (Action<byte[]> mutate in new Action<byte[]>[]
        {
            b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(dataIdx + 2), 0xF099),
            b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(dataIdx), 0x0011),
            b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(dataIdx), 0x0000),
            b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(dataIdx + 4), 4),
            b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(dataIdx + 8), 3),
        })
        {
            byte[] copy = (byte[])d.Clone();
            mutate(copy);
            Assert.NotEqual(LegacyPptRevisionStatus.Proven,
                LegacyPptCurrentRevisionProof.ReadDirectTextbox(fx.Current, copy, 0x100, out _));
        }

        int shapeIdx = FindLastType(d, 0xF004);
        Assert.True(shapeIdx >= 0);
        foreach (Action<byte[]> mutate in new Action<byte[]>[]
        {
            b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(shapeIdx + 2), 0xF099),
            b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(shapeIdx), 0x0000),
        })
        {
            byte[] copy = (byte[])d.Clone();
            mutate(copy);
            Assert.NotEqual(LegacyPptRevisionStatus.Proven,
                LegacyPptCurrentRevisionProof.ReadDirectTextbox(fx.Current, copy, 0x100, out _));
        }

        int anchorIdx = FindLastType(d, 0xF010);
        Assert.True(anchorIdx >= 0);
        {
            byte[] copy = (byte[])d.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(anchorIdx + 4), 12);
            Assert.Equal(LegacyPptRevisionStatus.Invalid,
                LegacyPptCurrentRevisionProof.ReadDirectTextbox(fx.Current, copy, 0x100, out _));
        }

        int tbIdx = FindLastType(d, 0xF00D);
        Assert.True(tbIdx >= 0);
        foreach (Action<byte[]> mutate in new Action<byte[]>[]
        {
            b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(tbIdx + 4), 0),
            b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(tbIdx + 2), 0xF099),
        })
        {
            byte[] copy = (byte[])d.Clone();
            mutate(copy);
            Assert.Equal(LegacyPptRevisionStatus.Invalid,
                LegacyPptCurrentRevisionProof.ReadDirectTextbox(fx.Current, copy, 0x100, out _));
        }
    }

    private static int FindLastType(byte[] buf, ushort type)
    {
        for (int i = buf.Length - 8; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i + 2, 2)) == type)
                return i;
        }
        return -1;
    }

    [Fact]
    public void LegacyPptStoredZipMemberProof_covers_utf8_double_dot_short_name_and_header_mismatches()
    {
        byte[] payload = [1, 2, 3, 4];

        // 1. UTF-8 double-dot ("é..ppt") -> Unsupported (TryReadWesternLatinName L266)
        byte[] utf8DoubleDot = BuildSingleEntryZip("é..ppt", payload, utf8Flag: true);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported, LegacyPptStoredZipMemberProof.Read(utf8DoubleDot, out _));

        // 2. Short name ".ppt" (len 4 < 5) -> Unsupported (L229)
        byte[] shortName = BuildSingleEntryZip(".ppt", payload);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported, LegacyPptStoredZipMemberProof.Read(shortName, out _));

        // 3. needed version = 30 -> Unsupported (L116)
        byte[] badNeeded = BuildSingleEntryZip("deck.ppt", payload, neededVersion: 30);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported, LegacyPptStoredZipMemberProof.Read(badNeeded, out _));

        // 4. Valid ZIP: corrupt EOCD on seekable stream -> ReadRootMemberHeaders returns null (L76)
        byte[] valid = BuildSingleEntryZip("deck.ppt", payload);
        byte[] badEocd = (byte[])valid.Clone();
        badEocd[^22] = 0xFF;
        using (var ms = new MemoryStream(badEocd))
            Assert.Null(LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(ms, badEocd.Length, CancellationToken.None));

        // 5. Mutate local header filename byte -> Read returns Invalid (L50) & ReadRootMemberHeaders returns null (L87)
        byte[] mismatch = (byte[])valid.Clone();
        mismatch[30] = (byte)'x';
        Assert.Equal(LegacyPptStoredZipStatus.Invalid, LegacyPptStoredZipMemberProof.Read(mismatch, out _));
        using (var ms = new MemoryStream(mismatch))
            Assert.Null(LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(ms, mismatch.Length, CancellationToken.None));
    }

    [Fact]
    public void ArchiveWorkbookTextReader_covers_xml_depth_rich_leaf_rels_and_row_bounds()
    {
        var utf8NoBom = new UTF8Encoding(false);

        // 1. Deeply nested workbook.xml (> 128 depth) -> Read returns false
        string open = string.Concat(Enumerable.Repeat("<a>", 135));
        string close = string.Concat(Enumerable.Repeat("</a>", 135));
        string deepXlsx = Path.Combine(_root, "deep.xlsx");
        CreateZip(deepXlsx, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
            ["xl/workbook.xml"] = $"<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">{open}{close}</workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>",
        }, utf8NoBom);
        using (var fs = File.OpenRead(deepXlsx))
            Assert.False(ArchiveWorkbookTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));

        // 2. Invalid workbook.xml.rels (empty Id, duplicate Id, External worksheet, empty worksheet name)
        foreach (string relsXml in new[]
        {
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\" TargetMode=\"External\"/></Relationships>",
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/.xml\"/></Relationships>",
        })
        {
            string badXlsx = Path.Combine(_root, "badrels-" + Guid.NewGuid().ToString("N")[..4] + ".xlsx");
            CreateZip(badXlsx, new Dictionary<string, string>
            {
                ["[Content_Types].xml"] = "<Types/>",
                ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
                ["xl/workbook.xml"] = "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"S1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>",
                ["xl/_rels/workbook.xml.rels"] = relsXml,
                ["xl/worksheets/sheet1.xml"] = "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData/></worksheet>",
            }, utf8NoBom);
            using var fs = File.OpenRead(badXlsx);
            Assert.Throws<InvalidDataException>(() => ArchiveWorkbookTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
        }

        // 3. sharedStrings with nested element inside <t> and <other/> + cell refs "ABC" and "A1048577"
        string edgeXlsx = Path.Combine(_root, "edge.xlsx");
        CreateZip(edgeXlsx, new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types/>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
            ["xl/workbook.xml"] = "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"S1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings\" Target=\"sharedStrings.xml\"/></Relationships>",
            ["xl/sharedStrings.xml"] = "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t><b>nested</b></t><other/></si></sst>",
            ["xl/worksheets/sheet1.xml"] = "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"ABC\"><v>1</v></c><c r=\"A1048577\"><v>2</v></c></row></sheetData></worksheet>"
        }, utf8NoBom);
        using (var fs = File.OpenRead(edgeXlsx))
            Assert.True(ArchiveWorkbookTextReader.Read(fs, new ExtractionSink(new ExtractionLimits(), CancellationToken.None), 1024 * 1024));
    }

    [Fact]
    public void PortableGameInstallIntentJournal_covers_null_sha_completed_exists_empty_guid_and_read_overflow()
    {
        string jRoot = Path.Combine(_root, "j7");
        Directory.CreateDirectory(jRoot);
        Guid opId = Guid.NewGuid();
        string validSha = new string('a', 64);

        // 1. null sha -> InvalidDataException
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(jRoot, opId, null!, 10, "bin/game.exe", CancellationToken.None));

        // 2. Valid prepare, then delete journal dir & call Complete -> throws InvalidDataException (if !create)
        var intent = PortableGameInstallIntentJournal.Prepare(jRoot, opId, validSha, 10, "bin/game.exe", CancellationToken.None);
        string jDir = Path.Combine(jRoot, ".parux-portable-intents");
        Directory.Delete(jDir, recursive: true);
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Complete(jRoot, intent, "lib-1", CancellationToken.None));

        // 3. Pre-create completed.json -> Prepare throws InvalidDataException
        Directory.CreateDirectory(jDir);
        File.WriteAllText(Path.Combine(jDir, opId.ToString("N") + ".completed.json"), "{}");
        Assert.Throws<InvalidDataException>(() =>
            PortableGameInstallIntentJournal.Prepare(jRoot, opId, validSha, 10, "bin/game.exe", CancellationToken.None));

        // 4. Guid.Empty prepared.json & 4097-byte prepared.json -> UnknownPreserve
        File.WriteAllText(Path.Combine(jDir, Guid.Empty.ToString("N") + ".prepared.json"), "{}");
        Guid overId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(jDir, overId.ToString("N") + ".prepared.json"), new string(' ', 4097));
        var rev = PortableGameInstallIntentJournal.Review(jRoot, () => [], CancellationToken.None);
        Assert.All(rev.Entries, e => Assert.Equal("UnknownPreserve", e.State));
    }

    [Fact]
    public void ArchiveExtractor_extracts_solid_7z_with_literal_and_nested_zip_via_contained_worker()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var nestedZip = new MemoryStream();
        using (var zip = new ZipArchive(nestedZip, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("docs/report.txt").Open(), new UTF8Encoding(false)))
            w.Write("Nested 7z note.");

        string szPath = Path.Combine(_root, "solid.7z");
        using (var fs = File.Create(szPath))
        using (var sz = new SevenZipWriter(fs, new SevenZipWriterOptions()))
        {
            using (var literal = new MemoryStream(Encoding.UTF8.GetBytes("Literal 7z note.")))
                sz.Write("notes.txt", literal, DateTime.UtcNow);
            using (var inner = new MemoryStream(nestedZip.ToArray()))
                sz.Write("inner.zip", inner, DateTime.UtcNow);
        }

        var doc = new ArchiveExtractor().Extract(szPath, new ExtractionLimits(), CancellationToken.None);
        Assert.Equal(DocumentTier.Structured, doc.Tier);
        Assert.Contains(doc.Segments, s => s.Text.Contains("Literal 7z note.", StringComparison.Ordinal));
        Assert.Contains(doc.Segments, s => s.Text.Contains("Nested 7z note.", StringComparison.Ordinal));

        Assert.Null(PlayniteThemeArchive.ParseThemeYaml("Id: \nName: N\nMode: Fullscreen"));
    }

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFU;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320U : crc >> 1;
        }
        return ~crc;
    }

    private static byte[] BuildSingleEntryZip(string name, byte[] payload, bool utf8Flag = false, ushort neededVersion = 10)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        ushort flags = utf8Flag ? (ushort)0x0800 : (ushort)0;
        uint crc = ComputeCrc32(payload);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x04034B50U); w.Write(neededVersion); w.Write(flags); w.Write((ushort)0);
        w.Write((ushort)0); w.Write((ushort)0); w.Write(crc);
        w.Write((uint)payload.Length); w.Write((uint)payload.Length);
        w.Write((ushort)nameBytes.Length); w.Write((ushort)0); w.Write(nameBytes); w.Write(payload);
        uint centralOff = (uint)ms.Position;
        w.Write(0x02014B50U); w.Write((ushort)20); w.Write(neededVersion); w.Write(flags); w.Write((ushort)0);
        w.Write((ushort)0); w.Write((ushort)0); w.Write(crc);
        w.Write((uint)payload.Length); w.Write((uint)payload.Length);
        w.Write((ushort)nameBytes.Length); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
        w.Write(0x20U); w.Write(0U); w.Write(nameBytes);
        uint centralSize = (uint)ms.Position - centralOff;
        w.Write(0x06054B50U); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)1);
        w.Write(centralSize); w.Write(centralOff); w.Write((ushort)0);
        return ms.ToArray();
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
