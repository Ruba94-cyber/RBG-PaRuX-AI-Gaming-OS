using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptStoredZipMemberProofTests
{
    private static readonly byte[] Inert = "123456789"u8.ToArray();
    private const uint Regular = 0x81A40000;

    [Fact]
    public void Reads_an_ordinary_authored_STORED_zip_into_a_private_verified_copy()
    {
        byte[] zip = WriteZip("lesson 1.ppt", Inert);
        using var ordinary = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var entry = Assert.Single(ordinary.Entries);
        Assert.Equal("lesson 1.ppt", entry.FullName);
        using var member = entry.Open();
        using var materialized = new MemoryStream();
        member.CopyTo(materialized);
        Assert.Equal(Inert, materialized.ToArray());
        Assert.Equal(0xCBF43926U, BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(14)));
        Assert.Equal(LegacyPptStoredZipStatus.Proven, LegacyPptStoredZipMemberProof.Read(zip, out var proof));
        Assert.Equal("lesson 1.ppt", proof.Name);
        Assert.Equal(Inert, proof.Bytes.ToArray());
        zip[42] ^= 0x40;
        Assert.Equal(Inert, proof.Bytes.ToArray());
        Assert.Equal(LegacyPptStoredZipStatus.Invalid, LegacyPptStoredZipMemberProof.Read(zip, out var changed));
        Assert.True(changed.Bytes.IsEmpty);
    }

    [Theory]
    [InlineData("unknown-type", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("directory", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("wrong-extension", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("subdirectory", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("unknown-creator", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("method", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("descriptor", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("hidden", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("two-entries", (int)LegacyPptStoredZipStatus.Unsupported)]
    [InlineData("empty", (int)LegacyPptStoredZipStatus.Invalid)]
    [InlineData("mismatch", (int)LegacyPptStoredZipStatus.Invalid)]
    [InlineData("missing-end", (int)LegacyPptStoredZipStatus.Invalid)]
    [InlineData("trailing-byte", (int)LegacyPptStoredZipStatus.Invalid)]
    [InlineData("declared-short", (int)LegacyPptStoredZipStatus.Invalid)]
    public void Refused_metadata_or_input_returns_no_partial_member(string variation, int status)
    {
        byte[] zip = variation switch
        {
            "unknown-type" => WriteZip("note.ppt", Inert, attrs: 0),
            "directory" => WriteZip("note.ppt", Inert, attrs: 0x41ED0010),
            "wrong-extension" => WriteZip("note.txt", Inert),
            "subdirectory" => WriteZip("slides/note.ppt", Inert),
            "unknown-creator" => WriteZip("note.ppt", Inert, creator: 20),
            "method" => WriteZip("note.ppt", Inert, method: 9),
            "descriptor" => WriteZip("note.ppt", Inert, flags: 8),
            "hidden" => WriteZip("note.ppt", Inert, attrs: Regular | 2U),
            "two-entries" => WriteZip("note.ppt", Inert, secondName: "second.ppt"),
            "empty" => WriteZip("note.ppt", []),
            "mismatch" => WriteZip("note.ppt", Inert, localName: "note.txt"),
            "missing-end" => WriteZip("note.ppt", Inert)[..^22],
            "trailing-byte" => WriteZip("note.ppt", Inert).Concat(new byte[1]).ToArray(),
            "declared-short" => WriteZip("note.ppt", Inert, declared: 8),
            _ => throw new ArgumentOutOfRangeException(nameof(variation))
        };
        Assert.Equal((LegacyPptStoredZipStatus)status, LegacyPptStoredZipMemberProof.Read(zip, out var result));
        Assert.Null(result.Name);
        Assert.True(result.Bytes.IsEmpty);
    }

    [Fact]
    public void Exact_cap_is_inclusive_and_cancellation_does_not_publish()
    {
        int max = LegacyPptStoredZipMemberProof.MaximumMemberBytes;
        byte[] atLimit = WriteZip("test.ppt", new byte[max]);
        Assert.Equal(LegacyPptStoredZipStatus.Proven, LegacyPptStoredZipMemberProof.Read(atLimit, out var proof));
        Assert.Equal(max, proof.Bytes.Length);
        Assert.Equal(LegacyPptStoredZipStatus.LimitReached, LegacyPptStoredZipMemberProof.Read(
            WriteZip("test.ppt", new byte[max + 1]), out var large));
        Assert.True(large.Bytes.IsEmpty);
        Assert.Equal(LegacyPptStoredZipStatus.LimitReached, LegacyPptStoredZipMemberProof.Read(
            new byte[LegacyPptStoredZipMemberProof.MaximumZipBytes + 1], out _));
        Assert.Throws<OperationCanceledException>(() => LegacyPptStoredZipMemberProof.Read(
            atLimit, out proof, new CancellationToken(canceled: true)));
        Assert.True(proof.Bytes.IsEmpty);
    }

    internal static byte[] WriteZip(string name, byte[] payload, uint attrs = Regular, ushort creator = 0x0314,
        ushort method = 0, ushort flags = 0, string? localName = null, uint? declared = null, string? secondName = null,
        byte[]? wire = null, uint? declaredCrc = null, Encoding? nameEncoding = null)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        nameEncoding ??= Encoding.ASCII;
        byte[] centralName = nameEncoding.GetBytes(name), local = nameEncoding.GetBytes(localName ?? name);
        byte[] second = secondName is null ? [] : nameEncoding.GetBytes(secondName);
        wire ??= payload;
        uint crc = declaredCrc ?? Crc(payload), size = declared ?? (uint)payload.Length;
        uint compressed = method == 0 ? size : (uint)wire.Length;
        const uint dosTime = 0x5C230000;
        Local(local);
        uint secondOffset = (uint)buffer.Position;
        if (secondName is not null) Local(second);
        uint centralOffset = (uint)buffer.Position;
        Central(centralName, 0);
        if (secondName is not null) Central(second, secondOffset);
        uint centralLength = (uint)buffer.Position - centralOffset;
        ushort count = secondName is null ? (ushort)1 : (ushort)2;
        writer.Write(0x06054B50U); writer.Write(0U); writer.Write(count); writer.Write(count);
        writer.Write(centralLength); writer.Write(centralOffset); writer.Write((ushort)0);
        return buffer.ToArray();

        void Local(byte[] filename)
        {
            writer.Write(0x04034B50U); writer.Write((ushort)20); writer.Write(flags); writer.Write(method);
            writer.Write(dosTime); writer.Write(crc); writer.Write(compressed); writer.Write(size);
            writer.Write((ushort)filename.Length); writer.Write((ushort)0);
            writer.Write(filename); writer.Write(wire);
        }

        void Central(byte[] filename, uint offset)
        {
            writer.Write(0x02014B50U); writer.Write(creator); writer.Write((ushort)20);
            writer.Write(flags); writer.Write(method); writer.Write(dosTime); writer.Write(crc);
            writer.Write(compressed); writer.Write(size); writer.Write((ushort)filename.Length);
            writer.Write(0UL); writer.Write(attrs); writer.Write(offset); writer.Write(filename);
        }
    }

    private static uint Crc(byte[] bytes)
    {
        uint[] table = new uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            uint word = (uint)i;
            for (int bit = 0; bit < 8; bit++)
                word = (word & 1) != 0 ? 0xEDB88320U ^ (word >> 1) : word >> 1;
            table[i] = word;
        }
        uint crc = uint.MaxValue;
        foreach (byte value in bytes) crc = table[(crc ^ value) & 255] ^ (crc >> 8);
        return ~crc;
    }
}
