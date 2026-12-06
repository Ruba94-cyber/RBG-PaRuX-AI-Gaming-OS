using System.Buffers.Binary;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave5LegacyPptTests
{
    private static byte[] MakeAtom(ushort type, byte[] body, ushort verInst = 0)
    {
        byte[] buf = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), verInst);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)body.Length);
        body.CopyTo(buf, 8);
        return buf;
    }

    private static byte[] MakeContainer(ushort type, params byte[][] children) =>
        MakeContainer(type, 0x000F, children);

    private static byte[] MakeContainer(ushort type, ushort verInst, params byte[][] children)
    {
        int len = children.Sum(c => c.Length);
        byte[] buf = new byte[8 + len];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), verInst);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)len);
        int pos = 8;
        foreach (byte[] child in children)
        {
            child.CopyTo(buf, pos);
            pos += child.Length;
        }
        return buf;
    }

    private static byte[] MakeCurrentUser(int editOffset)
    {
        byte[] cu = new byte[8 + 24];
        BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(2, 2), 0x0FF6);
        BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(4, 4), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(8, 4), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(12, 4), 0xE391C05FU);
        BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(16, 4), (uint)editOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(20, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(cu.AsSpan(22, 2), 0x03F4);
        BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(24, 4), 3U);
        BinaryPrimitives.WriteUInt32LittleEndian(cu.AsSpan(28, 4), 8U);
        return cu;
    }

    private static (byte[] Current, byte[] Document) WrapWithSinglePersist(byte[] docContainer, byte[] slideContainer,
        uint slidePersistId = 2, bool aliasSlideToDoc = false)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int docOff = (int)ms.Position;
        w.Write(docContainer);
        int slideOff = aliasSlideToDoc ? docOff : (int)ms.Position;
        if (!aliasSlideToDoc) w.Write(slideContainer);

        int dirOff = (int)ms.Position;
        // PersistDirectoryAtom (0x1772): 2 entries (persist 1 -> docOff, persist slidePersistId -> slideOff)
        byte[] dirBody = new byte[4 + 4 + 4 + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(dirBody.AsSpan(0, 4), (1U << 20) | 1U);
        BinaryPrimitives.WriteUInt32LittleEndian(dirBody.AsSpan(4, 4), (uint)docOff);
        BinaryPrimitives.WriteUInt32LittleEndian(dirBody.AsSpan(8, 4), (1U << 20) | slidePersistId);
        BinaryPrimitives.WriteUInt32LittleEndian(dirBody.AsSpan(12, 4), (uint)slideOff);
        w.Write(MakeAtom(0x1772, dirBody));

        int editOff = (int)ms.Position;
        byte[] editBody = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(editBody.AsSpan(4, 4), 0x03000000U);
        BinaryPrimitives.WriteUInt32LittleEndian(editBody.AsSpan(12, 4), (uint)dirOff);
        BinaryPrimitives.WriteUInt32LittleEndian(editBody.AsSpan(16, 4), 1U);
        BinaryPrimitives.WriteUInt32LittleEndian(editBody.AsSpan(20, 4), Math.Max(3U, slidePersistId + 1U));
        w.Write(MakeAtom(0x0FF5, editBody));

        return (MakeCurrentUser(editOff), ms.ToArray());
    }

    private static byte[] MakeValidSlide(ushort flags = 0x0000, ushort slideAtomVer = 2, int slideAtomLen = 24,
        bool includeSecondDrawing = false, bool colorsBeforeDrawing = false, bool duplicateColors = false,
        ushort colorsVer = 0x0010, int colorsLen = 32, bool skipInfo = false, bool duplicateInfo = false)
    {
        var children = new List<byte[]> { MakeAtom(0x03EF, new byte[slideAtomLen], slideAtomVer) };
        if (!skipInfo)
        {
            byte[] info = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(10, 2), flags);
            children.Add(MakeAtom(0x03F9, info));
            if (duplicateInfo) children.Add(MakeAtom(0x03F9, info));
        }
        if (colorsBeforeDrawing) children.Add(MakeAtom(0x07F0, new byte[colorsLen], colorsVer));
        children.Add(MakeContainer(0x040C, Array.Empty<byte[]>()));
        if (includeSecondDrawing) children.Add(MakeContainer(0x040C, Array.Empty<byte[]>()));
        if (!colorsBeforeDrawing)
        {
            children.Add(MakeAtom(0x07F0, new byte[colorsLen], colorsVer));
            if (duplicateColors) children.Add(MakeAtom(0x07F0, new byte[colorsLen], colorsVer));
        }
        return MakeContainer(0x03EE, children.ToArray());
    }

    private static byte[] MakeSlidePersistBody(uint persistId, uint refId, uint outlineCount, uint slideId)
    {
        byte[] body = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), persistId);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), refId);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), outlineCount);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), slideId);
        return body;
    }

    [Fact]
    public void ReadCurrentSlides_covers_document_and_reference_list_and_visibility_rejections()
    {
        byte[] validSlide = MakeValidSlide();
        byte[] docAtom = MakeAtom(0x03E9, new byte[40], 1);
        byte[] envAtom = MakeAtom(0x03F2, [], 0x000F);
        byte[] dggAtom = MakeAtom(0x040B, [], 0x000F);
        byte[] masterList = MakeContainer(0x0FF0, 0x001F, MakeAtom(0x03F3, MakeSlidePersistBody(3, 0, 0, 0x80000000U)));
        byte[] slideListValid = MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 0, 0x100)));
        byte[] endDoc = MakeAtom(0x03EA, []);

        // Baseline Proven
        byte[] docOk = MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, slideListValid, endDoc);
        var (cuOk, bytesOk) = WrapWithSinglePersist(docOk, validSlide);
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cuOk, bytesOk, out var slidesOk));
        Assert.Single(slidesOk);

        // Bad DocumentAtom (wrong type, wrong version, wrong body length)
        foreach (byte[] badDocAtom in new[] { MakeAtom(0x03F2, new byte[40], 1), MakeAtom(0x03E9, new byte[40], 2), MakeAtom(0x03E9, new byte[36], 1) })
        {
            var (cu, bytes) = WrapWithSinglePersist(MakeContainer(0x03E8, badDocAtom, endDoc), validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // Bad EndDocumentAtom (version != 0, bodyLength != 0, trailing atom after EndDocumentAtom)
        foreach (byte[] badDoc in new[]
        {
            MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, slideListValid, MakeAtom(0x03EA, [], 1)),
            MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, slideListValid, MakeAtom(0x03EA, [1, 2])),
            MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, slideListValid, endDoc, envAtom),
        })
        {
            var (cu, bytes) = WrapWithSinglePersist(badDoc, validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // Bad SlideListWithText (low nibble != 15, kind > 2, duplicate kind)
        foreach (byte[] badList in new[]
        {
            MakeContainer(0x0FF0, 0x0000),
            MakeContainer(0x0FF0, 0x003F),
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 0, 0x100)))
        })
        {
            byte[] doc = badList == null! ? [] : MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, slideListValid, badList, endDoc);
            var (cu, bytes) = WrapWithSinglePersist(doc, validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // Duplicate / bad Environment (0x03F2) & DrawingGroup (0x040B)
        foreach (byte[] badDoc in new[]
        {
            MakeContainer(0x03E8, docAtom, envAtom, envAtom, dggAtom, masterList, slideListValid, endDoc),
            MakeContainer(0x03E8, docAtom, MakeAtom(0x03F2, [], 0x0000), dggAtom, masterList, slideListValid, endDoc),
            MakeContainer(0x03E8, docAtom, envAtom, dggAtom, dggAtom, masterList, slideListValid, endDoc),
            MakeContainer(0x03E8, docAtom, envAtom, MakeAtom(0x040B, [], 0x0000), masterList, slideListValid, endDoc),
        })
        {
            var (cu, bytes) = WrapWithSinglePersist(badDoc, validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // Aliased live object offset -> Invalid
        {
            var (cu, bytes) = WrapWithSinglePersist(docOk, validSlide, aliasSlideToDoc: true);
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // SlidePersistAtom & outline TextHeaderAtom/TextCharsAtom/TextBytesAtom validations
        byte[] outlineListOk = MakeContainer(0x0FF0, 0x000F,
            MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)),
            MakeAtom(0x0F9F, new byte[4], 0x0010),
            MakeAtom(0x0FA0, [0x41, 0x00]));
        {
            var (cu, bytes) = WrapWithSinglePersist(MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, outlineListOk, endDoc), validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        byte[] outlineBytesOk = MakeContainer(0x0FF0, 0x000F,
            MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)),
            MakeAtom(0x0F9F, new byte[4], 0x0010),
            MakeAtom(0x0FA8, [0x41, 0x42]));
        {
            var (cu, bytes) = WrapWithSinglePersist(MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, outlineBytesOk, endDoc), validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        byte[][] invalidOutlineLists =
        [
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 0, 0x100), 1)),
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, new byte[16])),
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(0, 0, 0, 0x100))),
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 0, 0x99))),
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 9, 0x100))),
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100))), // outlineRemaining != 0 at end
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 0, 0x100)), MakeAtom(0x0F9F, new byte[4])), // outlineRemaining <= 0
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)), MakeAtom(0x0F9F, new byte[2])), // bad length
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)), MakeAtom(0x0F9F, new byte[4], 1)), // bad low nibble
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)), MakeAtom(0x0F9F, new byte[4], 0x0060)), // type > 5
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)), MakeAtom(0x0F9F, new byte[4]), MakeAtom(0x0FA0, [0x41])), // odd UTF-16
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)), MakeAtom(0x0F9F, new byte[4]), MakeAtom(0x0FA0, [0x41, 0x00], 1)), // bad ver
            MakeContainer(0x0FF0, 0x000F, MakeAtom(0x03F3, MakeSlidePersistBody(2, 0, 1, 0x100)), MakeAtom(0x0F9F, new byte[4]), MakeAtom(0x0FA0, [0x41, 0x00]), MakeAtom(0x0FA8, [0x41])), // duplicate contentSeen
        ];
        foreach (byte[] badOutline in invalidOutlineLists)
        {
            var (cu, bytes) = WrapWithSinglePersist(MakeContainer(0x03E8, docAtom, envAtom, dggAtom, masterList, badOutline, endDoc), validSlide);
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // ReadSlideVisibility variants
        byte[][] invalidSlides =
        [
            MakeValidSlide(slideAtomVer: 1),
            MakeValidSlide(slideAtomLen: 20),
            MakeValidSlide(duplicateInfo: true),
            MakeValidSlide(includeSecondDrawing: true),
            MakeValidSlide(colorsBeforeDrawing: true),
            MakeValidSlide(duplicateColors: true),
            MakeValidSlide(colorsVer: 0x000F),
            MakeValidSlide(colorsLen: 16),
        ];
        foreach (byte[] badSlide in invalidSlides)
        {
            var (cu, bytes) = WrapWithSinglePersist(docOk, badSlide);
            Assert.Equal(LegacyPptRevisionStatus.Invalid, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }

        // Missing SlideShowSlideInfoAtom -> Unsupported
        {
            var (cu, bytes) = WrapWithSinglePersist(docOk, MakeValidSlide(skipInfo: true));
            Assert.Equal(LegacyPptRevisionStatus.Unsupported, LegacyPptCurrentRevisionProof.ReadCurrentSlides(cu, bytes, out _));
        }
    }

    [Fact]
    public void LegacyPptDirectTextboxProof_covers_missing_drawing_bad_anchor_and_options()
    {
        // Bad CurrentUser -> non-Proven pass-through
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox([], [], 0x100, out _));

        // Slide missing or hidden -> Unsupported
        var fxMissing = LegacyPptDirectTextboxProofTests.MakeFixture();
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fxMissing.Current, fxMissing.Document, 0x999, out _));

        // Corrupt ArtClientAnchor / ArtPrimaryOptions / ArtDrawingData inside Document
        byte[] d = (byte[])fxMissing.Document.Clone();
        // Flip ArtPrimaryOptions instance (0x0013 -> 0x0003) at its header if found
        int optIdx = FindType(d, 0xF00B);
        Assert.True(optIdx >= 0);
        byte[] badOpt = (byte[])d.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badOpt.AsSpan(optIdx), 0x0003);
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fxMissing.Current, badOpt, 0x100, out _));

        // Corrupt ArtClientAnchor version (0 -> 1) -> Invalid
        int anchorIdx = FindType(d, 0xF010);
        Assert.True(anchorIdx >= 0);
        byte[] badAnchor = (byte[])d.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badAnchor.AsSpan(anchorIdx), 1);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fxMissing.Current, badAnchor, 0x100, out _));

        // Corrupt ArtDrawingData (0xF008) spidCur != shapeId -> Invalid
        int dataIdx = FindType(d, 0xF008);
        Assert.True(dataIdx >= 0);
        byte[] badData = (byte[])d.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badData.AsSpan(dataIdx + 12), 99999);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fxMissing.Current, badData, 0x100, out _));

        // Corrupt ArtDrawing (0xF002) version -> Invalid
        int dgIdx = FindType(d, 0xF002);
        Assert.True(dgIdx >= 0);
        byte[] badDg = (byte[])d.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badDg.AsSpan(dgIdx), 0);
        Assert.Equal(LegacyPptRevisionStatus.Invalid,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fxMissing.Current, badDg, 0x100, out _));
    }

    private static int FindType(byte[] buf, ushort type)
    {
        for (int i = 0; i <= buf.Length - 8; i++)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i + 2, 2)) == type)
                return i;
        }
        return -1;
    }

    [Fact]
    public void LegacyPptStoredZipMemberProof_covers_short_nonseek_host_and_filename_rejections()
    {
        // Too-short span -> Invalid
        Assert.Equal(LegacyPptStoredZipStatus.Invalid,
            LegacyPptStoredZipMemberProof.Read(new byte[10], out _));

        // Non-seekable stream -> null from ReadRootMemberHeaders
        using var nonSeek = new NonSeekableStream();
        Assert.Null(LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(nonSeek, 128, CancellationToken.None));

        // Valid minimal stored ZIP with host=3 (Unix) and host=0 (DOS) and invalid filenames
        byte[] payload = [1, 2, 3, 4];
        byte[] host3 = BuildSingleEntryZip("deck.ppt", payload, creatorHost: 3, externalAttr: 0x81A40000U);
        Assert.Equal(LegacyPptStoredZipStatus.Proven,
            LegacyPptStoredZipMemberProof.Read(host3, out var p3));
        Assert.Equal("deck.ppt", p3.Name);

        byte[] host5 = BuildSingleEntryZip("deck.ppt", payload, creatorHost: 5, externalAttr: 0);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported,
            LegacyPptStoredZipMemberProof.Read(host5, out _));

        // Bad central signature
        byte[] badSig = (byte[])host3.Clone();
        int centralOff = BinaryPrimitives.ReadInt32LittleEndian(badSig.AsSpan(badSig.Length - 22 + 16));
        badSig[centralOff] = 0xFF;
        Assert.Equal(LegacyPptStoredZipStatus.Invalid,
            LegacyPptStoredZipMemberProof.Read(badSig, out _));

        // Bad central offset in EOCD
        byte[] badOff = (byte[])host3.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badOff.AsSpan(badOff.Length - 22 + 16), 4);
        Assert.Equal(LegacyPptStoredZipStatus.Invalid,
            LegacyPptStoredZipMemberProof.Read(badOff, out _));

        // Filename rejections: trailing space/dot, double dot, non-alnum lead, non-NFC UTF-8
        foreach (string badName in new[] { "a .ppt", "a..ppt", "a..b.ppt", "_a.ppt", "x.txt" })
        {
            byte[] z = BuildSingleEntryZip(badName, payload, creatorHost: 0, externalAttr: 0x20);
            Assert.Equal(LegacyPptStoredZipStatus.Unsupported,
                LegacyPptStoredZipMemberProof.Read(z, out _));
        }

        // Non-NFC UTF-8 name (decomposed e + combining acute U+0301) with UTF-8 flag
        string decomposed = "de\u0301ck.ppt";
        byte[] nonNfcZip = BuildSingleEntryZip(decomposed, payload, creatorHost: 0, externalAttr: 0x20, utf8Flag: true);
        Assert.Equal(LegacyPptStoredZipStatus.Unsupported,
            LegacyPptStoredZipMemberProof.Read(nonNfcZip, out _));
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

    private static byte[] BuildSingleEntryZip(string name, byte[] payload, int creatorHost, uint externalAttr, bool utf8Flag = false)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        ushort flags = utf8Flag ? (ushort)0x0800 : (ushort)0;
        uint crc = ComputeCrc32(payload);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        // Local file header (30 + name)
        w.Write(0x04034B50U);
        w.Write((ushort)10);
        w.Write(flags);
        w.Write((ushort)0); // stored
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write(crc);
        w.Write((uint)payload.Length);
        w.Write((uint)payload.Length);
        w.Write((ushort)nameBytes.Length);
        w.Write((ushort)0);
        w.Write(nameBytes);
        w.Write(payload);

        uint centralOff = (uint)ms.Position;
        // Central file header (46 + name)
        w.Write(0x02014B50U);
        w.Write((ushort)((creatorHost << 8) | 20));
        w.Write((ushort)10);
        w.Write(flags);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write(crc);
        w.Write((uint)payload.Length);
        w.Write((uint)payload.Length);
        w.Write((ushort)nameBytes.Length);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write(externalAttr);
        w.Write(0U);
        w.Write(nameBytes);

        uint centralSize = (uint)ms.Position - centralOff;
        // EOCD (22)
        w.Write(0x06054B50U);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)1);
        w.Write((ushort)1);
        w.Write(centralSize);
        w.Write(centralOff);
        w.Write((ushort)0);
        return ms.ToArray();
    }

    private sealed class NonSeekableStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
