using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerRequestTests
{
    private static byte[] Fixture => "Ordinary opaque notes for the request transport fixture."u8.ToArray();

    [Fact]
    public async Task Round_trip_preserves_exact_bytes_through_short_reads_and_verifies_known_layout()
    {
        byte[] body = Fixture;
        byte[] wire = await Encode(body);
        Assert.Equal("PRXQ\x01"u8.ToArray(), wire[..5]);
        Assert.Equal(1, wire[5]);
        Assert.Equal((uint)body.Length, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(6)));
        Assert.Equal(SHA256.HashData(body), wire[10..ArchiveWorkerRequest.HeaderBytes]);
        Assert.Equal(body, wire[ArchiveWorkerRequest.HeaderBytes..]);

        using var stream = new ObservedRead(wire, maxPerRead: 3);
        ReadOnlyMemory<byte> decoded = await ArchiveWorkerRequest.ReadAsync(stream, default);
        Assert.Equal(body, decoded.ToArray());
        Assert.Equal(wire.Length, stream.BytesRead);
        Assert.Equal(1, stream.EndReads);
    }

    [Fact]
    public async Task A_valid_body_spanning_multiple_blocks_keeps_its_exact_digest_and_bytes()
    {
        byte[] body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Ordinary notes, riga.\n", 8000)));
        Assert.True(body.Length > 2 * 64 * 1024);
        using var stream = new ObservedRead(await Encode(body), maxPerRead: 8096);
        Assert.Equal(body, (await ArchiveWorkerRequest.ReadAsync(stream, default)).ToArray());
    }

    [Fact]
    public async Task Over_limit_length_is_refused_before_any_body_read()
    {
        byte[] wire = await Encode(Fixture);
        BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(6), ArchiveWorkerRequest.MaxCompressedBytes + 1u);
        using var stream = new ObservedRead(wire);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerRequest.ReadAsync(stream, default));
        Assert.Equal(ArchiveWorkerRequest.HeaderBytes, stream.BytesRead);
    }

    [Fact]
    public async Task Incomplete_header_and_incomplete_body_are_rejected()
    {
        byte[] wire = await Encode(Fixture);
        using var header = new MemoryStream(wire[..(ArchiveWorkerRequest.HeaderBytes - 1)], writable: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerRequest.ReadAsync(header, default));
        using var body = new MemoryStream(wire[..^1], writable: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerRequest.ReadAsync(body, default));
    }

    [Fact]
    public async Task An_ordinary_different_body_with_original_digest_is_not_returned()
    {
        byte[] wire = await Encode(Fixture);
        "Revised"u8.CopyTo(wire.AsSpan(ArchiveWorkerRequest.HeaderBytes));
        using var stream = new MemoryStream(wire, writable: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerRequest.ReadAsync(stream, default));
    }

    [Fact]
    public async Task Bytes_after_valid_body_are_refused_without_draining_the_stream()
    {
        byte[] valid = await Encode(Fixture);
        byte[] extra = [.. valid, .. "another ordinary note"u8.ToArray()];
        using var stream = new ObservedRead(extra);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerRequest.ReadAsync(stream, default));
        Assert.Equal(valid.Length + 1, stream.BytesRead);
        Assert.Equal(0, stream.EndReads);
    }

    [Fact]
    public async Task An_empty_writer_request_emits_nothing()
    {
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveWorkerRequest.WriteAsync(output, ReadOnlyMemory<byte>.Empty, default));
        Assert.Equal(0L, output.Length);
    }

    [Fact]
    public async Task Cancellation_never_publishes_a_body_or_starts_a_pre_cancelled_write()
    {
        using var stop = new CancellationTokenSource();
        using var read = new ObservedRead(await Encode(Fixture), afterRead: count =>
        {
            if (count > ArchiveWorkerRequest.HeaderBytes) stop.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveWorkerRequest.ReadAsync(read, stop.Token));
        Assert.Equal(0, read.EndReads);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveWorkerRequest.WriteAsync(output, Fixture, stop.Token));
        Assert.Equal(0L, output.Length);
    }

    private static async Task<byte[]> Encode(byte[] bytes)
    {
        using var stream = new MemoryStream();
        await ArchiveWorkerRequest.WriteAsync(stream, bytes, default);
        return stream.ToArray();
    }

    private sealed class ObservedRead(byte[] bytes, int maxPerRead = int.MaxValue, Action<int>? afterRead = null)
        : MemoryStream(bytes, writable: false)
    {
        public int BytesRead { get; private set; }
        public int EndReads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int size = Read(buffer.Span[..Math.Min(buffer.Length, maxPerRead)]);
            BytesRead += size;
            if (size == 0) EndReads++;
            afterRead?.Invoke(BytesRead);
            return ValueTask.FromResult(size);
        }
    }
}
