using System.Buffers.Binary;

namespace PaRuX.Server;

/// <summary>Local PNG envelope and challenge-size validation, not a pixel decode.</summary>
internal static class ManagedDiffusersImageArtifact
{
    internal static async Task<byte[]> ReadBoundedAsync(string path, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await ReadBoundedAsync(stream, maximumBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidDataException("The Diffusers process completed without an output image.");
        }
        catch (EndOfStreamException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidDataException("The Diffusers output ended before its sampled length.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException
            || (ex is IOException && ex is not InvalidDataException))
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidDataException("The Diffusers output image could not be opened or read.");
        }
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanSeek || stream.Position != 0)
            throw new InvalidDataException("The Diffusers output is not a readable, seekable artifact at its start.");
        long length = stream.Length;
        if (length <= 0 || length > maximumBytes || length > Array.MaxLength)
            throw new InvalidDataException("The Diffusers output is empty or exceeds the active artifact budget.");
        ct.ThrowIfCancellationRequested();
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // Never allocate for growth. EOF and length must still agree on the same handle.
        byte[] probe = new byte[1];
        if (await stream.ReadAsync(probe.AsMemory(), ct).ConfigureAwait(false) != 0 || stream.Length != length)
            throw new InvalidDataException("The Diffusers output changed length while being read.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    internal static void RequireMatchingPng(ReadOnlySpan<byte> bytes, int width, int height, long maximumBytes)
    {
        if (width <= 0 || height <= 0 || bytes.Length is < 58 || bytes.Length > maximumBytes
            || bytes[0] != 0x89 || !bytes.Slice(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13
            || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8)
            || BinaryPrimitives.ReadInt32BigEndian(bytes[16..]) != width
            || BinaryPrimitives.ReadInt32BigEndian(bytes[20..]) != height)
            throw Invalid();

        bool imageData = false;
        int offset = 33; // Signature and complete IHDR, including its CRC.
        for (int chunks = 0; chunks < 2048 && offset <= bytes.Length - 12; chunks++)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > bytes.Length - offset - 12) throw Invalid();
            ReadOnlySpan<byte> name = bytes.Slice(offset + 4, 4);
            offset += (int)length + 12;
            if (name.SequenceEqual("IHDR"u8)) throw Invalid();
            if (name.SequenceEqual("IDAT"u8) && length > 0) imageData = true;
            if (name.SequenceEqual("IEND"u8))
            {
                if (imageData && length == 0 && offset == bytes.Length) return;
                throw Invalid();
            }
        }
        throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("The Diffusers output lacks a bounded PNG envelope matching the requested image dimensions.");
}
