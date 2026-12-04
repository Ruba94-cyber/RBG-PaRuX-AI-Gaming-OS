using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptCfbStreamProofTests
{
    private const int Sector = 512, Mini = 64;
    private const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF, Fat = 0xFFFFFFFD;
    private static readonly string Authored = "  Sintesi Caffè 🧪\rseconda riga  " + new string('x', 160);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Owns_exact_disjoint_mini_streams_and_only_then_replays_authored_proof(bool reverse)
    {
        var fixture = MakeCfb(reverse);
        Assert.True(fixture.Document.Length > Mini);
        Assert.True(fixture.CurrentUser.Length < Mini);
        Assert.True(fixture.RootBytes > Sector);
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCfbStreamProof.Read(fixture.Container, out var streams));
        Assert.Equal(SHA256.HashData(fixture.CurrentUser), SHA256.HashData(streams.CurrentUser.Span));
        Assert.Equal(SHA256.HashData(fixture.Document), SHA256.HashData(streams.PowerPointDocument.Span));
        Assert.Equal(fixture.CurrentUser, streams.CurrentUser.ToArray());
        Assert.Equal(fixture.Document, streams.PowerPointDocument.ToArray());

        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCurrentRevisionProof.ReadCurrentSlides(
            streams.CurrentUser.Span, streams.PowerPointDocument.Span, out var slides));
        var slide = Assert.Single(slides);
        Assert.Equal(0x100U, slide.SlideId);
        Assert.Equal(LegacyPptSlideVisibility.ExplicitlyVisible, slide.Visibility);
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(
            streams.CurrentUser.Span, streams.PowerPointDocument.Span, slide.SlideId, 300, out var text));
        Assert.Equal(Authored, text);

        fixture.Container[fixture.FirstCurrentByte] ^= 0x7F; // the proven copies do not borrow mutable container storage
        Assert.Equal(fixture.CurrentUser, streams.CurrentUser.ToArray());
        Assert.Equal(fixture.Document, streams.PowerPointDocument.ToArray());
    }

    [Theory]
    [InlineData(4095, false)]
    [InlineData(4096, false)]
    [InlineData(4097, true)]
    public void Document_bytes_round_trip_across_the_exact_mini_and_regular_FAT_cutoff(int length, bool reverse)
    {
        var input = LegacyPptDirectTextboxProofTests.MakeFixture(textboxPayload: AuthoredTextbox("example"));
        // This case exercises only CFB byte transport. The authored PPT/ZIP test below
        // separately verifies genuine nested structured content.
        byte[] document = Enumerable.Range(0, length).Select(index => (byte)(index % 97)).ToArray();
        var fixture = MakeCfb(reverse, ownedInput: (input.Current, document, input.ShapeOffset, input.TextboxOffset));
        Assert.Equal(Mini + (length < 4096 ? Ceiling(length, Mini) * Mini : 0), fixture.RootBytes);
        Assert.Equal(LegacyPptRevisionStatus.Proven, LegacyPptCfbStreamProof.Read(fixture.Container, out var streams));
        Assert.Equal(input.Current, streams.CurrentUser.ToArray());
        Assert.Equal(document, streams.PowerPointDocument.ToArray());
        Array.Clear(fixture.Container);
        Assert.Equal(input.Current, streams.CurrentUser.ToArray());
        Assert.Equal(document, streams.PowerPointDocument.ToArray());
    }

    [Fact]
    public void Proven_regular_FAT_stream_reaches_the_visible_ZIP_slide_proof()
    {
        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", RegularAuthoredContainer());

        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptStoredZipTextProof.Read(zip, 3, 30, out var aggregate));
        Assert.NotNull(aggregate);
        Assert.Collection(aggregate.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first visible"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last visible"), last));
    }

    [Fact]
    public void A_regular_document_can_use_the_standard_unused_directory_entry()
    {
        byte[] container = RegularAuthoredContainer();
        int unused = 2 * Sector + 384;
        W32(container, unused + 68, Free);
        W32(container, unused + 72, Free);
        W32(container, unused + 76, Free);

        byte[] zip = LegacyPptStoredZipMemberProofTests.WriteZip("training.ppt", container);
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptStoredZipTextProof.Read(zip, 3, 30, out var aggregate));
        Assert.NotNull(aggregate);
        Assert.Collection(aggregate.Slides,
            first => Assert.Equal(new LegacyPptVisibleSlideText(1, 0x100, "first visible"), first),
            last => Assert.Equal(new LegacyPptVisibleSlideText(3, 0x102, "last visible"), last));
    }

    [Theory]
    [InlineData("missing-role", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("duplicate-role", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("wrong-type", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("unrelated-entry", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("partially-unused-entry", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("unused-entry-with-data", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("unbound-role", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("shared-mini-sector", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("mini-chain-not-exact", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("regular-chain-not-exact", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("noncanonical-root-budget", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("outer-budget", (int)LegacyPptRevisionStatus.LimitReached)]
    public void Unsupported_or_ambiguous_CFB_layout_never_returns_a_partial_pair(string variation, int status)
    {
        var fixture = MakeCfb(reverse: false);
        byte[] cfb = fixture.Container;
        int current = 2 * Sector + 128, doc = 2 * Sector + 256;
        switch (variation)
        {
            case "missing-role": WriteName(cfb, doc, "Other Document"); break;
            case "duplicate-role": WriteName(cfb, doc, "Current User"); break;
            case "wrong-type": cfb[doc + 66] = 1; break;
            case "unrelated-entry": WriteName(cfb, 2 * Sector + 384, "Other Stream"); break;
            case "partially-unused-entry":
                W32(cfb, 2 * Sector + 384 + 68, Free);
                break;
            case "unused-entry-with-data":
                W32(cfb, 2 * Sector + 384 + 68, Free);
                W32(cfb, 2 * Sector + 384 + 72, Free);
                W32(cfb, 2 * Sector + 384 + 76, Free);
                cfb[2 * Sector + 384 + 120] = 1;
                break;
            case "unbound-role": W32(cfb, current + 72, Free); break;
            case "shared-mini-sector": W32(cfb, doc + 116, 0); break;
            case "mini-chain-not-exact": W32(cfb, 3 * Sector, Free); break;
            case "regular-chain-not-exact": W32(cfb, Sector + 3 * 4, Free); break;
            case "noncanonical-root-budget":
                W64(cfb, 2 * Sector + 120, (ulong)(fixture.RootBytes + Mini));
                break;
            case "outer-budget": cfb = new byte[LegacyPptCfbStreamProof.MaximumCompoundBytes + Sector]; break;
            default: throw new ArgumentOutOfRangeException(nameof(variation));
        }
        Assert.Equal((LegacyPptRevisionStatus)status, LegacyPptCfbStreamProof.Read(cfb, out var streams));
        Assert.True(streams.CurrentUser.IsEmpty);
        Assert.True(streams.PowerPointDocument.IsEmpty);
    }

    [Fact]
    public void Cancellation_cannot_publish_either_stream()
    {
        var fixture = MakeCfb(reverse: false);
        LegacyPptCfbStreams streams = new(new byte[1], new byte[1]);
        Assert.Throws<OperationCanceledException>(() => LegacyPptCfbStreamProof.Read(fixture.Container, out streams,
            new CancellationToken(canceled: true)));
        Assert.True(streams.CurrentUser.IsEmpty);
        Assert.True(streams.PowerPointDocument.IsEmpty);
    }

    private sealed record Fixture(byte[] Container, byte[] CurrentUser, byte[] Document, int RootBytes, int FirstCurrentByte);

    // Genuinely laid out CFB v3 sectors in memory. Inert authored records only; no file/COM/native opener.
    internal static (byte[] Container, string Text) AuthoredContainer(bool hidden = false) =>
        (MakeCfb(reverse: false, hidden: hidden).Container, Authored);

    internal static byte[] MixedAuthoredContainer(bool unsupportedLast = false, string firstText = "first") =>
        MakeCfb(reverse: false, ownedInput: LegacyPptDirectTextboxProofTests.MakeFixture(
            textboxPayload: AuthoredTextbox(firstText),
            extraSlides: [("hidden-slide", AuthoredTextbox("withhold")),
                (unsupportedLast ? "other-shape-type" : null, AuthoredTextbox("last"))])).Container;

    internal static byte[] MixedAuthoredContainerWithSavedOutline(bool incompleteLastOutline = false)
    {
        static byte[] SavedOutline(ushort contentType, byte[] text)
            => Atom(0x0F9F, [0, 0, 0, 0]).Concat(Atom(contentType, text)).ToArray();

        // Text in the document's outline view is separate from text authored in the slide shape.
        // Old writers can save either Unicode or legacy single-byte outline text.
        var input = LegacyPptDirectTextboxProofTests.MakeFixture(
            textboxPayload: AuthoredTextbox("first"),
            extraSlides: [("hidden-slide", AuthoredTextbox("hidden title")), (null, AuthoredTextbox("last"))],
            savedOutlines:
            [
                (1, SavedOutline(0x0FA0, Encoding.Unicode.GetBytes("Older title from outline"))),
                (1, SavedOutline(0x0FA8, "Hidden outline title"u8.ToArray())),
                (incompleteLastOutline ? 2 : 1,
                    SavedOutline(0x0FA8, "Unpublished outline notes for slide three"u8.ToArray()))
            ]);
        return MakeCfb(reverse: false, ownedInput: input).Container;
    }

    internal static byte[] RegularAuthoredContainer()
    {
        var input = LegacyPptDirectTextboxProofTests.MakeFixture(
            textboxPayload: AuthoredTextbox("first visible"),
            extraSlides: [("hidden-slide", AuthoredTextbox("not shown " + new string('x', 2200))),
                (null, AuthoredTextbox("last visible"))]);
        Assert.True(input.Document.Length >= 4096);
        return MakeCfb(reverse: true, ownedInput: input).Container;
    }

    private static byte[] AuthoredTextbox(string text) => Atom(0x0F9F, [4, 0, 0, 0])
        .Concat(Atom(0x0FA0, Encoding.Unicode.GetBytes(text))).ToArray();

    private static Fixture MakeCfb(bool reverse, bool hidden = false,
        (byte[] Current, byte[] Document, int ShapeOffset, int TextboxOffset)? ownedInput = null)
    {
        var input = ownedInput ?? LegacyPptDirectTextboxProofTests.MakeFixture(
            hidden ? "hidden-slide" : null, textboxPayload: AuthoredTextbox(Authored));
        bool documentUsesFat = input.Document.Length >= 4096;
        int currentCount = Ceiling(input.Current.Length, Mini);
        int documentCount = documentUsesFat ? 0 : Ceiling(input.Document.Length, Mini);
        int rootBytes = (currentCount + documentCount) * Mini, regularCount = Ceiling(rootBytes, Sector);
        uint[] rootMap = Enumerable.Range(3, regularCount).Select(n => (uint)n).ToArray();
        if (reverse) Array.Reverse(rootMap);
        uint currentFirst = reverse ? (uint)documentCount : 0U;
        uint[] documentFatMap = Enumerable.Range(3 + regularCount,
            documentUsesFat ? Ceiling(input.Document.Length, Sector) : 0).Select(n => (uint)n).ToArray();
        if (reverse) Array.Reverse(documentFatMap);
        uint documentFirst = documentUsesFat ? documentFatMap[0] : reverse ? 0U : (uint)currentCount;

        byte[] cfb = new byte[(4 + regularCount + documentFatMap.Length) * Sector];
        byte[] signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
        signature.CopyTo(cfb, 0);
        W16(cfb, 24, 0x003E); W16(cfb, 26, 3); W16(cfb, 28, 0xFFFE);
        W16(cfb, 30, 9); W16(cfb, 32, 6);
        W32(cfb, 44, 1); W32(cfb, 48, 1); W32(cfb, 56, 4096);
        W32(cfb, 60, 2); W32(cfb, 64, 1); W32(cfb, 68, End);
        for (int i = 80; i < Sector; i += 4) W32(cfb, i, Free);

        cfb.AsSpan(Sector, Sector).Fill(0xFF);
        W32(cfb, Sector, Fat);
        W32(cfb, Sector + 4, End); W32(cfb, Sector + 8, End);
        for (int i = 0; i < rootMap.Length; i++)
            W32(cfb, Sector + (int)rootMap[i] * 4, i == rootMap.Length - 1 ? End : rootMap[i + 1]);

        for (int i = 0; i < documentFatMap.Length; i++)
        {
            uint id = documentFatMap[i];
            W32(cfb, Sector + (int)id * 4, i == documentFatMap.Length - 1 ? End : documentFatMap[i + 1]);
            int offset = i * Sector;
            input.Document.AsSpan(offset, Math.Min(Sector, input.Document.Length - offset))
                .CopyTo(cfb.AsSpan(((int)id + 1) * Sector));
        }

        uint currentSid = reverse ? 2U : 1U, docSid = reverse ? 1U : 2U;
        int directory = 2 * Sector;
        WriteEntry(cfb, directory, "Root Entry", 5, 1, Free, Free, reverse ? docSid : currentSid, rootMap[0], rootBytes);
        WriteEntry(cfb, directory + (int)currentSid * 128, reverse ? "current user" : "Current User",
            2, reverse ? (byte)0 : (byte)1, Free, reverse ? Free : docSid, Free, currentFirst, input.Current.Length);
        WriteEntry(cfb, directory + (int)docSid * 128, reverse ? "POWERPOINT DOCUMENT" : "PowerPoint Document",
            2, reverse ? (byte)1 : (byte)0, reverse ? currentSid : Free, Free, Free, documentFirst, input.Document.Length);

        cfb.AsSpan(3 * Sector, Sector).Fill(0xFF);
        PlaceMiniStream(input.Current, currentFirst, currentCount);
        if (!documentUsesFat) PlaceMiniStream(input.Document, documentFirst, documentCount);
        return new(cfb, input.Current, input.Document, rootBytes, ToPhysical((int)currentFirst * Mini));

        void PlaceMiniStream(byte[] bytes, uint first, int count)
        {
            for (int i = 0; i < count; i++)
            {
                uint id = first + (uint)i;
                W32(cfb, 3 * Sector + (int)id * 4, i == count - 1 ? End : id + 1);
                int start = i * Mini;
                bytes.AsSpan(start, Math.Min(Mini, bytes.Length - start)).CopyTo(cfb.AsSpan(ToPhysical((int)id * Mini)));
            }
        }

        int ToPhysical(int offset) => ((int)rootMap[offset / Sector] + 1) * Sector + offset % Sector;
    }

    private static void WriteEntry(byte[] bytes, int offset, string name, byte type, byte color,
        uint left, uint right, uint child, uint start, int size)
    {
        WriteName(bytes, offset, name);
        bytes[offset + 66] = type; bytes[offset + 67] = color;
        W32(bytes, offset + 68, left); W32(bytes, offset + 72, right); W32(bytes, offset + 76, child);
        W32(bytes, offset + 116, start); W64(bytes, offset + 120, (ulong)size);
    }

    private static void WriteName(byte[] bytes, int offset, string name)
    {
        bytes.AsSpan(offset, 64).Clear();
        int len = Encoding.Unicode.GetBytes(name, bytes.AsSpan(offset));
        W16(bytes, offset + 64, (ushort)(len + 2));
    }

    private static byte[] Atom(ushort type, byte[] payload)
    {
        byte[] result = new byte[8 + payload.Length];
        W16(result, 2, type); W32(result, 4, (uint)payload.Length);
        payload.CopyTo(result, 8);
        return result;
    }

    private static int Ceiling(int size, int unit) => (size + unit - 1) / unit;
    private static void W16(byte[] value, int offset, ushort data) => BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(offset), data);
    private static void W32(byte[] value, int offset, uint data) => BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(offset), data);
    private static void W64(byte[] value, int offset, ulong data) => BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(offset), data);
}
