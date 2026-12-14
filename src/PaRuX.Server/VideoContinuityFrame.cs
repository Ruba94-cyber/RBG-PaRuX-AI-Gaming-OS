using System.Buffers.Binary;
using System.Globalization;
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

    // This verifies the actual bounded bytes once, not the decoded pixels. A complete
    // envelope alone is insufficient for a worker-produced continuation attachment.
    private static bool IsVerifiedPngEnvelope(ReadOnlySpan<byte> bytes, CancellationToken ct)
    {
        if (!LocalPngEnvelope.IsComplete(bytes, VideoStartImageUpload.MaximumBytes))
            return false;

        int width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
        byte depth = bytes[24];
        byte color = bytes[25];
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
        return true;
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
