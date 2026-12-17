using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Admits one private PNG emitted by prior-clip extraction.</summary>
internal static class VideoContinuityFrame
{
    private const int MaximumPlannedFrames = 97; // Largest shipped image-conditioned clip (LTX).
    private const int MaximumDecodedPixels = 16_777_216; // Covers the 3840 × 3840 admitted request ceiling.

    internal static async Task<byte[]> ExtractAsync(string videoPath, string privateWorkspace, int expectedFrames,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> runMediaCommand, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expectedFrames is < 1 or > MaximumPlannedFrames)
            throw InvalidFrameCount();

        string directory = Path.Combine(privateWorkspace, "frames-" + Guid.NewGuid().ToString("N"));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            Directory.CreateDirectory(directory);
            string first = Path.Combine(directory, "frame-1.png");
            string extra = Path.Combine(directory, "frame-2.png");
            string pattern = directory.Replace("%", "%%", StringComparison.Ordinal)
                + Path.DirectorySeparatorChar + "frame-%d.png";
            string select = "select=gte(n\\," + (expectedFrames - 1).ToString(CultureInfo.InvariantCulture) + ")";
            // Start writing at the planned final decoded frame. A second PNG means
            // that frame was not the actual end; no first PNG means the clip was short.
            // Unlike reverse, select does not buffer all preceding decoded frames.
            await runMediaCommand(
                ["-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-n",
                 "-protocol_whitelist", "file", "-f", "mp4", "-enable_drefs", "0",
                 "-threads", "1", "-max_pixels", MaximumDecodedPixels.ToString(CultureInfo.InvariantCulture), "-i", videoPath,
                 "-map", "0:V:0", "-filter_threads", "1", "-vf", select,
                 "-fps_mode", "passthrough", "-frames:v", "2", "-threads:v", "1",
                 "-c:v", "png", "-start_number", "1", pattern], first, budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            budget.Token.ThrowIfCancellationRequested();
            if (!File.Exists(first) || File.Exists(extra) || Directory.Exists(extra))
                throw InvalidFrameCount();
            byte[] frame = await ReadAsync(first, budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return frame;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new InvalidDataException("Reviewing the preceding clip timed out. No next clip was submitted.");
        }
        finally
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static InvalidDataException InvalidFrameCount() =>
        new("The prior clip's decoded frame count did not match the reviewed video plan. No next clip was submitted.");

    internal static async Task<byte[]> ReadAsync(string framePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if ((File.GetAttributes(framePath)
                & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
                throw Invalid();

            byte[] content = await VideoStartImageUpload.ReadPickedFileAsync(framePath, ct).ConfigureAwait(false);
            // The graph request sets input dimensions, not a verified decoder output size.
            // A family can round to native latent dimensions; retain the supplied PNG as-is.
            if (!IsVerifiedPngEnvelope(content, ct))
                throw Invalid();
            ct.ThrowIfCancellationRequested();
            return content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            throw Invalid();
        }
    }

    // Validate the bounded container and its filtered scanline layout without
    // reconstructing pixels, resizing, or invoking the media runtime again.
    private static bool IsVerifiedPngEnvelope(byte[] content, CancellationToken ct)
    {
        ReadOnlySpan<byte> bytes = content;
        if (!LocalPngEnvelope.IsComplete(bytes, VideoStartImageUpload.MaximumBytes))
            return false;

        int width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
        byte depth = bytes[24];
        byte color = bytes[25];
        int channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        bool supportedDepth = color switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => depth is 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            _ => false,
        };
        if ((long)width * height > MaximumDecodedPixels || !supportedDepth
            || bytes[26] != 0 || bytes[27] != 0 || bytes[28] > 1)
            return false;

        var idat = new List<(int Offset, int Length)>();
        int compressedLength = 0;
        bool seenPalette = false, startedData = false, endedData = false;
        for (int offset = 8; offset < bytes.Length;)
        {
            // IsComplete has already bounded each chunk and proved the exact terminal IEND.
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            ReadOnlySpan<byte> chunk = bytes.Slice(offset + 4, length + 4);
            ReadOnlySpan<byte> name = chunk[..4];
            uint stored = BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset + 8 + length)..]);
            if (ComputeCrc(chunk, ct) != stored)
                return false;

            if (name.SequenceEqual("IDAT"u8))
            {
                if (endedData || (color == 3 && !seenPalette)) return false;
                startedData = true;
                if (length > 0)
                {
                    idat.Add((offset + 8, length));
                    compressedLength += length;
                }
            }
            else
            {
                endedData |= startedData;
                if (name.SequenceEqual("PLTE"u8))
                {
                    if (startedData || seenPalette || color is 0 or 4 || length < 3 || length > 768
                        || length % 3 != 0 || (color == 3 && length / 3 > (1 << depth)))
                        return false;
                    seenPalette = true;
                }
                else if (name.SequenceEqual("acTL"u8) || name.SequenceEqual("fcTL"u8) || name.SequenceEqual("fdAT"u8))
                    return false; // The extraction requests one still frame, not an animation.
            }

