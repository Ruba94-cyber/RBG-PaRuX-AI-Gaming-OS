using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptCurrentSlideProofTests
{
    [Fact]
    public void Uses_only_current_live_list_and_newest_effective_slides_with_explicit_visibility()
    {
        var fixture = MakeFixture();
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadCurrentSlides(fixture.Current, fixture.Document, out var slides));

        Assert.Collection(slides,
            slide => Assert.Equal(new LegacyPptCurrentSlide(0x102, 3, fixture.NewSlide, 112, LegacyPptSlideVisibility.Hidden), slide),
            slide => Assert.Equal(new LegacyPptCurrentSlide(0x101, 2, fixture.Inherited, 112, LegacyPptSlideVisibility.ExplicitlyVisible), slide));
        Assert.DoesNotContain(slides, slide => slide.Offset == fixture.Replaced || slide.PersistId is 4 or 5 or 6);
    }

    [Theory]
    [InlineData("missing-list", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("unknown-visibility", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("reserved-visibility", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("duplicate-visibility", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("duplicate-list", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("same-slide-id", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("same-persist-id", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("missing-persist-id", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("master-listed-as-slide", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("notes-listed-as-slide", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("unknown-member", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("old-current-user", (int)LegacyPptRevisionStatus.Invalid)]
    public void Ambiguous_or_unsupported_structures_yield_no_partial_proof(string variation, int expected)
    {
        var fixture = MakeFixture(variation);
        Assert.Equal((LegacyPptRevisionStatus)expected, LegacyPptCurrentRevisionProof.ReadCurrentSlides(fixture.Current, fixture.Document, out var slides));
        Assert.Empty(slides);
    }

    [Fact]
    public void Cancelled_owner_request_cannot_supply_slide_evidence()
    {
        var fixture = MakeFixture();
        Assert.Throws<OperationCanceledException>(() => LegacyPptCurrentRevisionProof.ReadCurrentSlides(
            fixture.Current, fixture.Document, out _, new CancellationToken(canceled: true)));
    }

    // Only structural headers, IDs, flags and inert zero-filled opaque atom bytes. These are isolated
    // stream representations, not presentations, never used as archive members or passed to decoders.
    private static (byte[] Current, byte[] Document, int Inherited, int Replaced, int NewSlide) MakeFixture(string? variation = null)
    {
        using var root = new MemoryStream();
        using var writer = new BinaryWriter(root);
        int inherited = Emit(writer, Slide(0));
        int obsolete = Emit(writer, Slide(0));
        int removed = Emit(writer, Slide(0));
        int master = Emit(writer, Slide(0)); // A title master can share the Slide container record type.
        int notes = Emit(writer, Record(0x03F0, 0x000F, w => w.Write(new byte[24])));
        int firstDoc = Emit(writer, Document([(2U, 0x101U), (3U, 0x102U), (4U, 0x103U)]));
        int firstDirectory = Emit(writer, DirectoryGroup(1, firstDoc, inherited, obsolete, removed, master, notes));
        int firstEdit = Emit(writer, Edit(0, firstDirectory, 6));

        ushort? transition = variation switch { "unknown-visibility" => null, "reserved-visibility" => (ushort)2, _ => (ushort)4 };
        int newer = Emit(writer, Slide(transition, variation == "duplicate-visibility"));
        (uint Persist, uint SlideId) first = variation switch
        {
            "missing-persist-id" => (7U, 0x102U),
            "master-listed-as-slide" => (5U, 0x102U),
            "notes-listed-as-slide" => (6U, 0x102U),
            _ => (3U, 0x102U)
        };
        (uint Persist, uint SlideId) second = variation switch
        {
            "same-slide-id" => (2U, 0x102U),
            "same-persist-id" => (3U, 0x101U),
            _ => (2U, 0x101U)
        };
        int currentDoc = Emit(writer, Document([first, second], variation));
        int currentDirectory = Emit(writer, Record(0x1772, 0, w =>
        {
            w.Write((1U << 20) | 1U); w.Write((uint)currentDoc);
            w.Write((1U << 20) | 3U); w.Write((uint)newer);
        }));
        int currentEdit = Emit(writer, Edit(firstEdit, currentDirectory, 7));
        byte[] current = Record(0x0FF6, 0, w =>
        {
            w.Write(20U); w.Write(0xE391C05FU);
            w.Write((uint)(variation == "old-current-user" ? firstEdit : currentEdit));
            w.Write((ushort)0); w.Write((ushort)0x03F4); w.Write(3U); w.Write(8U);
        });
        return (current, root.ToArray(), inherited, obsolete, newer);
    }

    private static byte[] Slide(ushort? flags, bool duplicate = false) => Record(0x03EE, 0x000F, w =>
    {
        w.Write(Record(0x03EF, 2, data => data.Write(new byte[24])));
        if (flags is { } bits) w.Write(Transition(bits));
        if (duplicate) w.Write(Transition(0));
        w.Write(Record(0x040C, 0x000F, _ => { })); // Opaque drawing placeholder; no shape is proven.
        w.Write(Record(0x07F0, 0x0010, data => data.Write(new byte[32])));
    });

    private static byte[] Transition(ushort flags) => Record(0x03F9, 0, w =>
    {
        w.Write(new byte[10]); w.Write(flags); w.Write(0U);
    });

    private static byte[] Document((uint Persist, uint SlideId)[] slides, string? variation = null) =>
        Record(0x03E8, 0x000F, w =>
        {
            w.Write(Record(0x03E9, 1, data => data.Write(new byte[40])));
            w.Write(Record(0x03F2, 0x000F, _ => { }));
            w.Write(Record(0x040B, 0x000F, _ => { }));
            w.Write(List(1, [(5U, 0x80000000U)], withOutline: false));
            if (variation != "missing-list") w.Write(List(0, slides, withOutline: true, variation == "unknown-member"));
            if (variation == "duplicate-list") w.Write(List(0, slides, withOutline: false));
            w.Write(List(2, [(6U, 0x106U)], withOutline: false));
            w.Write(Record(0x03EA, 0, _ => { }));
        });

    private static byte[] List(int kind, (uint Persist, uint SlideId)[] slides, bool withOutline, bool unsupported = false) =>
        Record(0x0FF0, (ushort)((kind << 4) | 15), w =>
        {
            foreach (var (persist, id) in slides)
            {
                w.Write(Record(0x03F3, 0, data =>
                {
                    data.Write(persist); data.Write(0U); data.Write(withOutline ? 1U : 0U); data.Write(id); data.Write(0U);
                }));
                if (!withOutline) continue;
                w.Write(Record(0x0F9F, 0, data => data.Write(0U)));
                w.Write(Record(0x0FA8, 0, data => data.Write(new byte[2]))); // skipped payload
                if (unsupported) w.Write(Record(0x0FA1, 0, _ => { })); // unsupported style shape in this proof
            }
        });

    private static byte[] DirectoryGroup(uint first, params int[] recordOffsets) => Record(0x1772, 0, w =>
    {
        w.Write(((uint)recordOffsets.Length << 20) | first);
        foreach (int record in recordOffsets) w.Write((uint)record);
    });

    private static byte[] Edit(int prior, int directory, uint seed) => Record(0x0FF5, 0, w =>
    {
        w.Write(0U); w.Write(0x03000000U); w.Write((uint)prior); w.Write((uint)directory);
        w.Write(1U); w.Write(seed); w.Write(0U);
    });

    private static int Emit(BinaryWriter stream, byte[] record)
    {
        int offset = (int)stream.BaseStream.Position;
        stream.Write(record);
        return offset;
    }

    private static byte[] Record(ushort type, ushort version, Action<BinaryWriter> payload)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(version);
        writer.Write(type);
        writer.Write(0U);
        payload(writer);
        uint bodyLength = (uint)stream.Length - 8;
        stream.Position = 4;
        writer.Write(bodyLength);
        return stream.ToArray();
    }
}
