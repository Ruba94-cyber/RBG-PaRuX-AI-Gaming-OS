using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Replaces one exact opaque linear base-color literal; never edits a shared material.</summary>
internal static class LocalGlbMaterialCopy
{
    internal readonly record struct Color(double Red, double Green, double Blue)
    {
        internal static bool TryPreset(int index, out Color color)
        {
            color = index switch { 0 => new(1, 0, 0), 1 => new(0, 1, 0), 2 => new(0, 0, 1), _ => default };
            return index is >= 0 and <= 2;
        }

        internal bool IsUnitColor => Valid(Red) && Valid(Green) && Valid(Blue);
        private static bool Valid(double value) => double.IsFinite(value) && value is >= 0 and <= 1;
        public override string ToString() => FormattableString.Invariant($"[{Red:R}, {Green:R}, {Blue:R}, 1]");
    }

    internal static (byte[] Bytes, PrintableStlViewport View, Color Original) Review(
        byte[] source, GlbPreviewPart selected, Color color, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length > LocalGlbOrientation.MaximumSourceBytes || !color.IsUnitColor
            || selected.NodeIndex is not int node || selected.MaterialIndex is not int material)
            throw Invalid();

        var before = LocalGlbPreview.ReadMesh(source, readPreviewColors: true, inspectParts: true);
        RequirePart(before, selected);
        int oldJsonSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        var oldJson = source.AsSpan(20, oldJsonSize);
        using var doc = JsonDocument.Parse(source.AsMemory(20, oldJsonSize),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        JsonElement root = doc.RootElement;
        // Do not assume extension material meanings or change a material reused
        // by an inactive scene, another primitive, or another instance.
        if (root.TryGetProperty("extensionsUsed", out _) || root.TryGetProperty("extensions", out _))
            throw Invalid();
        int nodeUses = 0, materialUses = 0;
        var nodes = root.GetProperty("nodes");
        for (int i = 0; i < nodes.GetArrayLength(); i++)
            if (nodes[i].TryGetProperty("mesh", out var meshId) && meshId.ValueKind == JsonValueKind.Number
                && meshId.TryGetInt32(out int m) && m == selected.MeshIndex)
            {
                if (i != node || nodes[i].TryGetProperty("extensions", out _)) throw Invalid();
                nodeUses++;
            }
        var meshes = root.GetProperty("meshes");
        for (int i = 0; i < meshes.GetArrayLength(); i++)
        {
            if (!meshes[i].TryGetProperty("primitives", out var primitives) || primitives.ValueKind != JsonValueKind.Array)
                continue;
            for (int p = 0; p < primitives.GetArrayLength(); p++)
            {
                ct.ThrowIfCancellationRequested();
                JsonElement primitive = primitives[p];
                if (primitive.TryGetProperty("material", out var selector) && selector.ValueKind == JsonValueKind.Number
                    && selector.TryGetInt32(out int index) && index == material)
                {
                    if (i != selected.MeshIndex || p != selected.PrimitiveIndex || primitive.TryGetProperty("extensions", out _)
                        || primitive.GetProperty("attributes").TryGetProperty("COLOR_0", out _)) throw Invalid();
                    materialUses++;
                }
            }
        }
        if (nodeUses != 1 || materialUses != 1) throw Invalid();

        var entry = root.GetProperty("materials")[material];
        foreach (var property in entry.EnumerateObject())
            if (property.Name is not ("name" or "extras" or "doubleSided" or "alphaMode" or "pbrMetallicRoughness"))
                throw Invalid();
        if (entry.TryGetProperty("alphaMode", out var alpha) && (alpha.ValueKind != JsonValueKind.String || alpha.GetString() != "OPAQUE"))
            throw Invalid();
        if (!entry.TryGetProperty("pbrMetallicRoughness", out var pbr) || pbr.ValueKind != JsonValueKind.Object
            || !pbr.TryGetProperty("baseColorFactor", out var factor)) throw Invalid();
        foreach (var property in pbr.EnumerateObject())
            if (property.Name is not ("baseColorFactor" or "metallicFactor" or "roughnessFactor" or "extras"))
                throw Invalid();
        Color original = ReadColor(factor);
        if (original == color) throw Invalid();
        (int start, int end) = FindFactor(oldJson, material);
        byte[] value = JsonSerializer.SerializeToUtf8Bytes(new[] { color.Red, color.Green, color.Blue, 1d });

        int contentEnd = oldJson.Length;
        while (contentEnd > end && oldJson[contentEnd - 1] == (byte)' ') contentEnd--;
        int changedSize = checked(contentEnd - (end - start) + value.Length);
        int newJsonSize = checked((changedSize + 3) & ~3);
        byte[] copy = new byte[checked(source.Length - oldJsonSize + newJsonSize)];
        source.AsSpan(0, 20).CopyTo(copy);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(8), (uint)copy.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(12), (uint)newJsonSize);
        var newJson = copy.AsSpan(20, newJsonSize);
        oldJson[..start].CopyTo(newJson);
        value.CopyTo(newJson[start..]);
        oldJson[end..contentEnd].CopyTo(newJson[(start + value.Length)..]);
        newJson[changedSize..].Fill((byte)' ');
        source.AsSpan(20 + oldJsonSize).CopyTo(copy.AsSpan(20 + newJsonSize));

