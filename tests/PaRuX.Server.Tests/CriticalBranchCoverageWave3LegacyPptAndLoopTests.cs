using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Intelligence;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave3LegacyPptAndLoopTests
{
    // -------------------------------------------------------------------------
    // 1. LegacyPptCurrentRevisionProof (ReadCore remaining mutations)
    // -------------------------------------------------------------------------

    [Fact]
    public void LegacyPptCurrentRevisionProof_rejects_corrupt_user_edit_and_persist_directory_fields()
    {
        var (baseCu, baseDoc, editOff) = MakeValidRevisionPair();

        // 1. Valid Unicode username in CurrentUserAtom -> Proven
        byte[] cuWithUnicode = MakeCurrentUser(editOff, unicodeNameChars: 3, release: 9);
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.Read(cuWithUnicode, baseDoc, out _));

        // 2. Trailing bytes in document after newest edit -> Invalid
        byte[] trailing = [.. baseDoc, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, trailing, out _));

        // 3. Edit BodyLength == 32 -> Unsupported; BodyLength == 24 -> Invalid
        byte[] body32Doc = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(body32Doc.AsSpan(editOff + 4), 32);
        body32Doc = [.. body32Doc, 0, 0, 0, 0];
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.Read(baseCu, body32Doc, out _));

        // 4. Edit major/minor != (3, 0) -> Unsupported
        byte[] badVerDoc = (byte[])baseDoc.Clone();
        badVerDoc[editOff + 8 + 6] = 1;
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.Read(baseCu, badVerDoc, out _));

        byte[] badMajDoc = (byte[])baseDoc.Clone();
        badMajDoc[editOff + 8 + 7] = 4;
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.Read(baseCu, badMajDoc, out _));

        // 5. documentId != 1 -> Invalid
        byte[] badDocId = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badDocId.AsSpan(editOff + 8 + 16), 2);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badDocId, out _));

        // 6. idSeed == 0 -> Invalid
        byte[] badSeed = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badSeed.AsSpan(editOff + 8 + 20), 0);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badSeed, out _));

        // 7. prior >= editOffset -> Invalid
        byte[] badPrior = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badPrior.AsSpan(editOff + 8 + 8), (uint)editOff);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badPrior, out _));

        // 8. directory >= editOffset -> Invalid
        byte[] badDir = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badDir.AsSpan(editOff + 8 + 12), (uint)editOff);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badDir, out _));

        // 9. Bad PersistDirectoryAtom group (firstId == 0) -> Invalid
        int dirOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(baseDoc.AsSpan(editOff + 8 + 12));
        byte[] badFirstId = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badFirstId.AsSpan(dirOff + 8), (1U << 20) | 0U);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badFirstId, out _));

        // 10. Bad PersistDirectoryAtom group (count == 0) -> Invalid
        byte[] badCount = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badCount.AsSpan(dirOff + 8), 0U << 20 | 1U);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badCount, out _));

        // 11. Bad objectOffset pointing to directory itself -> Invalid
        byte[] badTarget = (byte[])baseDoc.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badTarget.AsSpan(dirOff + 12), (uint)dirOff);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.Read(baseCu, badTarget, out _));
    }

    // -------------------------------------------------------------------------
    // 2. StreamingMcpToolLoop (OpenFirstAsync, error frames, route/context exceptions, loop breaker)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task StreamingMcpToolLoop_handles_initial_failure_provider_error_and_route_exceptions()
    {
        var frames = new List<string>();

        // 1. OpenFirstAsync HTTP 400 -> returns null
        var failOpenLoop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            new JsonArray(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)),
            (_, _, _) => Task.FromResult("ok"),
            (f, _) => { frames.Add(f); return Task.CompletedTask; },
            2, 4, 1024);
        Assert.Null(await failOpenLoop.OpenFirstAsync(CancellationToken.None));

        // 2. Provider SSE "error" frame -> returns false (turn.Errored)
        var sseErrorLoop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            new JsonArray(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"error\":{\"message\":\"overloaded\"}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            }),
            (_, _, _) => Task.FromResult("ok"),
            (f, _) => { frames.Add(f); return Task.CompletedTask; },
            2, 4, 1024);
        using (var first = await sseErrorLoop.OpenFirstAsync(CancellationToken.None))
        {
            Assert.NotNull(first);
            Assert.False(await sseErrorLoop.RunAsync(first!, CancellationToken.None));
        }

        // 3. McpRouteChangedException from _verifyRoute -> writes error frame with ErrorCode and returns false
        frames.Clear();
        var routeLoop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            new JsonArray(),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)),
            (_, _, _) => Task.FromResult("ok"),
            (f, _) => { frames.Add(f); return Task.CompletedTask; },
            2, 4, 1024,
            verifyRoute: _ => throw new McpRouteChangedException());
        using (var first = await routeLoop.OpenFirstAsync(CancellationToken.None))
        {
            Assert.NotNull(first);
            Assert.False(await routeLoop.RunAsync(first!, CancellationToken.None));
            Assert.Contains(frames, f => f.Contains(McpRouteChangedException.ErrorCode, StringComparison.Ordinal));
        }

        // 4. PromptExceedsContextException from _open on follow-up round -> writes PromptExceedsContextException.ErrorCode
        frames.Clear();
        int round = 0;
        var ctxLoop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            new JsonArray(),
            (_, _) =>
            {
                round++;
                if (round == 1)
                {
                    string sse = "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"think\",\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"t1\",\"arguments\":\"{\\\"a\\\":\"}}]},\"finish_reason\":null}]}\n\n" +
                                 "data: {malformed-json\n\n" +
                                 "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"1}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    });
                }
                throw new PromptExceedsContextException("too long");
            },
            (_, _, _) => throw new InvalidOperationException("tool crashed"),
            (f, _) => { frames.Add(f); return Task.CompletedTask; },
            maxCallsPerRound: 1,
            maxCallsPerTurn: 1,
            maxToolResultCharactersPerTurn: 10);
        using (var first = await ctxLoop.OpenFirstAsync(CancellationToken.None))
        {
            Assert.NotNull(first);
            Assert.False(await ctxLoop.RunAsync(first!, CancellationToken.None));
            Assert.Contains(frames, f => f.Contains(PromptExceedsContextException.ErrorCode, StringComparison.Ordinal));
        }
    }

    // -------------------------------------------------------------------------
    // 3. ArchivePresentationTextReader & ArchiveWorkbookTextReader edge branches
    // -------------------------------------------------------------------------

    [Fact]
    public void ArchivePresentationTextReader_rejects_bad_targets_roots_and_empty_slides()
    {
        var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 4096 }, CancellationToken.None);

        // Wrong officeDocument target
        using (var badTarget = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(badTarget, sink, 1 << 20));
        }

        // Wrong presentation root name
        using (var badRoot = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<wrong xmlns=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(badRoot, sink, 1 << 20));
        }

        // Empty sldIdLst -> returns true
        using (var emptyList = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>")))
        {
            Assert.True(ArchivePresentationTextReader.Read(emptyList, sink, 1 << 20));
        }

        // Empty slide1.xml -> throws InvalidDataException
        using (var emptySlide = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide1.xml\"/></Relationships>"),
            ("ppt/slides/slide1.xml", "")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(emptySlide, sink, 1 << 20));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (byte[] CurrentUser, byte[] Document, int EditOffset) MakeValidRevisionPair()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        int doc = (int)stream.Position;
        WriteRecordHeader(writer, 0x03E8, 48, 0x000F); // DocumentContainer
        WriteRecordHeader(writer, 0x03E9, 40, 0x0001);
        writer.Write(new byte[40]);

        int directory = (int)stream.Position;
        WriteRecordHeader(writer, 0x1772, 8U);
        writer.Write((1U << 20) | 1U);
        writer.Write((uint)doc);

        int edit = (int)stream.Position;
        WriteRecordHeader(writer, 0x0FF5, 28);
        writer.Write(0U);
        writer.Write(0x03000000U);
        writer.Write(0U); // prior
        writer.Write((uint)directory);
        writer.Write(1U); // documentId
        writer.Write(1U); // idSeed
        writer.Write(0U);
        return (MakeCurrentUser(edit), stream.ToArray(), edit);
    }

    private static byte[] MakeCurrentUser(int editOffset, int unicodeNameChars = 0, uint release = 8)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        uint bodyLen = (uint)(24 + unicodeNameChars + (unicodeNameChars > 0 ? 2 * unicodeNameChars : 0));
        WriteRecordHeader(w, 0x0FF6, bodyLen);
        w.Write(20U);
        w.Write(0xE391C05FU);
        w.Write((uint)editOffset);
        w.Write((ushort)unicodeNameChars);
        w.Write((ushort)0x03F4);
        w.Write(3U);
        if (unicodeNameChars > 0) w.Write(new byte[unicodeNameChars]);
        w.Write(release);
        if (unicodeNameChars > 0) w.Write(new byte[2 * unicodeNameChars]);
        return ms.ToArray();
    }

    private static void WriteRecordHeader(BinaryWriter target, ushort type, uint length, ushort versionAndInstance = 0)
    {
        target.Write(versionAndInstance);
        target.Write(type);
        target.Write(length);
    }

    private static MemoryStream CreateZipStream(params (string Entry, string Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entry, string content) in entries)
            {
                ZipArchiveEntry item = zip.CreateEntry(entry);
                using var writer = new StreamWriter(item.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        ms.Position = 0;
        return ms;
    }
}
