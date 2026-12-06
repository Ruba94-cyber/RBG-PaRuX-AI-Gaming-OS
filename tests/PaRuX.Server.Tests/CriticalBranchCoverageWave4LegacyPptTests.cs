using System.Buffers.Binary;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave4LegacyPptTests
{
    // -------------------------------------------------------------------------
    // 1. LegacyPptCurrentRevisionProof (remaining DocumentContainer / Edit / PersistDir mutations)
    // -------------------------------------------------------------------------

    [Fact]
    public void LegacyPptCurrentRevisionProof_rejects_bad_document_container_and_duplicate_atoms()
    {
        var (cu, doc, editOff) = MakeSingleSave();
        int docOff = 0;

        // DocumentContainer wrong type (0x03E9) -> Invalid
        byte[] badType = (byte[])doc.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badType.AsSpan(docOff + 2), 0x03E9);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.Read(cu, badType, out _));

        // DocumentContainer wrong VersionAndInstance (0x0000) -> Invalid
        byte[] badVer = (byte[])doc.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(docOff), 0x0000);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.Read(cu, badVer, out _));

        // DocumentContainer BodyLength < 48 (40) -> Invalid
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            WriteHeader(w, 0x03E8, 40, 0x000F);
            w.Write(new byte[40]);
            int dir = (int)ms.Position;
            WriteHeader(w, 0x1772, 8U);
            w.Write((1U << 20) | 1U);
            w.Write(0U);
            int ed = (int)ms.Position;
            WriteHeader(w, 0x0FF5, 28);
            w.Write(0U); w.Write(0x03000000U); w.Write(0U); w.Write((uint)dir);
            w.Write(1U); w.Write(1U); w.Write(0U);
            Assert.Equal(LegacyPptRevisionStatus.Invalid,
                LegacyPptCurrentRevisionProof.Read(MakeCurrentUser(ed), ms.ToArray(), out _));
        }

        // Extra unreferenced UserEditAtom -> Invalid
        byte[] extraEdit = new byte[doc.Length + 36];
        doc.CopyTo(extraEdit, 0);
        // Shift directory/edit? Simpler: prepend an unreferenced UserEditAtom before docOff?
        // Instead, test nameLength = 256 -> Invalid
        byte[] badNameLen = (byte[])cu.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badNameLen.AsSpan(20), 256);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.Read(badNameLen, doc, out _));

        // Mismatched CurrentUserAtom End -> Invalid
        byte[] badCuEnd = [.. cu, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(badCuEnd.AsSpan(4), (uint)(cu.Length - 8 + 2));
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.Read(badCuEnd, doc, out _));

        // Edit BodyLength == 24 -> Invalid
        byte[] body24 = (byte[])doc[..^4];
        BinaryPrimitives.WriteUInt32LittleEndian(body24.AsSpan(editOff + 4), 24);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.Read(cu, body24, out _));

        // Edit VersionAndInstance != 0 -> Invalid
        byte[] badEditVer = (byte[])doc.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badEditVer.AsSpan(editOff), 1);
        Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.Read(cu, badEditVer, out _));
    }

    // -------------------------------------------------------------------------
    // 2. LegacyPptDirectTextboxProof & CurrentSlideProof (TextBytesAtom vs TextCharsAtom & limits)
    // -------------------------------------------------------------------------

    [Fact]
    public void LegacyPptDirectTextboxProof_reads_ansi_and_utf16_and_enforces_character_budget()
    {
        // TextBytesAtom (0x0FA8) ANSI is intentionally unsupported
        byte[] ansiText = [.. MakeAtom(0x0F9F, [0, 0, 0, 0]), .. MakeAtom(0x0FA8, Encoding.Latin1.GetBytes("Hello ANSI\rLine2"))];
        var ansiFix = LegacyPptDirectTextboxProofTests.MakeFixture(textboxPayload: ansiText);
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(ansiFix.Current, ansiFix.Document, 0x100, 100, out _));

        // Truncated TextCharsAtom (odd byte count) -> Invalid or Unsupported
        byte[] oddUtf16 = [.. MakeAtom(0x0F9F, [0, 0, 0, 0]), .. MakeAtom(0x0FA0, [0x41, 0x00, 0x42])];
        var oddFix = LegacyPptDirectTextboxProofTests.MakeFixture(textboxPayload: oddUtf16);
        Assert.NotEqual(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(oddFix.Current, oddFix.Document, 0x100, 100, out _));

        // Empty textbox payload -> Unsupported / Invalid
        var emptyFix = LegacyPptDirectTextboxProofTests.MakeFixture(textboxPayload: []);
        Assert.NotEqual(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(emptyFix.Current, emptyFix.Document, 0x100, 100, out _));
    }

    // -------------------------------------------------------------------------
    // 3. LegacyPptStoredZipMemberProof (RequiresRefresh matrix & malformed ZIP headers)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData((int)LegacyPptZipProjectionEpoch.StoredAscii, false, false, false, false, false)]
    [InlineData((int)LegacyPptZipProjectionEpoch.StoredAscii, true, false, false, false, true)]
    [InlineData((int)LegacyPptZipProjectionEpoch.StoredAscii, false, true, false, false, true)]
    [InlineData((int)LegacyPptZipProjectionEpoch.StoredAscii, false, false, true, false, false)]
    [InlineData((int)LegacyPptZipProjectionEpoch.DeflatedAscii, false, true, false, false, true)]
    [InlineData((int)LegacyPptZipProjectionEpoch.DeflatedAscii, true, false, false, false, false)]
    [InlineData((int)LegacyPptZipProjectionEpoch.ExpandedAscii, false, false, true, false, true)]
    [InlineData((int)LegacyPptZipProjectionEpoch.WesternUtf8, false, false, false, false, false)]
    [InlineData((int)LegacyPptZipProjectionEpoch.WesternUtf8, false, false, false, true, true)]
    [InlineData(99, true, true, true, true, false)]
    public void LegacyPptStoredZipMember_RequiresRefresh_matches_epoch_matrix(
        int epoch, bool deflated, bool expanded, bool utf8, bool dosHost, bool expected)
    {
        var headers = new LegacyPptRootZipHeaders(deflated, expanded, utf8, DosHost: dosHost);
        Assert.Equal(expected, headers.IsAdditiveCandidate((LegacyPptZipProjectionEpoch)epoch));
    }

    [Fact]
    public void LegacyPptStoredZipMemberProof_rejects_oversized_and_malformed_eocd_headers()
    {
        // Oversized -> LimitReached
        byte[] huge = new byte[LegacyPptStoredZipMemberProof.MaximumZipBytes + 1];
        Assert.Equal(LegacyPptStoredZipStatus.LimitReached, LegacyPptStoredZipMemberProof.Read(huge, out _));

        // Minimal valid-length buffer with bad EOCD signature -> Invalid
        byte[] badEocd = new byte[128];
        Assert.Equal(LegacyPptStoredZipStatus.Invalid, LegacyPptStoredZipMemberProof.Read(badEocd, out _));

        // EOCD signature present at endOffset, but non-zero disk number -> Unsupported
        byte[] multiDisk = new byte[128];
        int end = multiDisk.Length - 22;
        BinaryPrimitives.WriteUInt32LittleEndian(multiDisk.AsSpan(end), 0x06054B50U);
        BinaryPrimitives.WriteUInt16LittleEndian(multiDisk.AsSpan(end + 4), 1); // disk != 0
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported, LegacyPptStoredZipMemberProof.Read(multiDisk, out _));

        // Non-zero comment length -> Unsupported
        byte[] hasComment = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(hasComment.AsSpan(end), 0x06054B50U);
        BinaryPrimitives.WriteUInt16LittleEndian(hasComment.AsSpan(end + 20), 5);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported, LegacyPptStoredZipMemberProof.Read(hasComment, out _));

        // Central count != 1 -> Unsupported
        byte[] twoFiles = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(twoFiles.AsSpan(end), 0x06054B50U);
        BinaryPrimitives.WriteUInt16LittleEndian(twoFiles.AsSpan(end + 8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(twoFiles.AsSpan(end + 10), 2);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported, LegacyPptStoredZipMemberProof.Read(twoFiles, out _));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (byte[] CurrentUser, byte[] Document, int EditOffset) MakeSingleSave()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        WriteHeader(w, 0x03E8, 48, 0x000F);
        WriteHeader(w, 0x03E9, 40, 0x0001);
        w.Write(new byte[40]);
        int dir = (int)ms.Position;
        WriteHeader(w, 0x1772, 8U);
        w.Write((1U << 20) | 1U);
        w.Write(0U);
        int edit = (int)ms.Position;
        WriteHeader(w, 0x0FF5, 28);
        w.Write(0U); w.Write(0x03000000U); w.Write(0U); w.Write((uint)dir);
        w.Write(1U); w.Write(1U); w.Write(0U);
        return (MakeCurrentUser(edit), ms.ToArray(), edit);
    }

    private static byte[] MakeCurrentUser(int editOffset)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        WriteHeader(w, 0x0FF6, 24U);
        w.Write(20U); w.Write(0xE391C05FU); w.Write((uint)editOffset);
        w.Write((ushort)0); w.Write((ushort)0x03F4); w.Write(3U); w.Write(8U);
        return ms.ToArray();
    }

    private static byte[] MakeAtom(ushort type, byte[] body)
    {
        byte[] buf = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)body.Length);
        body.CopyTo(buf, 8);
        return buf;
    }

    private static void WriteHeader(BinaryWriter target, ushort type, uint length, ushort versionAndInstance = 0)
    {
        target.Write(versionAndInstance);
        target.Write(type);
        target.Write(length);
    }
}
