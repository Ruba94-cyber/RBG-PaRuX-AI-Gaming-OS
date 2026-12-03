using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWordPackageReaderTests
{
    private const string Transitional = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Strict = "http://purl.oclc.org/ooxml/wordprocessingml/main";
    private const string Types = "[Content_Types].xml";
    private const string Main = "word/document.xml";
    private const int Dir = 512, Word = 1024, Table = 5120;

    private static ExtractionSink Sink(ExtractionLimits? limits = null, CancellationToken ct = default) =>
        new(limits ?? ExtractionLimits.Default, ct);

    private static MemoryStream Zip(params (string Name, string Value)[] parts)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, value) in parts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(value);
            }
        stream.Position = 0;
        return stream;
    }

    private static string Document(string content, string ns = Transitional) =>
        $"<w:document xmlns:w='{ns}'>{content}</w:document>";

    private static string Paragraph(string inline) => $"<w:p><w:r><w:t>{inline}</w:t></w:r></w:p>";

    [Theory]
    [InlineData("no-types")]
    [InlineData("no-main")]
    [InlineData("empty-main")]
    [InlineData("duplicate-main")]
    [InlineData("wrong-root")]
    [InlineData("wrong-namespace")]
    [InlineData("missing-body")]
    [InlineData("duplicate-body")]
    [InlineData("nested-text")]
    public void OpenXml_rejects_invalid_packages_and_does_not_publish_earlier_paragraphs(string invalid)
    {
        const string types = "<Types/>";
        string body = "<w:body>" + Paragraph("first valid paragraph") + "</w:body>";
        (string, string)[] parts = invalid switch
        {
            "no-types" => [(Main, Document(body))],
            "no-main" => [(Types, types), ("word/header.xml", Document(body))],
            "empty-main" => [(Types, types), (Main, "")],
            "duplicate-main" => [(Types, types), (Main, Document(body)), (Main, Document(body))],
            "wrong-root" => [(Types, types), (Main, $"<w:styles xmlns:w='{Transitional}'/>")],
            "wrong-namespace" => [(Types, types), (Main, Document(body, "urn:fixture"))],
            "missing-body" => [(Types, types), (Main, Document(Paragraph("outside a body")))],
            "duplicate-body" => [(Types, types), (Main, Document(body + "<w:body/>"))],
            "nested-text" => [(Types, types), (Main, Document("<w:body>" +
                Paragraph("first valid paragraph") + Paragraph("not a literal <w:r/> inside a text node") + "</w:body>"))],
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        using var zip = Zip(parts);
        var sink = Sink();
        Assert.Throws<InvalidDataException>(() => ArchiveWordTextReader.Read(zip, sink, 1_000_000));
        Assert.Empty(sink.Build("fixture.docx", "archive").Segments);
    }

    [Fact]
    public void OpenXml_strict_main_body_preserves_literal_spacing_and_ignores_other_parts()
    {
        string main = Document(Paragraph("not body") + "<w:body><w:p/><w:p><w:r><w:t>one</w:t>" +
            "<w:t xml:space='preserve'> </w:t><w:t><![CDATA[two]]></w:t><w:tab/><w:t>three</w:t>" +
            "<w:br/><w:t>four</w:t><w:cr/><w:t>five</w:t><w:t/></w:r></w:p><w:p><w:r><w:t/></w:r></w:p></w:body>", Strict);
        using var zip = Zip((Types, "<Types/>"), (Main, main), ("word/comments.xml", Document(Paragraph("not read"))));
        var sink = Sink();
        Assert.True(ArchiveWordTextReader.Read(zip, sink, 1_000_000));
        Assert.Equal("one two\tthree\nfour\nfive", Assert.Single(sink.Build("fixture.docx", "archive").Segments).Text);
        Assert.Equal(Encoding.UTF8.GetByteCount(main), sink.ExpandedBytes);
    }

    [Fact]
    public void OpenXml_exhausted_sink_does_not_publish_later_valid_paragraphs()
    {
        using var zip = Zip((Types, "<Types/>"), (Main, Document("<w:body>" +
            Paragraph("first text") + Paragraph("second text") + "</w:body>")));
        var sink = Sink(new ExtractionLimits(MaxCharacters: 7));
        Assert.True(ArchiveWordTextReader.Read(zip, sink, 1_000_000));
        Assert.True(sink.Truncated);
        Assert.Equal("first", Assert.Single(sink.Build("fixture.docx", "archive").Segments).Text);
    }

    [Theory]
    [InlineData("parts")]
    [InlineData("depth")]
    [InlineData("expanded")]
    public void OpenXml_budget_does_not_publish_an_incomplete_main_part(string budget)
    {
        string document = Document("<w:body>" + Paragraph("valid early paragraph") +
            (budget == "depth" ? string.Concat(Enumerable.Repeat("<w:group>", 128)) +
                string.Concat(Enumerable.Repeat("</w:group>", 128)) : "") + "</w:body>");
        var parts = new List<(string, string)> { (Types, "<Types/>"), (Main, document) };
        if (budget == "parts") parts.AddRange(Enumerable.Range(1, 1023).Select(i => ($"unread/{i}.xml", "")));
        using var zip = Zip(parts.ToArray());
        var sink = Sink();
        Assert.False(ArchiveWordTextReader.Read(zip, sink, budget == "expanded" ? 50 : 1_000_000));
        Assert.Empty(sink.Build("fixture.docx", "archive").Segments);
        Assert.Equal(budget == "depth" ? Encoding.UTF8.GetByteCount(document) : 0, sink.ExpandedBytes);
    }

    [Fact]
    public void Both_readers_observe_pre_cancelled_requests_before_opening_input()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stream = new MemoryStream();
        Assert.Throws<OperationCanceledException>(() => ArchiveWordTextReader.Read(stream, Sink(ct: cancellation.Token), 1));
        Assert.Throws<OperationCanceledException>(() => ArchiveLegacyWordTextReader.Read([], Sink(ct: cancellation.Token)));
    }

    private static void Put16(byte[] fixture, int at, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(fixture.AsSpan(at), value);
    private static void Put32(byte[] fixture, int at, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(fixture.AsSpan(at), value);

    [Theory]
    [InlineData(0x0a, 0x8102)]
    [InlineData(0x02, 0x0101)]
    [InlineData(0x20, 10)]
    [InlineData(0x3e, 21)]
    [InlineData(0x98, 0x42)]
    [InlineData(0x382, 1)]
    public void Word97_unsupported_layouts_emit_no_main_story(int position, int value)
    {
        byte[] fixture = Word97Bytes();
        Put16(fixture, Word + position, (ushort)value);
        var sink = Sink();
        Assert.Equal((true, true), ArchiveLegacyWordTextReader.Read(fixture, sink));
        Assert.Empty(sink.Build("fixture.doc", "archive").Segments);
    }

    [Fact]
    public void Word97_empty_main_story_is_supported_without_opening_a_table()
    {
        byte[] fixture = Word97Bytes();
        Put32(fixture, Word + 0x4c, 0);
        Put16(fixture, Word + 0x0a, 0x1204); // selected 1Table is absent and must not be opened
        var sink = Sink();
        Assert.Equal((true, false), ArchiveLegacyWordTextReader.Read(fixture, sink));
        Assert.Empty(sink.Build("fixture.doc", "archive").Segments);
    }

    [Theory]
    [InlineData("missing-document")]
    [InlineData("bad-document-signature")]
    [InlineData("short-story")]
    [InlineData("story-beyond-stream")]
    [InlineData("missing-selected-table")]
    [InlineData("table-short")]
    [InlineData("table-outside")]
    [InlineData("property-incomplete")]
    [InlineData("property-size")]
    [InlineData("no-piece-table")]
    [InlineData("piece-shape")]
    [InlineData("nonzero-first-character")]
    [InlineData("no-character-advance")]
    [InlineData("odd-compressed-offset")]
    [InlineData("text-beyond-data")]
    public void Word97_incomplete_local_data_does_not_publish_any_piece(string invalid)
    {
        byte[] fixture = Word97Bytes();
        switch (invalid)
        {
            case "missing-document": Encoding.Unicode.GetBytes("O").CopyTo(fixture, Dir + 128); break;
            case "bad-document-signature": Put16(fixture, Word, 0); break;
            case "short-story": Put32(fixture, Word + 0x40, 100); break;
            case "story-beyond-stream": Put32(fixture, Word + 0x40, 4097); break;
            case "missing-selected-table": Put16(fixture, Word + 0x0a, 0x1204); break;
            case "table-short": Put32(fixture, Word + 0x1a6, 4); break;
            case "table-outside": Put32(fixture, Word + 0x1a2, 4096); break;
            case "property-incomplete":
                for (int i = 0; i < 4; i++) fixture[Table + i] = 0;
                fixture[Table] = 1; fixture[Table + 3] = 1;
                Put32(fixture, Word + 0x1a6, 5);
                break;
            case "property-size": fixture[Table] = 1; Put16(fixture, Table + 1, 63); break;
            case "no-piece-table": fixture[Table] = 0; break;
            case "piece-shape": Put32(fixture, Table + 1, 29); Put32(fixture, Word + 0x1a6, 34); break;
            case "nonzero-first-character": Put32(fixture, Table + 5, 1); break;
            case "no-character-advance": Put32(fixture, Table + 9, 0); break;
            case "odd-compressed-offset": fixture[Table + 19] |= 1; break;
            case "text-beyond-data": Put32(fixture, Table + 27, 4095); break;
        }
        var sink = Sink();
        Assert.Throws<InvalidDataException>(() => ArchiveLegacyWordTextReader.Read(fixture, sink));
        Assert.Empty(sink.Build("fixture.doc", "archive").Segments);
    }

    [Fact]
    public void Word97_uses_selected_table_and_preserves_only_literal_main_story_controls()
    {
        byte[] fixture = Word97Bytes();
        // Keep the original synthetic character positions; transform two pieces in place.
        fixture[Dir + 2 * 128] = (byte)'1';
        Put16(fixture, Word + 0x0a, 0x1204);
        fixture.AsSpan(Table, 33).CopyTo(fixture.AsSpan(Table + 4));
        fixture[Table] = 1; Put16(fixture, Table + 1, 1); fixture[Table + 3] = 0;
        Put32(fixture, Word + 0x1a6, 37);
        byte[] compressed = [0x15, (byte)'a', 0x9f, 0x91, 0x07, (byte)'b', 0x0b, (byte)'c', 0x13,
            (byte)'x', 0x13, (byte)'y', 0x15, (byte)'z', 0x15];
        compressed.CopyTo(fixture, Word + 0x400);
        Encoding.Unicode.GetBytes("d\u0001\t\ne\r\ff!\r").CopyTo(fixture, Word + 0x600);
        var sink = Sink();
        Assert.Equal((true, false), ArchiveLegacyWordTextReader.Read(fixture, sink));
        var segment = Assert.Single(sink.Build("fixture.doc", "archive").Segments);
        Assert.Equal("aŸ‘\tb\ncd\t\ne\n\nf!", segment.Text);
        Assert.Equal("main story", segment.Position.Heading);
    }

    [Fact]
    public void Word97_zero_text_budget_does_not_emit_partial_story()
    {
        var sink = Sink(new ExtractionLimits(MaxCharacters: 0));
        Assert.Equal((false, false), ArchiveLegacyWordTextReader.Read(Word97Bytes(), sink));
        Assert.Empty(sink.Build("fixture.doc", "archive").Segments);
    }

    // Synthetic MS-CFB v3 / Word 97 FIB & CLX regular-stream fixture. The explicit
    // sector layout and baseline text pieces mirror the existing archive integration fixture.
    private static byte[] Word97Bytes()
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
        U16(Word + 0x0a, 0x1004);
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
}
