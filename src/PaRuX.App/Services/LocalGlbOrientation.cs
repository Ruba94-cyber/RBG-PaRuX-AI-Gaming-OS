using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Builds a separate, transformed copy of a simple self-contained GLB scene.</summary>
internal static class LocalGlbOrientation
{
    internal const int MaximumSourceBytes = 8 * 1024 * 1024;
    internal const int MinimumScalePercent = 25;
    internal const int MaximumScalePercent = 400;
    private const int MaximumModelVertices = 250_000;

    internal static byte[] RotateCopy(byte[] source, int yawDegrees, int pitchDegrees) =>
        TransformCopy(source, yawDegrees, pitchDegrees, 100);

    internal static byte[] TransformCopy(byte[] source, int yawDegrees, int pitchDegrees, int scalePercent,
        int rollDegrees = 0, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Length > MaximumSourceBytes || yawDegrees is < -180 or > 180 || rollDegrees is < -180 or > 180
            || pitchDegrees is < -90 or > 90 || scalePercent is < MinimumScalePercent or > MaximumScalePercent
            || (yawDegrees == 0 && pitchDegrees == 0 && rollDegrees == 0 && scalePercent == 100))
            throw Invalid();

        // Establish the exact same self-contained boundary as interactive inspection.
        GlbMeshData original = LocalGlbPreview.ReadMesh(source);
        cancellationToken.ThrowIfCancellationRequested();
        if (original.VertexCount is < 1 or > MaximumModelVertices) throw Invalid();
        int jsonLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12)));
        int binaryOffset = 20 + jsonLength;
        if (JsonNode.Parse(source.AsSpan(20, jsonLength), documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) is not JsonObject root
            || root["scenes"] is not JsonArray { Count: 1 } scenes
            || scenes[0] is not JsonObject scene
            || scene["nodes"] is not JsonArray { Count: > 0 } roots
            || root["nodes"] is not JsonArray { Count: > 0 and < 8192 } nodes
            || (root.TryGetPropertyValue("scene", out JsonNode? active) && active?.GetValue<int>() != 0)
            || root.ContainsKey("skins") || root.ContainsKey("animations") || root.ContainsKey("extensions"))
            throw Invalid();
        var seen = new System.Collections.Generic.HashSet<int>();
        foreach (var node in roots)
            if (node == null || !node.AsValue().TryGetValue(out int index) || (uint)index >= (uint)nodes.Count || !seen.Add(index))
                throw Invalid();
        const float radians = MathF.PI / 180;
        Quaternion rotation = Quaternion.CreateFromYawPitchRoll(yawDegrees * radians, pitchDegrees * radians, rollDegrees * radians);
        float scale = scalePercent / 100f;
        int parentIndex = nodes.Count;
        var parent = new JsonObject
        {
            ["rotation"] = new JsonArray(rotation.X, rotation.Y, rotation.Z, rotation.W),
            ["children"] = roots.DeepClone()
        };
        if (scalePercent != 100) parent["scale"] = new JsonArray(scale, scale, scale);
        nodes.Add(parent);
        scene["nodes"] = new JsonArray(parentIndex);

        byte[] newJson = JsonSerializer.SerializeToUtf8Bytes(root);
        int paddedLength = checked((newJson.Length + 3) & ~3);
        byte[] output = new byte[checked(20 + paddedLength + source.Length - binaryOffset)];
        source.AsSpan(0, 20).CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), (uint)output.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12), (uint)paddedLength);
        newJson.CopyTo(output.AsSpan(20));
        output.AsSpan(20 + newJson.Length, paddedLength - newJson.Length).Fill((byte)' ');
        source.AsSpan(binaryOffset).CopyTo(output.AsSpan(20 + paddedLength));

        cancellationToken.ThrowIfCancellationRequested();
        GlbMeshData revised = LocalGlbPreview.ReadMesh(output);
        if (revised.VertexCount != original.VertexCount || !revised.TriangleIndices.SequenceEqual(original.TriangleIndices))
            throw Invalid();
        bool changed = false;
        for (int i = 0; i < original.VertexCount; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            Vector3 from = original.Positions[i], expected = Vector3.Transform(from * scale, rotation), to = revised.Positions[i];
            float tolerance = Math.Max(1e-6f, Math.Max(from.Length(), expected.Length()) * 2e-6f);
            if (Vector3.Distance(expected, to) > tolerance) throw Invalid();
            if (Vector3.Distance(from, to) > tolerance) changed = true;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!changed) throw Invalid();
        return output;

        static InvalidDataException Invalid() => new("This GLB transform is unsupported or could not be verified.");
    }
}
