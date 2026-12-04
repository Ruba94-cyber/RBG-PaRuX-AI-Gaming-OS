using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptDosRootZipProofTests
{
    [Theory]
    [InlineData(false, 0x00U, "Quarterly Review.ppt")]
    [InlineData(false, 0x01U, "Quarterly Review.PPT")]
    [InlineData(false, 0x20U, "Qualità v1.2.ppt")]
    [InlineData(true, 0x21U, "Quarterly Review (copy).ppt")]
    [InlineData(true, 0x80U, "Qualità v1.2.PPT")]
    public void Ordinary_FAT_DOS_root_member_preserves_name_and_proves_visible_slides(
        bool deflated, uint attributes, string name)
    {
        byte[] file = WriteZip(name, deflated, attributes);
        using (var archive = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
            Assert.Equal(name, Assert.Single(archive.Entries).FullName);
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
        Assert.NotNull(result);
        Assert.Equal(name, result.MemberName);
        Assert.Collection(result.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last"), last));
        using var probe = new MeteredHeaderInput(file);
        var headers = Assert.IsType<LegacyPptRootZipHeaders>(
            LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(probe, file.Length, default));
        Assert.True(headers.DosHost);
        Assert.True(headers.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.StoredAscii));
        Assert.True(headers.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.DeflatedAscii));
        Assert.True(headers.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.ExpandedAscii));
        Assert.True(headers.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.WesternUtf8));
        Assert.InRange(probe.BytesRead, 1, 338);
    }

    [Theory]
    [InlineData(0x02U)]       // Hidden.
    [InlineData(0x04U)]       // System.
    [InlineData(0x08U)]       // FAT volume label.
    [InlineData(0x10U)]       // Directory.
    [InlineData(0x80U | 0x20U)] // Mixed normal/archive is not needed for this subset.
    [InlineData(0x0400U)]     // Not an ordinary FAT/DOS attribute.
    [InlineData(0xA1FF0000U)] // Nonzero upper mode, refused for FAT/DOS even if the name looks ordinary.
    public void Nonordinary_or_ambiguous_FAT_DOS_attributes_return_no_body(uint attributes)
    {
        byte[] file = WriteZip("Quarterly.ppt", deflated: false, attributes);
        using var probe = new MeteredHeaderInput(file);
        Assert.Null(LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(probe, file.Length, default));
        Assert.InRange(probe.BytesRead, 1, 338);
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
        Assert.Null(result);
    }

    [Fact]
    public void A_different_creator_or_data_descriptor_is_still_outside_the_exact_proof()
    {
        byte[] otherCreator = WriteZip("Quarterly.ppt", deflated: false, 0x20U, creator: 0x0A14);
        byte[] descriptor = WriteZip("Quarterly.ppt", deflated: true, 0x20U, flags: 0x0808);
        foreach (var file in new[] { otherCreator, descriptor })
        {
            Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
            Assert.Null(result);
        }
    }

    [Fact]
    public void A_supported_UNIX_UTF8_name_does_not_trigger_a_v12_refresh()
    {
        byte[] file = LegacyPptUtf8RootNameProofTests.WriteZip("Qualità v1.2.PPT", deflated: true);
        using var probe = new MeteredHeaderInput(file);
        var headers = Assert.IsType<LegacyPptRootZipHeaders>(
            LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(probe, file.Length, default));
        Assert.False(headers.DosHost);
        Assert.True(headers.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.ExpandedAscii));
        Assert.False(headers.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.WesternUtf8));
        Assert.InRange(probe.BytesRead, 1, 338);
    }

    private sealed class MeteredHeaderInput(byte[] file) : MemoryStream(file)
    {
        internal int BytesRead { get; private set; }
        public override int Read(Span<byte> destination)
        {
            int count = base.Read(destination);
            BytesRead += count;
            return count;
        }
    }

    internal static byte[] WriteZip(string name, bool deflated, uint attributes, ushort creator = 0x0014,
        ushort flags = 0x0800)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        using var compressed = new MemoryStream();
        if (deflated)
        {
            using var encoder = new DeflateStream(compressed, CompressionLevel.Optimal, leaveOpen: true);
            encoder.Write(deck);
        }
        return LegacyPptStoredZipMemberProofTests.WriteZip(name, deck, attrs: attributes, creator: creator,
            method: deflated ? (ushort)8 : (ushort)0, flags: flags, wire: deflated ? compressed.ToArray() : null,
            nameEncoding: Encoding.UTF8);
    }
}
