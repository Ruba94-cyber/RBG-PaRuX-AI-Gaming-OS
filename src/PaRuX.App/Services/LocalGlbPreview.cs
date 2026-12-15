using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Geometry-only inspection of a bounded, self-contained binary glTF.</summary>
internal static class LocalGlbPreview
{
    internal const int MaximumBytes = ThreedGenerateResponse.MaximumLocalGlbBytes;
    private const int MaximumJsonBytes = 512 * 1024;
    private const int MaximumArrayEntries = 8192;
    private const int MaximumAccessorEntries = 1_500_000;

    internal static PrintableStlViewport Read(byte[] bytes)
    {
        GlbMeshData mesh = ReadMesh(bytes, readPreviewColors: true);
        return PrintableStlViewport.FromGlbMesh(mesh.Positions, mesh.TriangleIndices, mesh.PreviewColorRuns);
    }

    internal static (PrintableStlViewport View, GlbPreviewPart[] Parts) ReadWithParts(byte[] bytes)
    {
        GlbMeshData mesh = ReadMesh(bytes, readPreviewColors: true, inspectParts: true);
        return (PrintableStlViewport.FromGlbMesh(mesh.Positions, mesh.TriangleIndices, mesh.PreviewColorRuns), mesh.PreviewParts);
    }

    internal static Vector3 ModelBoundsMetres(PrintableStlViewport preview)
    {
        // The shared renderer converts glTF's Y-up axes to its Z-up camera.
        // Bounds presented as model X/Y/Z must undo that permutation.
        Vector3 bounds = preview.SizeMm;
        return new(bounds.X, bounds.Z, bounds.Y);
    }

    internal static GlbMeshData ReadMesh(byte[] bytes, bool readPreviewColors = false, bool inspectParts = false)
    {
        if (bytes.Length is < 32 or > MaximumBytes)
            throw Invalid();
        if (Word(0) != GlbMeshConverter.GlbMagic || Word(4) != 2 || Word(8) != (uint)bytes.Length)
            throw Invalid();
        uint metadataLength = Word(12);
        if (metadataLength is < 4 or > MaximumJsonBytes || (metadataLength & 3) != 0
            || metadataLength > bytes.Length - 28 || Word(16) != GlbMeshConverter.ChunkTypeJson)
            throw Invalid();
        int binHeader = 20 + (int)metadataLength;
        uint binLength = Word(binHeader);
        if (binLength == 0 || (binLength & 3) != 0 || binLength != (uint)(bytes.Length - binHeader - 8)
            || Word(binHeader + 4) != GlbMeshConverter.ChunkTypeBin)
            throw Invalid();

        using (JsonDocument doc = ReadMetadata(bytes.AsMemory(20, (int)metadataLength)))
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("asset", out var asset) || asset.ValueKind != JsonValueKind.Object
                || !asset.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String
                || version.GetString() != "2.0"
                || !root.TryGetProperty("buffers", out var buffers) || buffers.ValueKind != JsonValueKind.Array
                || buffers.GetArrayLength() != 1)
                throw Invalid();
            var buffer = buffers[0];
            if (buffer.ValueKind != JsonValueKind.Object || buffer.TryGetProperty("uri", out _)
                || !buffer.TryGetProperty("byteLength", out var length) || length.ValueKind != JsonValueKind.Number
                || !length.TryGetUInt32(out uint declaredBin) || declaredBin > binLength || binLength - declaredBin > 3)
                throw Invalid();

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > MaximumArrayEntries)
                    throw Invalid();
            }
            if (root.TryGetProperty("extensionsRequired", out var required)
                && (required.ValueKind != JsonValueKind.Array || required.GetArrayLength() != 0))
                throw Invalid();
            if (root.TryGetProperty("images", out var images))
            {
                if (images.ValueKind != JsonValueKind.Array) throw Invalid();
                foreach (var image in images.EnumerateArray())
                    if (image.ValueKind != JsonValueKind.Object || image.TryGetProperty("uri", out _)) throw Invalid();
            }
            if (!root.TryGetProperty("accessors", out var accessors) || accessors.ValueKind != JsonValueKind.Array)
                throw Invalid();
            long countSum = 0;
            foreach (var entry in accessors.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || entry.TryGetProperty("sparse", out _)
                    || !entry.TryGetProperty("count", out var count) || count.ValueKind != JsonValueKind.Number
                    || !count.TryGetInt32(out int elements) || elements < 1 || (countSum += elements) > MaximumAccessorEntries)
                    throw Invalid();
            }
        }

        return GlbMeshConverter.ParseGlb(bytes, readPreviewColors, inspectParts);

        uint Word(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        static InvalidDataException Invalid() => new("The file is not a supported self-contained GLB preview.");
    }

    private static JsonDocument ReadMetadata(ReadOnlyMemory<byte> bytes)
    {
        try { return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false }); }
        catch (JsonException ex) { throw new InvalidDataException("The GLB preview metadata is malformed or ambiguous.", ex); }
    }
}