        ct.ThrowIfCancellationRequested();
        var after = LocalGlbPreview.ReadMesh(copy, readPreviewColors: true, inspectParts: true);
        RequirePart(after, selected);
        using var observation = JsonDocument.Parse(copy.AsMemory(20, newJsonSize));
        var actual = ReadColor(observation.RootElement.GetProperty("materials")[material]
            .GetProperty("pbrMetallicRoughness").GetProperty("baseColorFactor"));
        if (actual != color || !before.Positions.AsSpan().SequenceEqual(after.Positions)
            || !before.Normals.AsSpan().SequenceEqual(after.Normals) || !before.TriangleIndices.AsSpan().SequenceEqual(after.TriangleIndices)
            || !before.PreviewParts.AsSpan().SequenceEqual(after.PreviewParts)
            || !oldJson[..start].SequenceEqual(newJson[..start])
            || !oldJson[end..contentEnd].SequenceEqual(newJson[(start + value.Length)..changedSize])
            || !source.AsSpan(20 + oldJsonSize).SequenceEqual(copy.AsSpan(20 + newJsonSize))) throw Invalid();
        ct.ThrowIfCancellationRequested();
        return (copy, PrintableStlViewport.FromGlbMesh(after.Positions, after.TriangleIndices, after.PreviewColorRuns), original);
    }

    private static void RequirePart(GlbMeshData mesh, GlbPreviewPart selected)
    {
        int references = 0;
        bool found = false;
        foreach (var part in mesh.PreviewParts)
        {
            if (part.MaterialIndex == selected.MaterialIndex) references++;
            if (part == selected) found = true;
        }
        if (!found || references != 1) throw Invalid();
    }

    private static Color ReadColor(JsonElement factor)
    {
        if (factor.ValueKind != JsonValueKind.Array || factor.GetArrayLength() != 4)
            throw Invalid();
        var values = new double[4];
        for (int i = 0; i < values.Length; i++)
            if (factor[i].ValueKind != JsonValueKind.Number || !factor[i].TryGetDouble(out values[i])) throw Invalid();
        var color = new Color(values[0], values[1], values[2]);
        return color.IsUnitColor && values[3] == 1 ? color : throw Invalid();
    }

    private static (int Start, int End) FindFactor(ReadOnlySpan<byte> json, int material)
    {
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw Invalid();
        FindProperty(ref reader, "materials"u8);
        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
        for (int i = 0; i <= material; i++)
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            if (i < material) reader.Skip();
        }
        FindProperty(ref reader, "pbrMetallicRoughness"u8);
        FindProperty(ref reader, "baseColorFactor"u8);
        int start = (int)reader.TokenStartIndex;
        reader.Skip();
        return (start, (int)reader.BytesConsumed);
    }

    private static void FindProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool matches = reader.ValueTextEquals(name);
            if (!reader.Read()) break;
            if (matches) return;
            reader.Skip();
        }
        throw Invalid();
    }

    private static InvalidDataException Invalid() => new("This selected GLB material cannot be changed and verified independently.");
}
