using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Recolors one exact opaque primitive. A shared original material is never mutated.</summary>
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

    internal readonly record struct GeometryEdit(int Yaw, int Pitch, int Roll, LocalGlbScalePercent Scale,
        bool Ground, LocalGlbOffset Offset, bool KeepGroundXZ, bool BoundsPivot, LocalGlbTargetSize? Target,
        bool CenterXZ, LocalGlbAxisSizes? ExactSizes);

    internal static (byte[] Bytes, PrintableStlViewport View, Color Original) ReviewTransformed(
        byte[] source, GlbPreviewPart selected, Color color, GeometryEdit edit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length > LocalGlbOrientation.MaximumSourceBytes || !color.IsUnitColor
            || selected.NodeIndex is null || selected.MaterialIndex is null) throw Invalid();

        // The original selection is structural. Do not recover a similarly
        // named or positioned part if the transformed copy cannot resolve it.
        (var beforeIndex, _) = RequirePart(LocalGlbPreview.ReadMesh(source, inspectParts: true), selected);
        byte[] transformed = LocalGlbOrientation.TransformCopy(source, edit.Yaw, edit.Pitch, edit.Scale,
            edit.Roll, ct, edit.Ground, edit.Offset, out _, keepGroundXZ: edit.KeepGroundXZ,
            useBoundsPivot: edit.BoundsPivot, targetSize: edit.Target, centerXZ: edit.CenterXZ,
            exactAxisSizes: edit.ExactSizes);
        ct.ThrowIfCancellationRequested();
        var after = LocalGlbPreview.ReadMesh(transformed, inspectParts: true);
        if ((uint)beforeIndex >= (uint)after.PreviewParts.Length || after.PreviewParts[beforeIndex] != selected)
            throw Invalid();

        // Review decodes again and proves recoloring leaves the transformed
        // positions, normals, indices and BIN unchanged, including siblings.
        return Review(transformed, selected, color, ct);
    }

    internal static (byte[] Bytes, PrintableStlViewport View, Color Original) Review(
        byte[] source, GlbPreviewPart selected, Color color, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length > LocalGlbOrientation.MaximumSourceBytes || !color.IsUnitColor
            || selected.NodeIndex is not int node || selected.MaterialIndex is not int material)
            throw Invalid();

        var before = LocalGlbPreview.ReadMesh(source, readPreviewColors: true, inspectParts: true);
        (int selectedIndex, int firstTriangle) = RequirePart(before, selected);
        int oldJsonSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        var oldJson = source.AsSpan(20, oldJsonSize);
        using var doc = JsonDocument.Parse(source.AsMemory(20, oldJsonSize),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        JsonElement root = doc.RootElement;
        // Do not assume extension material meanings or edit a mesh instanced
        // by another node. Shared ordinary materials are copied instead.
        if (root.TryGetProperty("extensionsUsed", out _) || root.TryGetProperty("extensionsRequired", out _)
            || root.TryGetProperty("extensions", out _))
            throw Invalid();
        int nodeUses = 0, materialUses = 0;
        bool selectedPrimitive = false;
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
                    if (i == selected.MeshIndex && p == selected.PrimitiveIndex)
                    {
                        if (primitive.TryGetProperty("extensions", out _)
                            || primitive.GetProperty("attributes").TryGetProperty("COLOR_0", out _)) throw Invalid();
                        selectedPrimitive = true;
                    }
                    materialUses++;
                }
            }
        }
        if (nodeUses != 1 || materialUses < 1 || !selectedPrimitive) throw Invalid();

        var materials = root.GetProperty("materials");
        var entry = materials[material];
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
        byte[] value = JsonSerializer.SerializeToUtf8Bytes(new[] { color.Red, color.Green, color.Blue, 1d });

        int expectedMaterial = material;
        JsonEdit[] edits;
        if (materialUses == 1)
        {
            (int start, int end) = FindFactor(oldJson, material);
            edits = [new(start, end, value)];
        }
        else
        {
            // Clone only the exact existing object and change its literal.
            // Appending leaves every prior material index (including inactive uses) intact.
            byte[] raw = Encoding.UTF8.GetBytes(entry.GetRawText());
            (int start, int end) = FindFactorInMaterial(raw);
            byte[] clone = new byte[checked(1 + raw.Length - (end - start) + value.Length)];
            clone[0] = (byte)',';
            raw.AsSpan(0, start).CopyTo(clone.AsSpan(1));
            value.CopyTo(clone.AsSpan(1 + start));
            raw.AsSpan(end).CopyTo(clone.AsSpan(1 + start + value.Length));

            expectedMaterial = materials.GetArrayLength();
            int insert = FindMaterialArrayClose(oldJson);
            (int selectorStart, int selectorEnd) = FindPrimitiveMaterial(oldJson, selected.MeshIndex, selected.PrimitiveIndex);
            edits = [new(insert, insert, clone),
                new(selectorStart, selectorEnd, JsonSerializer.SerializeToUtf8Bytes(expectedMaterial))];
        }

        byte[] copy = Rewrite(source, oldJson, oldJsonSize, edits);
        int newJsonSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(12));
        ct.ThrowIfCancellationRequested();
        var after = LocalGlbPreview.ReadMesh(copy, readPreviewColors: true, inspectParts: true);
        using var observation = JsonDocument.Parse(copy.AsMemory(20, newJsonSize),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var resultMaterials = observation.RootElement.GetProperty("materials");
        var actual = ReadColor(resultMaterials[expectedMaterial]
            .GetProperty("pbrMetallicRoughness").GetProperty("baseColorFactor"));
        var expectedPart = selected with { MaterialIndex = expectedMaterial };
        if (actual != color || resultMaterials.GetArrayLength() != materials.GetArrayLength() + (materialUses > 1 ? 1 : 0)
            || (materialUses > 1 && resultMaterials[material].GetRawText() != entry.GetRawText())
            || !before.Positions.AsSpan().SequenceEqual(after.Positions)
            || !before.Normals.AsSpan().SequenceEqual(after.Normals) || !before.TriangleIndices.AsSpan().SequenceEqual(after.TriangleIndices)
            || before.PreviewParts.Length != after.PreviewParts.Length
            || !ColorRunsMatch(before, after, firstTriangle, selected.TriangleCount)
            || !source.AsSpan(20 + oldJsonSize).SequenceEqual(copy.AsSpan(20 + newJsonSize))) throw Invalid();

        for (int i = 0; i < before.PreviewParts.Length; i++)
            if (after.PreviewParts[i] != (i == selectedIndex ? expectedPart : before.PreviewParts[i])) throw Invalid();
        ct.ThrowIfCancellationRequested();
        return (copy, PrintableStlViewport.FromGlbMesh(after.Positions, after.TriangleIndices, after.PreviewColorRuns), original);
    }

    /// <summary>Moves one independently rooted, static part without editing any mesh or material.</summary>
    internal static (byte[] Bytes, PrintableStlViewport View) ReviewPartMove(
        byte[] source, GlbPreviewPart selected, LocalGlbOffset offset, CancellationToken ct)
    {
        static InvalidDataException Unsupported() => new("This GLB part cannot be moved and verified independently.");
        ct.ThrowIfCancellationRequested();
        if (source.Length > LocalGlbOrientation.MaximumSourceBytes || !offset.IsSupported || offset.IsIdentity
            || selected.NodeIndex is not int node || selected.PrimitiveIndex != 0) throw Unsupported();
        var before = LocalGlbPreview.ReadMesh(source, readPreviewColors: true, inspectParts: true);
        (_, int firstTriangle) = RequirePart(before, selected);
        int oldSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        var json = source.AsSpan(20, oldSize);
        using var doc = JsonDocument.Parse(source.AsMemory(20, oldSize),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var entry = RequireIndependentPartNode(doc.RootElement, selected, node, Unsupported, ct);

        var translated = new[] { offset.X / 1000d, offset.Y / 1000d, offset.Z / 1000d };
        bool existing = entry.TryGetProperty("translation", out var previous);
        if (existing)
        {
            if (previous.ValueKind != JsonValueKind.Array || previous.GetArrayLength() != 3) throw Unsupported();
            for (int i = 0; i < translated.Length; i++)
            {
                if (!previous[i].TryGetDouble(out double value) || !double.IsFinite(value)) throw Unsupported();
                translated[i] += value;
            }
        }
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw Unsupported();
        FindProperty(ref reader, "nodes"u8);
        FindObjectAt(ref reader, node);
        int start, end;
        if (existing)
        {
            FindProperty(ref reader, "translation"u8);
            start = (int)reader.TokenStartIndex;
            reader.Skip();
            end = (int)reader.BytesConsumed;
        }
        else
        {
            reader.Skip();
            start = end = (int)reader.TokenStartIndex; // Exact node's closing brace.
        }
        string values = JsonSerializer.Serialize(translated);
        byte[] copy = Rewrite(source, json, oldSize,
            [new(start, end, Encoding.UTF8.GetBytes(existing ? values : ",\"translation\":" + values))]);
        ct.ThrowIfCancellationRequested();
        var after = LocalGlbPreview.ReadMesh(copy, readPreviewColors: true, inspectParts: true);
        int newSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(12));
        if (before.VertexCount != after.VertexCount || !before.Normals.AsSpan().SequenceEqual(after.Normals)
            || !before.TriangleIndices.AsSpan().SequenceEqual(after.TriangleIndices)
            || !before.PreviewParts.AsSpan().SequenceEqual(after.PreviewParts)
            || !before.PreviewColorRuns.AsSpan().SequenceEqual(after.PreviewColorRuns)
            || !source.AsSpan(20 + oldSize).SequenceEqual(copy.AsSpan(20 + newSize))) throw Unsupported();

        bool[] moving = RequireExactPartVertices(before.VertexCount, before.TriangleIndices,
            firstTriangle, selected.TriangleCount, Unsupported);
        for (int i = 0; i < moving.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            Vector3 from = before.Positions[i], to = after.Positions[i];
            if (moving[i]
                ? !Matches(from.X, to.X, offset.X) || !Matches(from.Y, to.Y, offset.Y) || !Matches(from.Z, to.Z, offset.Z)
                : from != to) throw Unsupported();
        }
        ct.ThrowIfCancellationRequested();
        return (copy, PrintableStlViewport.FromGlbMesh(after.Positions, after.TriangleIndices, after.PreviewColorRuns));

        // Fail closed rather than report a rounded-away millimetre displacement.
        static bool Matches(float beforeAxis, float afterAxis, int mm) => mm == 0 ? beforeAxis == afterAxis
            : Math.Abs(((double)afterAxis - beforeAxis) - mm / 1000d) <= .00005d;
    }

    internal readonly record struct PartQuarterTurn(int Axis, bool Negative)
    {
        internal static PartQuarterTurn? FromChoice(int index) => index is >= 0 and < 6
            ? new(index / 2, (index & 1) != 0) : null;

        internal string AxisLabel => Axis switch { 0 => "X", 1 => "Y", 2 => "Z", _ => "?" };
        internal string AngleLabel => Negative ? "−90°" : "+90°";
    }

    /// <summary>Rotates one exact independently rooted, previously unoriented static part around its node origin.</summary>
    internal static (byte[] Bytes, PrintableStlViewport View) ReviewPartQuarterTurn(
        byte[] source, GlbPreviewPart selected, PartQuarterTurn turn, CancellationToken ct)
    {
        static InvalidDataException Unsupported() => new("This GLB part cannot be quarter-turned and verified independently.");
        ct.ThrowIfCancellationRequested();
        if (source.Length > LocalGlbOrientation.MaximumSourceBytes || turn.Axis is < 0 or > 2
            || selected.NodeIndex is not int node || selected.PrimitiveIndex != 0) throw Unsupported();

        var before = LocalGlbPreview.ReadMesh(source, readPreviewColors: true, inspectParts: true);
        (_, int firstTriangle) = RequirePart(before, selected);
        int oldSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        var json = source.AsSpan(20, oldSize);
        using var doc = JsonDocument.Parse(source.AsMemory(20, oldSize),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var entry = RequireIndependentPartNode(doc.RootElement, selected, node, Unsupported, ct);
        if (entry.TryGetProperty("rotation", out var previous) && !IsIdentityArray(previous, [0, 0, 0, 1])
            || entry.TryGetProperty("scale", out var scale) && !IsIdentityArray(scale, [1, 1, 1]))
            throw Unsupported();
        // Keep the reviewed origin in place. A rotation about the geometry's
        // bounds center would be a different operation and is not inferred.
        var pivot = new double[3];
        if (entry.TryGetProperty("translation", out var translation))
        {
            if (translation.ValueKind != JsonValueKind.Array || translation.GetArrayLength() != pivot.Length) throw Unsupported();
            for (int i = 0; i < pivot.Length; i++)
            {
                if (!translation[i].TryGetSingle(out float axis) || !float.IsFinite(axis)) throw Unsupported();
                pivot[i] = axis; // Match the exact single-precision input accepted by the GLB decoder.
            }
        }

        double half = Math.Sqrt(0.5);
        var q = new[] { 0d, 0d, 0d, half };
        q[turn.Axis] = turn.Negative ? -half : half;
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw Unsupported();
        FindProperty(ref reader, "nodes"u8);
        FindObjectAt(ref reader, node);
        bool hasRotation = previous.ValueKind != JsonValueKind.Undefined;
        int start, end;
        if (hasRotation)
        {
            FindProperty(ref reader, "rotation"u8);
            start = (int)reader.TokenStartIndex;
            reader.Skip();
            end = (int)reader.BytesConsumed;
        }
        else
        {
            reader.Skip();
            start = end = (int)reader.TokenStartIndex;
        }
        string values = JsonSerializer.Serialize(q);
        byte[] copy = Rewrite(source, json, oldSize,
            [new(start, end, Encoding.UTF8.GetBytes(hasRotation ? values : ",\"rotation\":" + values))]);
        ct.ThrowIfCancellationRequested();
        var after = LocalGlbPreview.ReadMesh(copy, readPreviewColors: true, inspectParts: true);
        int newSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(12));
        if (before.VertexCount != after.VertexCount || before.Normals.Length != before.VertexCount
            || after.Normals.Length != before.Normals.Length
            || !before.TriangleIndices.AsSpan().SequenceEqual(after.TriangleIndices)
            || !before.PreviewParts.AsSpan().SequenceEqual(after.PreviewParts)
            || !before.PreviewColorRuns.AsSpan().SequenceEqual(after.PreviewColorRuns)
            || !source.AsSpan(20 + oldSize).SequenceEqual(copy.AsSpan(20 + newSize))) throw Unsupported();

        bool[] moving = RequireExactPartVertices(before.VertexCount, before.TriangleIndices,
            firstTriangle, selected.TriangleCount, Unsupported);
        bool observedChange = false;
        int u = (turn.Axis + 1) % 3, v = (turn.Axis + 2) % 3;
        for (int i = 0; i < moving.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            Vector3 from = before.Positions[i], to = after.Positions[i];
            Vector3 oldNormal = before.Normals[i], newNormal = after.Normals[i];
            if (moving[i])
            {
                if (!MatchesTurn(from, to, pivot, .00005d) || !MatchesTurn(oldNormal, newNormal, [0, 0, 0], .00001d))
                    throw Unsupported();
                observedChange |= Math.Abs((double)to[u] - from[u]) > .00005d || Math.Abs((double)to[v] - from[v]) > .00005d;
            }
            else if (from != to || oldNormal != newNormal) throw Unsupported();
        }
        if (!observedChange) throw Unsupported();
        ct.ThrowIfCancellationRequested();
        return (copy, PrintableStlViewport.FromGlbMesh(after.Positions, after.TriangleIndices, after.PreviewColorRuns));

        bool MatchesTurn(Vector3 from, Vector3 to, ReadOnlySpan<double> origin, double tolerance)
        {
            double sign = turn.Negative ? -1 : 1;
            return Math.Abs((double)to[turn.Axis] - from[turn.Axis]) <= tolerance
                && Math.Abs(to[u] - (origin[u] - sign * (from[v] - origin[v]))) <= tolerance
                && Math.Abs(to[v] - (origin[v] + sign * (from[u] - origin[u]))) <= tolerance;
        }

        static bool IsIdentityArray(JsonElement value, ReadOnlySpan<double> expected)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!value[i].TryGetDouble(out double n) || n != expected[i]) return false;
            return true;
        }
    }

    private static JsonElement RequireIndependentPartNode(JsonElement root, GlbPreviewPart selected,
        int node, Func<InvalidDataException> unsupported, CancellationToken ct)
    {
        foreach (var forbidden in new[] { "animations", "skins", "extensionsUsed", "extensionsRequired", "extensions" })
            if (root.TryGetProperty(forbidden, out _)) throw unsupported();
        if (!root.TryGetProperty("scenes", out var scenes) || scenes.ValueKind != JsonValueKind.Array
            || scenes.GetArrayLength() != 1 || !scenes[0].TryGetProperty("nodes", out var roots)
            || roots.ValueKind != JsonValueKind.Array) throw unsupported();
        int direct = 0;
        foreach (var index in roots.EnumerateArray())
            if (index.TryGetInt32(out int value) && value == node) direct++;
        if (direct != 1) throw unsupported();
        var nodes = root.GetProperty("nodes");
        var entry = nodes[node];
        if (entry.TryGetProperty("matrix", out _) || entry.TryGetProperty("children", out _)
            || entry.TryGetProperty("weights", out _) || entry.TryGetProperty("camera", out _)
            || entry.TryGetProperty("extensions", out _) || entry.TryGetProperty("skin", out _)) throw unsupported();
        int meshUses = 0;
        foreach (var other in nodes.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (other.TryGetProperty("mesh", out var mesh) && mesh.TryGetInt32(out int identity)
                && identity == selected.MeshIndex) meshUses++;
            if (other.TryGetProperty("children", out var children))
            {
                if (children.ValueKind != JsonValueKind.Array) throw unsupported();
                foreach (var child in children.EnumerateArray())
                    if (child.TryGetInt32(out int identityChild) && identityChild == node) throw unsupported();
            }
        }
        var primitives = root.GetProperty("meshes")[selected.MeshIndex].GetProperty("primitives");
        if (meshUses != 1 || primitives.ValueKind != JsonValueKind.Array || primitives.GetArrayLength() != 1)
            throw unsupported();

        return entry;
    }

    private static bool[] RequireExactPartVertices(int vertexCount, int[] triangleIndices,
        int firstTriangle, int triangleCount, Func<InvalidDataException> unsupported)
    {
        int first = checked(firstTriangle * 3), endIndex = checked(first + triangleCount * 3);
        if (first < 0 || first >= endIndex || endIndex > triangleIndices.Length) throw unsupported();
        var moving = new bool[vertexCount];
        for (int i = first; i < endIndex; i++) moving[triangleIndices[i]] = true;
        for (int i = 0; i < triangleIndices.Length; i++)
            if ((i < first || i >= endIndex) && moving[triangleIndices[i]]) throw unsupported();
        return moving;
    }

    private readonly record struct JsonEdit(int Start, int End, byte[] Replacement);

    private static byte[] Rewrite(byte[] source, ReadOnlySpan<byte> oldJson, int oldJsonSize, JsonEdit[] edits)
    {
        Array.Sort(edits, (a, b) => a.Start.CompareTo(b.Start));
        int contentEnd = oldJson.Length;
        while (contentEnd != 0 && oldJson[contentEnd - 1] == (byte)' ') contentEnd--;
        int changedSize = contentEnd, read = 0;
        foreach (var edit in edits)
        {
            if (edit.Start < read || edit.Start > edit.End || edit.End > contentEnd) throw Invalid();
            changedSize = checked(changedSize - (edit.End - edit.Start) + edit.Replacement.Length);
            read = edit.End;
        }
        int jsonSize = checked((changedSize + 3) & ~3);
        int size = checked(source.Length - oldJsonSize + jsonSize);
        if (size > LocalGlbOrientation.MaximumSourceBytes) throw Invalid();
        byte[] copy = new byte[size];
        source.AsSpan(0, 20).CopyTo(copy);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(8), (uint)copy.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(12), (uint)jsonSize);
        Span<byte> output = copy.AsSpan(20, jsonSize);
        read = 0;
        int write = 0;
        foreach (var edit in edits)
        {
            oldJson[read..edit.Start].CopyTo(output[write..]);
            write += edit.Start - read;
            edit.Replacement.CopyTo(output[write..]);
            write += edit.Replacement.Length;
            read = edit.End;
        }
        oldJson[read..contentEnd].CopyTo(output[write..]);
        output[changedSize..].Fill((byte)' ');
        source.AsSpan(20 + oldJsonSize).CopyTo(copy.AsSpan(20 + jsonSize));
        return copy;
    }

    private static (int Index, int FirstTriangle) RequirePart(GlbMeshData mesh, GlbPreviewPart selected)
    {
        int first = 0;
        (int Index, int FirstTriangle)? found = null;
        for (int i = 0; i < mesh.PreviewParts.Length; i++)
        {
            if (mesh.PreviewParts[i] == selected)
            {
                if (found.HasValue) throw Invalid();
                found = (i, first);
            }
            first += mesh.PreviewParts[i].TriangleCount;
        }
        return found ?? throw Invalid();
    }

    private static bool ColorRunsMatch(GlbMeshData before, GlbMeshData after, int firstTriangle, int triangleCount)
    {
        if (before.PreviewColorRuns.Length != after.PreviewColorRuns.Length) return false;
        bool found = false;
        for (int i = 0; i < before.PreviewColorRuns.Length; i++)
        {
            var left = before.PreviewColorRuns[i];
            var right = after.PreviewColorRuns[i];
            if (left.FirstTriangle == firstTriangle && left.TriangleCount == triangleCount)
            {
                if (right.FirstTriangle != firstTriangle || right.TriangleCount != triangleCount) return false;
                found = true;
            }
            else if (left != right) return false;
        }
        return found;
    }

    private static int FindMaterialArrayClose(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw Invalid();
        FindProperty(ref reader, "materials"u8);
        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
        reader.Skip();
        return (int)reader.TokenStartIndex;
    }

    private static (int Start, int End) FindPrimitiveMaterial(ReadOnlySpan<byte> json, int mesh, int primitive)
    {
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw Invalid();
        FindProperty(ref reader, "meshes"u8);
        FindObjectAt(ref reader, mesh);
        FindProperty(ref reader, "primitives"u8);
        FindObjectAt(ref reader, primitive);
        FindProperty(ref reader, "material"u8);
        if (reader.TokenType != JsonTokenType.Number) throw Invalid();
        return ((int)reader.TokenStartIndex, (int)reader.BytesConsumed);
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
        FindObjectAt(ref reader, material);
        return ReadFactorRange(ref reader);
    }

    private static void FindObjectAt(ref Utf8JsonReader reader, int index)
    {
        if (reader.TokenType != JsonTokenType.StartArray || index < 0) throw Invalid();
        for (int i = 0; i <= index; i++)
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
            if (i < index) reader.Skip();
        }
    }

    private static (int Start, int End) FindFactorInMaterial(ReadOnlySpan<byte> material)
    {
        var reader = new Utf8JsonReader(material);
        if (!reader.Read()) throw Invalid();
        return ReadFactorRange(ref reader);
    }

    private static (int Start, int End) ReadFactorRange(ref Utf8JsonReader reader)
    {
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
