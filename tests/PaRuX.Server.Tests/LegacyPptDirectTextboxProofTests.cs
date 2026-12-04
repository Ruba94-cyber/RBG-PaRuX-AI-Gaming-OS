using System.Buffers.Binary;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptDirectTextboxProofTests
{
    [Fact]
    public void Owns_only_the_exact_direct_textbox_record_on_the_current_explicitly_visible_slide()
    {
        var fixture = MakeFixture();
        Assert.Equal(LegacyPptRevisionStatus.Proven,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fixture.Current, fixture.Document, 0x100, out var proof));
        Assert.Equal(0x100U, proof.SlideId);
        Assert.Equal(0x401U, proof.ShapeId);
        Assert.Equal(fixture.ShapeOffset, proof.ShapeOffset);
        Assert.Equal(fixture.TextboxOffset, proof.TextboxRecordOffset);
        Assert.Equal(24, proof.TextboxRecordLength);

        // Same complete metadata at an ordinary different slide ID does not imply membership.
        Assert.Equal(LegacyPptRevisionStatus.Unsupported,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fixture.Current, fixture.Document, 0x101, out var unlisted));
        Assert.Equal(default, unlisted);
    }

    [Theory]
    [InlineData("hidden-slide", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("unlisted", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("grouped", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("deleted", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("hidden-shape", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("unknown-visibility", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("other-shape-type", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("master-inheritance", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("document-defaults", (int)LegacyPptRevisionStatus.Unsupported)]
    [InlineData("secondary-options", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("ambiguous-shape-identity", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("two-textboxes", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("missing-textbox", (int)LegacyPptRevisionStatus.Invalid)]
    [InlineData("oversized-textbox", (int)LegacyPptRevisionStatus.LimitReached)]
    public void Unsupported_or_ambiguous_shape_metadata_never_supplies_a_textbox_range(string variation, int status)
    {
        var fixture = MakeFixture(variation);
        Assert.Equal((LegacyPptRevisionStatus)status,
            LegacyPptCurrentRevisionProof.ReadDirectTextbox(fixture.Current, fixture.Document, 0x100, out var proof));
        Assert.Equal(default, proof);
    }

    [Fact]
    public void Owner_cancellation_does_not_supply_an_ownership_record()
    {
        var fixture = MakeFixture();
        Assert.Throws<OperationCanceledException>(() => LegacyPptCurrentRevisionProof.ReadDirectTextbox(
            fixture.Current, fixture.Document, 0x100, out _, new CancellationToken(canceled: true)));
    }

    // Only structural headers, IDs, flags and opaque inert padding bytes.
    // These are not CFB files or presentations and no Office/parser opens them.
    internal static (byte[] Current, byte[] Document, int ShapeOffset, int TextboxOffset) MakeFixture(
        string? variation = null, byte[]? textboxPayload = null, int drawingId = 1,
        (string? Variation, byte[] Payload)[]? extraSlides = null,
        (int HeaderCount, byte[] Records)[]? savedOutlines = null)
    {
        uint patriarchId = (uint)drawingId * 0x400U;
        uint shapeId = variation == "ambiguous-shape-identity" ? patriarchId : patriarchId + 1U;
        uint shapeFlags = 0xA00U | (variation switch { "deleted" => 8U, "master-inheritance" => 0x20U, _ => 0U });
        uint groupOptions = variation switch { "hidden-shape" => 0x01A20002U, "unknown-visibility" => 0U, _ => 0x01A20000U };
        byte[] box = Record(0xF00D, 0xF, w => w.Write(textboxPayload ?? new byte[variation == "oversized-textbox" ? 65537 : 16]));
        byte[] target = Record(0xF004, 0xF, w =>
        {
            w.Write(Fsp(shapeId, shapeFlags, variation == "other-shape-type" ? (ushort)0x12 : (ushort)0xCA2));
            if (variation == "unknown-visibility") w.Write(Record(0xF00B, 3, _ => { }));
            else w.Write(GroupOptions(groupOptions));
            w.Write(Record(0xF010, 0, data => data.Write(new byte[8])));
            if (variation != "missing-textbox") w.Write(box);
            if (variation == "two-textboxes") w.Write(box);
            if (variation == "secondary-options") w.Write(Record(0xF121, 3, _ => { }));
        });
        byte[] emptyPatriarch = Record(0xF004, 0xF, w =>
        {
            w.Write(Record(0xF009, 1, data => data.Write(new byte[16])));
            w.Write(Fsp(patriarchId, 5, 2));
        });
        byte[] group = Record(0xF003, 0xF, w =>
        {
            w.Write(emptyPatriarch);
            if (variation == "grouped") w.Write(target);
        });
        byte[] fdg = Record(0xF008, (ushort)(drawingId << 4), w => { w.Write(2U); w.Write(shapeId); });
        byte[] drawing = Record(0x040C, 0xF, w => w.Write(Record(0xF002, 0xF, dg =>
        {
            dg.Write(fdg); dg.Write(group);
            if (variation != "grouped") dg.Write(target);
        })));
        byte[] slideAtom = Record(0x03EF, 2, w => w.Write(new byte[24]));
        byte[] transition = Record(0x03F9, 0, w =>
        {
            w.Write(new byte[10]); w.Write((ushort)(variation == "hidden-slide" ? 4 : 0)); w.Write(0U);
        });
        byte[] slide = Record(0x03EE, 0xF, w =>
        {
            w.Write(slideAtom); w.Write(transition); w.Write(drawing);
            w.Write(Record(0x07F0, 0x10, c => c.Write(new byte[32])));
        });

        using var root = new MemoryStream();
        using var writer = new BinaryWriter(root);
        int slideOffset = Emit(writer, slide);
        var additionalOffsets = new List<int>();
        foreach (var extra in extraSlides ?? [])
        {
            var authored = MakeFixture(extra.Variation, extra.Payload, additionalOffsets.Count + 2).Document;
            int recordLength = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(authored.AsSpan(4, 4));
            additionalOffsets.Add(Emit(writer, authored[..recordLength]));
        }
        uint highestPersist = (uint)additionalOffsets.Count + 3U;
        int master = Emit(writer, Record(0x03F8, 0xF, _ => {}));
        int doc = Emit(writer, Record(0x03E8, 0xF, w =>
        {
            w.Write(Record(0x03E9, 1, data => data.Write(new byte[40])));
            w.Write(Record(0x03F2, 0xF, _ => {}));
            w.Write(Record(0x040B, 0xF, data => data.Write(Record(0xF000, 0xF, dgg =>
            {
                dgg.Write(Record(0xF006, 0, body =>
                {
                    uint drawings = (uint)additionalOffsets.Count + 1U;
                    body.Write(drawings * 0x400U + 2U);
                    body.Write(drawings + 1U); body.Write(2U * drawings); body.Write(drawings);
                    for (uint id = 1; id <= drawings; id++) { body.Write(id); body.Write(2U); }
                }));
                if (variation == "document-defaults") dgg.Write(GroupOptions(0x00020002U));
            }))));
            w.Write(ReferenceList(1, 3, 0x80000000));
            w.Write(Record(0x0FF0, 0x0F, list =>
            {
                WriteListedSlide(2, variation == "unlisted" ? 0x101U : 0x100U, 0);
                for (uint i = 0; i < additionalOffsets.Count; i++)
                    WriteListedSlide(4U + i, 0x101U + i, (int)i + 1);

                void WriteListedSlide(uint persist, uint id, int ordinalIndex)
                {
                    var outline = savedOutlines?[ordinalIndex];
                    list.Write(Reference(persist, id, outline?.HeaderCount ?? 0));
                    if (outline is { } saved) list.Write(saved.Records);
                }
            }));
            w.Write(Record(0x03EA, 0, _ => {}));
        }));
        int directory = Emit(writer, Record(0x1772, 0, w =>
        {
            w.Write((highestPersist << 20) | 1U); w.Write((uint)doc); w.Write((uint)slideOffset); w.Write((uint)master);
            foreach (int offset in additionalOffsets) w.Write((uint)offset);
        }));
        int edit = Emit(writer, Record(0x0FF5, 0, w =>
        {
            w.Write(0U); w.Write(0x03000000U); w.Write(0U); w.Write((uint)directory);
            w.Write(1U); w.Write(highestPersist); w.Write(0U);
        }));
        byte[] current = Record(0x0FF6, 0, w =>
        {
            w.Write(20U); w.Write(0xE391C05FU); w.Write((uint)edit); w.Write((ushort)0);
            w.Write((ushort)0x03F4); w.Write(3U); w.Write(8U);
        });

        int expectedShape = slideOffset + 8 + slideAtom.Length + transition.Length + 16 + fdg.Length + group.Length;
        int expectedTextbox = expectedShape + 8 + 16 + 14 + 16;
        return (current, root.ToArray(), expectedShape, expectedTextbox);
    }

    private static byte[] Fsp(uint shapeId, uint flags, ushort version) =>
        Record(0xF00A, version, w => { w.Write(shapeId); w.Write(flags); });

    private static byte[] GroupOptions(uint flags) =>
        Record(0xF00B, 0x13, w => { w.Write((ushort)0x03BF); w.Write(flags); });

    private static byte[] ReferenceList(int kind, uint persist, uint id) =>
        Record(0x0FF0, (ushort)((kind << 4) | 15), w => w.Write(Reference(persist, id)));

    private static byte[] Reference(uint persist, uint id, int outlineHeaders = 0) => Record(0x03F3, 0, data =>
    { data.Write(persist); data.Write(0U); data.Write((uint)outlineHeaders); data.Write(id); data.Write(0U); });

    private static int Emit(BinaryWriter writer, byte[] record)
    {
        int position = (int)writer.BaseStream.Position;
        writer.Write(record);
        return position;
    }

    private static byte[] Record(ushort type, ushort version, Action<BinaryWriter> payload)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(version);
        writer.Write(type);
        writer.Write(0U);
        payload(writer);
        uint body = (uint)stream.Length - 8;
        stream.Position = 4;
        writer.Write(body);
        return stream.ToArray();
    }
}