            offset += length + 12;
        }
        return HasCompleteScanlines(content, idat, compressedLength, width, height,
            channels * depth, bytes[28] == 1, ct);
    }

    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
        (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)
    ];

    private static bool HasCompleteScanlines(byte[] content, List<(int Offset, int Length)> idat, int compressedLength,
        int width, int height, int bitsPerPixel, bool interlaced, CancellationToken ct)
    {
        if (compressedLength < 8) return false;
        Span<byte> trailer = stackalloc byte[4];
        int remaining = trailer.Length;
        for (int i = idat.Count - 1; remaining > 0 && i >= 0; i--)
        {
            var (offset, length) = idat[i];
            int take = Math.Min(remaining, length);
            content.AsSpan(offset + length - take, take).CopyTo(trailer[(remaining - take)..]);
            remaining -= take;
        }
        uint expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(trailer);
        const uint modulus = 65_521;
        ulong a = 1, b = 0;
        var block = new byte[16 * 1024];
        using var compressed = new IdatStream(content, idat, compressedLength, ct);
        using var inflate = new ZLibStream(compressed, CompressionMode.Decompress);
        if (interlaced)
        {
            foreach (var (x, y, dx, dy) in Adam7)
                if (!ReadPass(x, y, dx, dy)) return false;
        }
        else if (!ReadPass(0, 0, 1, 1)) return false;

        ct.ThrowIfCancellationRequested();
        // No excess rows, and verify the stored trailer even when a decoder
        // could otherwise return all pixels before noticing a short stream.
        // Use demand reads (not CopyTo): the inflater must actually ask for
        // the separately withheld final IDAT byte, not merely prefetch it.
        return inflate.ReadByte() == -1 && compressed.BytesRead == compressedLength
            && (uint)((b << 16) | a) == expectedAdler;

        bool ReadPass(int x, int y, int dx, int dy)
        {
            if (x >= width || y >= height) return true; // An empty Adam7 pass has no filter bytes.
            long columns = ((long)width - x + dx - 1) / dx;
            long rows = ((long)height - y + dy - 1) / dy;
            long stride = (columns * bitsPerPixel + 7) / 8 + 1;
            long passBytes = stride * rows;
            long nextFilter = 0;
            for (long consumed = 0; consumed < passBytes;)
            {
                ct.ThrowIfCancellationRequested();
                int count = inflate.Read(block.AsSpan(0, (int)Math.Min(block.Length, passBytes - consumed)));
                if (count == 0) return false;
                long end = consumed + count;
                for (; nextFilter < end; nextFilter += stride)
                    if (block[(int)(nextFilter - consumed)] > 4) return false;
                foreach (byte value in block.AsSpan(0, count))
                {
                    a += value;
                    b += a;
                }
                a %= modulus;
                b %= modulus;
                consumed = end;
            }
            return true;
        }
    }

    // PNG splits one zlib stream across IDAT chunks. Expose their existing
    // bytes in order without a second compressed or expanded image buffer.
    private sealed class IdatStream(byte[] data, List<(int Offset, int Length)> chunks, int length, CancellationToken ct) : Stream
    {
        private int _chunk;
        private int _offset;
        internal int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> destination)
        {
            ct.ThrowIfCancellationRequested();
            int remaining = length - BytesRead;
            // zlib verifies its Adler trailer. If it stops on an earlier
            // trailer, ordinary bulk reads could already include trailing junk
            // and a repeated Adler. Supplying the very last byte separately
            // prevents that read-ahead from witnessing the true end.
            if (remaining > 1) destination = destination[..Math.Min(destination.Length, remaining - 1)];
            int total = 0;
            while (_chunk < chunks.Count && !destination.IsEmpty)
            {
                var (start, chunkLength) = chunks[_chunk];
                int count = Math.Min(destination.Length, chunkLength - _offset);
                data.AsSpan(start + _offset, count).CopyTo(destination);
                destination = destination[count..];
                total += count;
                _offset += count;
                if (_offset == chunkLength) { _chunk++; _offset = 0; }
            }
            BytesRead += total;
            return total;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint ComputeCrc(ReadOnlySpan<byte> bytes, CancellationToken ct)
    {
        uint crc = uint.MaxValue;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 0xffff) == 0) ct.ThrowIfCancellationRequested();
            crc = CrcTable[(byte)(crc ^ bytes[i])] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            uint entry = (uint)i;
            for (int bit = 0; bit < 8; bit++)
                entry = (entry >> 1) ^ ((entry & 1) != 0 ? 0xedb88320u : 0u);
            table[i] = entry;
        }
        return table;
    }

    private static InvalidDataException Invalid() =>
        new("The previous clip did not yield a complete PNG continuation frame within the 25 MiB budget. No next clip was submitted.");
}
