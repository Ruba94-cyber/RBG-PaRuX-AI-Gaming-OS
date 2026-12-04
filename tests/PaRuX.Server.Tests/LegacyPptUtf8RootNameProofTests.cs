using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptUtf8RootNameProofTests
{
    [Theory]
    [InlineData("Qualità v1.2.ppt", false)]
    [InlineData("Équipe Œuvre (copie).PPT", true)]
    [InlineData("Økonomi År.pPt", false)]
    public void Exact_flagged_NFC_Western_Latin_names_keep_archive_identity_and_visible_slide_ordinals(string name, bool deflated)
    {
        byte[] file = WriteZip(name, deflated);
        using (var archive = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read))
            Assert.Equal(name, Assert.Single(archive.Entries).FullName);
        using var headers = new MemoryStream(file);
        var candidate = Assert.IsType<LegacyPptRootZipHeaders>(
            LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(headers, file.Length, default));
        Assert.True(candidate.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.StoredAscii));
        Assert.True(candidate.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.DeflatedAscii));
        Assert.True(candidate.IsAdditiveCandidate(LegacyPptZipProjectionEpoch.ExpandedAscii));
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
        Assert.NotNull(result);
        Assert.Equal(name, result.MemberName);
        Assert.Collection(result.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last"), last));
    }

    [Theory]
    [InlineData("Qualita\u0300 v1.2.ppt")]
    [InlineData("Archivio/Qualità.ppt")]
    [InlineData("市場.ppt")]
    public void Canonically_distinct_or_unsupported_names_are_not_rewritten_into_a_supported_member(string name)
    {
        byte[] file = WriteZip(name);
        using var headers = new MemoryStream(file);
        Assert.Null(LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(headers, file.Length, default));
        Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
        Assert.Null(result);
    }

    [Fact]
    public void Both_headers_must_bind_the_same_UTF8_flag_and_raw_name_bytes()
    {
        byte[] inconsistentFlag = WriteZip("Qualità.ppt");
        BinaryPrimitives.WriteUInt16LittleEndian(inconsistentFlag.AsSpan(6), 0);
        byte[] differentRawName = WriteZip("Qualità.ppt", otherLocalName: "Qualité.ppt");
        foreach (byte[] file in new[] { inconsistentFlag, differentRawName })
        {
            using var headers = new MemoryStream(file);
            Assert.Null(LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(headers, file.Length, default));
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
            Assert.Null(result);
        }
    }

    [Fact]
    public void Unflagged_or_legacy_single_byte_metadata_is_not_guessed_as_UTF8()
    {
        byte[] missingFlag = WriteZip("Qualità.ppt", flags: 0);
        byte[] oldEncoding = WriteZip("Qualità.ppt", encoding: Encoding.Latin1);
        foreach (byte[] file in new[] { missingFlag, oldEncoding })
        {
            Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptStoredZipTextProof.Read(file, 3, 9, out var result));
            Assert.Null(result);
        }
    }

    [Fact]
    public void Name_cap_is_counted_in_UTF8_bytes_not_UTF16_characters()
    {
        byte[] exact = WriteZip(new string('à', 58) + ".ppt");  // 116 + 4 bytes
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptStoredZipTextProof.Read(exact, 3, 9, out _));
        byte[] tooLong = WriteZip(new string('à', 59) + ".ppt");
        Assert.Equal(LegacyPptRevisionStatus.LimitReached, LegacyPptStoredZipTextProof.Read(tooLong, 3, 9, out var result));
        Assert.Null(result);
    }

    internal static byte[] WriteZip(string name, bool deflated = false, ushort flags = 0x0800,
        Encoding? encoding = null, string? otherLocalName = null)
    {
        byte[] deck = LegacyPptCfbStreamProofTests.MixedAuthoredContainer();
        using var output = new MemoryStream();
        if (deflated)
            using (var writer = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                writer.Write(deck);
        return LegacyPptStoredZipMemberProofTests.WriteZip(name, deck, flags: flags,
            method: deflated ? (ushort)8 : (ushort)0, localName: otherLocalName,
            wire: deflated ? output.ToArray() : null, nameEncoding: encoding ?? Encoding.UTF8);
    }
}
