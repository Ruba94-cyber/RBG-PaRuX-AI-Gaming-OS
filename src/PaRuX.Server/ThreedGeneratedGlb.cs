using System.Buffers.Binary;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Checks the bounded GLB envelope of the built-in depth worker's output, not whether the mesh
/// is suitable for printing. The built-in exporter writes one embedded buffer and optional embedded images.</summary>
internal static class ThreedGeneratedGlb
{
    private const int MaximumJsonBytes = 512 * 1024;
    private const int MinimumBytes = 32;
    internal static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const FileAttributes nonLocal = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
            | (FileAttributes)0x40000 | (FileAttributes)0x400000;
        if ((File.GetAttributes(path) & nonLocal) != 0) throw Invalid();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        if (length is < MinimumBytes or > ThreedGenerateResponse.MaximumLocalGlbBytes) throw Invalid();
        byte[] bytes = new byte[(int)length];
        try { await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw Invalid(); }
        if (stream.ReadByte() != -1) throw Invalid();
        ct.ThrowIfCancellationRequested();
        Validate(bytes);
        return bytes;
    }

    private static void Validate(byte[] bytes)
    {
        uint Word(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        if (Word(0) != GlbMeshConverter.GlbMagic || Word(4) != GlbMeshConverter.GlbVersion
            || Word(8) != (uint)bytes.Length || Word(16) != GlbMeshConverter.ChunkTypeJson)
            throw Invalid();
        uint metadataLength = Word(12);
        if (metadataLength is < 4 or > MaximumJsonBytes || (metadataLength & 3) != 0
            || metadataLength > bytes.Length - 28)
            throw Invalid();
        int binHeader = 20 + (int)metadataLength;
        uint binLength = Word(binHeader);
        if (binLength == 0 || (binLength & 3) != 0 || binLength != (uint)(bytes.Length - binHeader - 8)
            || Word(binHeader + 4) != GlbMeshConverter.ChunkTypeBin)
            throw Invalid();

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.AsMemory(20, (int)metadataLength),
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("asset", out var asset) || asset.ValueKind != JsonValueKind.Object
                || !asset.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String
                || version.GetString() != "2.0"
                || !root.TryGetProperty("meshes", out var meshes) || meshes.ValueKind != JsonValueKind.Array
                || meshes.GetArrayLength() == 0
                || !root.TryGetProperty("buffers", out var buffers) || buffers.ValueKind != JsonValueKind.Array
                || buffers.GetArrayLength() != 1 || buffers[0].ValueKind != JsonValueKind.Object
                || buffers[0].TryGetProperty("uri", out _)
                || !buffers[0].TryGetProperty("byteLength", out var size) || size.ValueKind != JsonValueKind.Number
                || !size.TryGetUInt32(out uint declared) || declared == 0 || declared > binLength || binLength - declared > 3)
                throw Invalid();
            if (root.TryGetProperty("images", out var images))
            {
                if (images.ValueKind != JsonValueKind.Array) throw Invalid();
                foreach (JsonElement image in images.EnumerateArray())
                    if (image.ValueKind != JsonValueKind.Object || image.TryGetProperty("uri", out _)
                        || !image.TryGetProperty("bufferView", out var view) || view.ValueKind != JsonValueKind.Number
                        || !view.TryGetInt32(out int index) || index < 0)
                        throw Invalid();
            }
        }
        catch (JsonException) { throw Invalid(); }
    }

    private static InvalidDataException Invalid() =>
        new("The 3D worker did not produce a bounded, self-contained GLB result.");
}
