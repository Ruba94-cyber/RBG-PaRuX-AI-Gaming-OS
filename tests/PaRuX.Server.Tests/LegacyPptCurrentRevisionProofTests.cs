using System.Buffers.Binary;
using System.IO;
using System.Threading;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyPptCurrentRevisionProofTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(512)]
    public void Complete_saves_select_the_latest_document_and_keep_inherited_ids(int saveCount)
    {
        var fixture = MakeSaves(saveCount);
        var status = LegacyPptCurrentRevisionProof.Read(fixture.CurrentUser, fixture.Document, out var proof);
        Assert.Equal(LegacyPptRevisionStatus.Proven, status);
        Assert.Equal(fixture.EditOffset, proof.CurrentEditOffset);
        Assert.Equal(fixture.DocumentOffset, proof.DocumentOffset);
        Assert.Equal(56, proof.DocumentLength);
        Assert.Equal(saveCount, proof.RevisionCount);
        Assert.Equal(2, proof.LivePersistIdCount);
    }

    [Fact]
    public void Explicit_common_encryption_marker_is_unsupported_without_reading_password_data()
    {
        var fixture = MakeSaves(1);
        BinaryPrimitives.WriteUInt32LittleEndian(fixture.CurrentUser.AsSpan(12), 0xF3D1C4DF);
        AssertRejected(fixture.CurrentUser, fixture.Document, LegacyPptRevisionStatus.Unsupported);
    }

    [Fact]
    public void Missing_stream_or_incomplete_second_save_cannot_fall_back_to_the_first()
    {
        var fixture = MakeSaves(2);
        AssertRejected([], fixture.Document, LegacyPptRevisionStatus.Invalid);
        AssertRejected(fixture.CurrentUser, [], LegacyPptRevisionStatus.Invalid);
        AssertRejected(fixture.CurrentUser, fixture.Document[..^1], LegacyPptRevisionStatus.Invalid);
        AssertRejected(MakeSaves(1).CurrentUser, fixture.Document, LegacyPptRevisionStatus.Invalid);
    }

    [Fact]
    public void Current_edit_without_its_expected_directory_or_document_does_not_prove_a_revision()
    {
        var fixture = MakeSaves(1);
        byte[] noDirectory = (byte[])fixture.Document.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(noDirectory.AsSpan(fixture.EditOffset + 20), 0);
        AssertRejected(fixture.CurrentUser, noDirectory, LegacyPptRevisionStatus.Invalid);
        byte[] noCurrentDocument = (byte[])fixture.Document.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(noCurrentDocument.AsSpan(fixture.EditOffset + 24), 0);
        AssertRejected(fixture.CurrentUser, noCurrentDocument, LegacyPptRevisionStatus.Invalid);
    }

    [Fact]
    public void Bounds_and_owner_cancellation_do_not_supply_partial_evidence()
    {
        var fixture = MakeSaves(513);
        AssertRejected(fixture.CurrentUser, fixture.Document, LegacyPptRevisionStatus.LimitReached);
        var single = MakeSaves(1);
        AssertRejected(new byte[798], single.Document, LegacyPptRevisionStatus.LimitReached);
        Assert.Throws<OperationCanceledException>(() => LegacyPptCurrentRevisionProof.Read(
            single.CurrentUser, single.Document, out _, new CancellationToken(canceled: true)));
    }

    private static void AssertRejected(byte[] current, byte[] document, LegacyPptRevisionStatus expected)
    {
        Assert.Equal(expected, LegacyPptCurrentRevisionProof.Read(current, document, out var proof));
        Assert.Equal(default, proof);
    }

    // Only the structural atoms examined by this proof are populated. Object payloads are not
    // real presentations, and these byte arrays are never treated as archive/document content.
    private static (byte[] CurrentUser, byte[] Document, int EditOffset, int DocumentOffset) MakeSaves(int count)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        int edit = 0, doc = 0, prior = 0;
        for (int i = 0; i < count; i++)
        {
            doc = (int)stream.Position;
            Header(writer, 0x03E8, 48, 0x000F); // DocumentContainer header; body never examined.
            Header(writer, 0x03E9, 40, 0x0001);
            writer.Write(new byte[40]);
            int inherited = 0;
            if (i == 0)
            {
                inherited = (int)stream.Position;
                Header(writer, 0x03EE, 32, 0x000F); // Opaque slide object, inherited by later saves.
                Header(writer, 0x03EF, 24, 0x0002);
                writer.Write(new byte[24]);
            }

            int directory = (int)stream.Position;
            Header(writer, 0x1772, i == 0 ? 12U : 8U);
            writer.Write((i == 0 ? 2U : 1U) << 20 | 1U);
            writer.Write((uint)doc);
            if (i == 0) writer.Write((uint)inherited);

            edit = (int)stream.Position;
            Header(writer, 0x0FF5, 28);
            writer.Write(0U); // last viewed slide (not inspected)
            writer.Write(0x03000000U); // major=3, minor=0, build=0
            writer.Write((uint)prior);
            writer.Write((uint)directory);
            writer.Write(1U); // document persist identity stays stable across saves
            writer.Write(2U); // highest used persist identity
            writer.Write(0U); // default view/unused
            prior = edit;
        }

        using var currentStream = new MemoryStream();
        using (var current = new BinaryWriter(currentStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            Header(current, 0x0FF6, 24);
            current.Write(20U);
            current.Write(0xE391C05FU);
            current.Write((uint)edit);
            current.Write((ushort)0); // No username bytes in fixture.
            current.Write((ushort)0x03F4);
            current.Write(3U);
            current.Write(8U);
        }
        return (currentStream.ToArray(), stream.ToArray(), edit, doc);
    }

    private static void Header(BinaryWriter target, ushort type, uint length, ushort versionAndInstance = 0)
    {
        target.Write(versionAndInstance);
        target.Write(type);
        target.Write(length);
    }
}
