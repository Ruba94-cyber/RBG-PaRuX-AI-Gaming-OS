using System.Buffers.Binary;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerProtocolTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RoundTripReadsOnlyAfterTerminalAndEof(int value)
    {
        var status = (ArchiveWorkerStatus)value;
        ArchiveWorkerText[] records = status == ArchiveWorkerStatus.Failed
            ? [] : [new(new ArchiveWorkerMemberPath("cartèlla/outer.zip", "docs/file.txt"), "Uno.\nDue 😀")];
        using var wire = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(wire, new(status, records), default);

        using var fragmented = new OneByteStream(wire.ToArray());
        var result = await ArchiveWorkerProtocol.ReadAsync(fragmented, default);
        Assert.True(fragmented.ObservedEof);
        Assert.Equal(status, result.Status);
        Assert.Equal(records, result.Records.ToArray());
    }

    [Fact]
    public async Task Same_rendered_label_keeps_literal_bang_and_nested_identity_distinct()
    {
        var literal = new ArchiveWorkerText("outer.zip!docs/note.txt", "One benign note");
        var nested = new ArchiveWorkerText(new ArchiveWorkerMemberPath("outer.zip", "docs/note.txt"), "One benign note");
        Assert.NotEqual(literal.MemberPath, nested.MemberPath);

        using var wire = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(wire, new(ArchiveWorkerStatus.Complete, [literal, nested]), default);
        Assert.Equal((byte)2, wire.ToArray()[4]);
        wire.Position = 0;
        ArchiveWorkerOutput output = await ArchiveWorkerProtocol.ReadAsync(wire, default);
        Assert.Equal(literal, output.Records[0]);
        Assert.Equal(nested, output.Records[1]);
        Assert.Null(output.Records[0].MemberPath.NestedMember);
        Assert.Equal("docs/note.txt", output.Records[1].MemberPath.NestedMember);
    }

    [Fact]
    public async Task V1_output_without_typed_identity_is_not_accepted()
    {
        await RefusedAsync([.. "PRXA\x01"u8, .. Terminal((byte)ArchiveWorkerStatus.Complete)]);
    }

    [Fact]
    public async Task Aggregate_UTF8_member_budget_preserves_exact_boundary_and_rejects_one_extra()
    {
        var exact = new ArchiveWorkerMemberPath(new string('é', 512), new string('b', 1023));
        var tooLong = exact with { NestedMember = exact.NestedMember + "b" };
        using var wire = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(wire, new(ArchiveWorkerStatus.Complete, [new(exact, "Note")]), default);
        wire.Position = 0;
        Assert.Equal(exact, Assert.Single((await ArchiveWorkerProtocol.ReadAsync(wire, default)).Records).MemberPath);

        using var refusedWrite = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerProtocol.WriteAsync(refusedWrite,
            new(ArchiveWorkerStatus.Complete, [new(tooLong, "Note")]), default));
        Assert.Equal(0, refusedWrite.Length);
        await RefusedAsync(Join(Frame(Text(tooLong.Member, "Note", tooLong.NestedMember)), Terminal(1)));
    }

    [Fact]
    public async Task Incomplete_or_out_of_range_typed_fields_do_not_return_records()
    {
        byte[] text = Text("outer.zip", "Note", "docs/note.txt");
        byte[] noMembers = text.ToArray();
        noMembers[1] = 0;
        byte[] threeMembers = text.ToArray();
        threeMembers[1] = 3;
        await RefusedAsync(Join(Frame(noMembers), Terminal(1)));
        await RefusedAsync(Join(Frame(threeMembers), Terminal(1)));
        await RefusedAsync(Join(Frame(Text("outer.zip", "Note", string.Empty)), Terminal(1)));
        await RefusedAsync(Join(Frame(Text("outer.zip", string.Empty, "docs/note.txt")), Terminal(1)));
        await RefusedAsync(Join(Frame([.. text, 0]), Terminal(1)));
    }

    [Fact]
    public async Task ReaderRejectsEveryIncompletePrefixAndTrailingData()
    {
        using var wire = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(wire,
            new(ArchiveWorkerStatus.Complete, [new("notes.txt", "A benign note")]), default);
        byte[] bytes = wire.ToArray();
        for (int end = 0; end < bytes.Length; end++)
            await RefusedAsync(bytes[..end]);

        await RefusedAsync([.. bytes, 0]);
        await RefusedAsync([.. bytes, .. bytes[^6..]]);
        await RefusedAsync(bytes[5..]); // No magic/version.
        bytes[4]++;
        await RefusedAsync(bytes);
    }

    [Theory]
    [InlineData("/notes.txt")]
    [InlineData("folder//notes.txt")]
    [InlineData("folder/../notes.txt")]
    [InlineData("folder/./notes.txt")]
    [InlineData("folder\\notes.txt")]
    [InlineData("C:/notes.txt")]
    [InlineData("notes.txt:alternate")]
    [InlineData("notes.txt ")]
    [InlineData("notes.txt.")]
    [InlineData("notes#label.txt")]
    [InlineData("notes\u202e.txt")]
    [InlineData("cafe\u0301.txt")]
    public async Task NonCanonicalPathIsRefusedOnBothSides(string path)
    {
        await RefusedAsync(Join(Frame(Text(path)), Terminal(1)));
        using var wire = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerProtocol.WriteAsync(wire,
            new(ArchiveWorkerStatus.Complete, [new(path, "plain note")]), default));
        Assert.Equal(0, wire.Length);
    }

    [Fact]
    public async Task UnknownStatusAndInvalidUtf8DoNotExposeStagedText()
    {
        byte[] valid = Frame(Text("notes.txt"));
        await RefusedAsync(Join(valid, Terminal(42)));
        await RefusedAsync(Join(valid, Terminal(3))); // Failed is not a partial success.
        await RefusedAsync(Join(valid, Frame([42]), Terminal(1)));
        var badPath = Text("a.txt");
        badPath[6] = 0xff;
        await RefusedAsync(Join(valid, Frame(badPath), Terminal(1)));
        var badText = Text("notes.txt");
        badText[^1] = 0xc3; // Incomplete UTF-8 scalar.
        await RefusedAsync(Join(valid, Frame(badText), Terminal(1)));
        using var wire = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerProtocol.WriteAsync(wire,
            new(ArchiveWorkerStatus.Complete, [new("notes.txt", new string((char)0xd800, 1))]), default));
        Assert.Equal(0, wire.Length);
    }

    [Fact]
    public async Task ReaderAndWriterEnforceFrameRecordAndTotalBudgets()
    {
        await RefusedAsync(Join(Int32Bytes(-1)));
        await RefusedAsync(Join(Int32Bytes(ArchiveWorkerProtocol.MaxFrameBytes + 1)));
        await RefusedAsync(Join(Int32Bytes(0)));
        byte[] small = Frame(Text("p", "a"));
        byte[] maxFrame = Frame(Text("p", new string('a', ArchiveWorkerProtocol.MaxFrameBytes - 11)));
        foreach (var (frame, count, text) in new[]
        {
            (small, ArchiveWorkerProtocol.MaxRecords + 1, "a"),
            (maxFrame, (ArchiveWorkerProtocol.MaxTotalBytes / maxFrame.Length) + 1,
                new string('a', ArchiveWorkerProtocol.MaxFrameBytes - 11)),
        })
        {
            await RefusedAsync(Join([.. Enumerable.Repeat(frame, count), Terminal(1)]));
            using var wire = new MemoryStream();
            await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerProtocol.WriteAsync(wire,
                new(ArchiveWorkerStatus.Complete, Enumerable.Repeat(new ArchiveWorkerText("p", text), count).ToArray()), default));
            Assert.Equal(0, wire.Length);
        }
    }

    [Fact]
    public async Task CancellationAtEofCheckDoesNotPublishRecords()
    {
        using var cts = new CancellationTokenSource();
        using var wire = new OneByteStream(Join(Frame(Text("notes.txt")), Terminal(1)), cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveWorkerProtocol.ReadAsync(wire, cts.Token));
        Assert.True(wire.ObservedEof);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveWorkerProtocol.WriteAsync(output,
            new(ArchiveWorkerStatus.Truncated, []), cts.Token));
        Assert.Equal(0, output.Length);
    }

    private static async Task RefusedAsync(byte[] bytes)
    {
        using var wire = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerProtocol.ReadAsync(wire, default));
    }

    private static byte[] Join(params byte[][] frames) =>
        [.. "PRXA\x02"u8, .. frames.SelectMany(x => x)];

    private static byte[] Text(string path, string value = "plain note", string? nested = null) =>
        nested is null
            ? [1, 1, .. Field(path), .. Field(value)]
            : [1, 2, .. Field(path), .. Field(nested), .. Field(value)];

    private static byte[] Field(string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        return [.. Int32Bytes(utf8.Length), .. utf8];
    }

    private static byte[] Terminal(byte status) => Frame([2, status]);
    private static byte[] Frame(byte[] payload) => [.. Int32Bytes(payload.Length), .. payload];
    private static byte[] Int32Bytes(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private sealed class OneByteStream(byte[] input, CancellationTokenSource? cancelAtEof = null) : MemoryStream(input)
    {
        internal bool ObservedEof { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length)
            {
                ObservedEof = true;
                cancelAtEof?.Cancel();
            }

            return base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        }
    }
}
