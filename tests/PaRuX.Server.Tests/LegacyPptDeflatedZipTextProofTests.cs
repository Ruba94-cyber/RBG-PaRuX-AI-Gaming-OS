using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptDeflatedZipTextProofTests
{
    [Theory]
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.NoCompression)]
    public void Ordinary_method_eight_zip_requires_exact_frame_then_proves_visible_current_slides(CompressionLevel level)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.RegularAuthoredContainer();
        byte[] zip = Write(deflated: Deflate(deck, level), deck);
        using (var ordinary = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            using var content = Assert.Single(ordinary.Entries).Open();
            using var roundtrip = new MemoryStream();
            content.CopyTo(roundtrip);
            Assert.Equal(deck, roundtrip.ToArray());
        }

        Assert.Equal(LegacyPptStoredZipStatus.Proven, LegacyPptStoredZipMemberProof.Read(zip, out var member));
        Assert.Equal(deck, member.Bytes.ToArray());
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptStoredZipTextProof.Read(zip, 3, 25, out var result));
        Assert.NotNull(result);
        Assert.Equal("lesson.ppt", result.MemberName);
        Assert.Collection(result.Slides,
            first => { Assert.Equal(1, first.Ordinal); Assert.Equal("first visible", first.Text); },
            last => { Assert.Equal(3, last.Ordinal); Assert.Equal("last visible", last.Text); });
        Assert.Equal(LegacyPptRevisionStatus.LimitReached,
            LegacyPptStoredZipTextProof.Read(zip, 3, 24, out result));
        Assert.Null(result);
    }

    [Fact]
    public void Shortened_or_padded_ordinary_frame_and_length_or_crc_disagreement_never_return_member()
    {
        byte[] deck = LegacyPptCfbStreamProofTests.RegularAuthoredContainer();
        byte[] deflated = Deflate(deck, CompressionLevel.Optimal);
        foreach (byte[] zip in new[] {
            Write(deflated[..^1], deck), Write([.. deflated, 0], deck),
            Write(deflated, deck, (uint)deck.Length - 1), Write(deflated, deck, (uint)deck.Length + 1),
            Write(deflated, deck, checksum: 0)
        })
        {
            Assert.Equal(LegacyPptStoredZipStatus.Invalid, LegacyPptStoredZipMemberProof.Read(zip, out var member));
            Assert.True(member.Bytes.IsEmpty);
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptStoredZipTextProof.Read(zip, 8, 1024, out var text));
            Assert.Null(text);
        }
    }

    [Fact]
    public void Additive_scan_hint_reads_only_headers_and_is_not_a_body_proof()
    {
        byte[] deck = LegacyPptCfbStreamProofTests.RegularAuthoredContainer();
        byte[] compressed = Deflate(deck, CompressionLevel.NoCompression);
        byte[] incomplete = Write(compressed[..^1], deck);
        using var probe = new MeteredZip(incomplete);
        Assert.True(LegacyPptStoredZipMemberProof.HasDeflatedRootMemberHeaders(probe, incomplete.Length, default));
        Assert.InRange(probe.BytesRead, 1, 338);
        Assert.Equal(LegacyPptStoredZipStatus.Invalid,
            LegacyPptStoredZipMemberProof.Read(incomplete, out _));
        byte[] stored = LegacyPptStoredZipMemberProofTests.WriteZip("lesson.ppt", deck);
        using var prior = new MeteredZip(stored);
        Assert.False(LegacyPptStoredZipMemberProof.HasDeflatedRootMemberHeaders(prior, stored.Length, default));
        Assert.InRange(prior.BytesRead, 1, 338);
    }

    private sealed class MeteredZip(byte[] data) : MemoryStream(data)
    {
        internal int BytesRead { get; private set; }
        public override int Read(Span<byte> destination)
        {
            int n = base.Read(destination);
            BytesRead += n;
            return n;
        }
    }

    [Fact]
    public void Ordinary_export_flushed_before_the_writer_closed_is_not_a_complete_frame()
    {
        byte[] deck = LegacyPptCfbStreamProofTests.RegularAuthoredContainer();
        using var output = new MemoryStream();
        byte[] unfinished;
        using (var encoder = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            encoder.Write(deck);
            encoder.Flush();
            unfinished = output.ToArray();
        }
        byte[] complete = output.ToArray();
        Assert.True(unfinished.Length < complete.Length);
        Assert.Equal(LegacyPptStoredZipStatus.Invalid,
            LegacyPptStoredZipMemberProof.Read(Write(unfinished, deck), out var member));
        Assert.True(member.Bytes.IsEmpty);
        Assert.Equal(LegacyPptStoredZipStatus.Proven,
            LegacyPptStoredZipMemberProof.Read(Write(complete, deck), out member));
        Assert.Equal(deck, member.Bytes.ToArray());
    }

    [Fact]
    public void Compressed_member_limit_and_hidden_slide_refuse_all_text()
    {
        byte[] deck = new byte[LegacyPptStoredZipMemberProof.MaximumMemberBytes + 1];
        byte[] zip = Write(Deflate(deck, CompressionLevel.Optimal), deck);
        Assert.Equal(LegacyPptRevisionStatus.LimitReached, LegacyPptStoredZipTextProof.Read(zip, 8, 1024, out var result));
        Assert.Null(result);

        var hidden = LegacyPptCfbStreamProofTests.AuthoredContainer(hidden: true);
        zip = Write(Deflate(hidden.Container, CompressionLevel.Optimal), hidden.Container);
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(zip, 8, 1024, out result));
        Assert.Null(result);
        Assert.Throws<OperationCanceledException>(() => LegacyPptStoredZipTextProof.Read(zip, 8, 1024, out result,
            new CancellationToken(canceled: true)));
        Assert.Null(result);
    }

    internal static byte[] OrdinaryDeflatedZip(string name, byte[] deck, CompressionLevel level = CompressionLevel.Optimal) =>
        LegacyPptStoredZipMemberProofTests.WriteZip(name, deck, method: 8, wire: Deflate(deck, level));

    private static byte[] Write(byte[] deflated, byte[] expanded, uint? declared = null, uint? checksum = null)
        => LegacyPptStoredZipMemberProofTests.WriteZip("lesson.ppt", expanded,
            method: 8, declared: declared, wire: deflated, declaredCrc: checksum);

    private static byte[] Deflate(byte[] deck, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (var encoder = new DeflateStream(output, level, leaveOpen: true))
            encoder.Write(deck);
        return output.ToArray();
    }
}
