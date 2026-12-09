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

internal readonly record struct LocalGlbScalePercent(int X, int Y, int Z)
{
    internal static LocalGlbScalePercent Uniform(int percent) => new(percent, percent, percent);
    internal bool IsIdentity => this == Uniform(100);
    internal bool IsSupported => InRange(X) && InRange(Y) && InRange(Z);
    internal Vector3 Factors => new(X / 100f, Y / 100f, Z / 100f);
    private static bool InRange(int value) =>
        value is >= LocalGlbOrientation.MinimumScalePercent and <= LocalGlbOrientation.MaximumScalePercent;
}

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
        int rollDegrees = 0, CancellationToken cancellationToken = default, bool groundModel = false) =>
        TransformCopy(source, yawDegrees, pitchDegrees, LocalGlbScalePercent.Uniform(scalePercent),
            rollDegrees, cancellationToken, groundModel);

    internal static byte[] TransformCopy(byte[] source, int yawDegrees, int pitchDegrees, LocalGlbScalePercent scalePercent,
        int rollDegrees = 0, CancellationToken cancellationToken = default, bool groundModel = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Length > MaximumSourceBytes || yawDegrees is < -180 or > 180 || rollDegrees is < -180 or > 180
            || pitchDegrees is < -90 or > 90 || !scalePercent.IsSupported
            || (yawDegrees == 0 && pitchDegrees == 0 && rollDegrees == 0 && scalePercent.IsIdentity && !groundModel))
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
        Vector3 scale = scalePercent.Factors;
        Vector3 translation = groundModel
            ? GroundingTranslation(original.Positions, rotation, scale, cancellationToken)
            : Vector3.Zero;
        int parentIndex = nodes.Count;
        var parent = new JsonObject
        {
            ["rotation"] = new JsonArray(rotation.X, rotation.Y, rotation.Z, rotation.W),
            ["children"] = roots.DeepClone()
        };
        if (!scalePercent.IsIdentity) parent["scale"] = new JsonArray(scale.X, scale.Y, scale.Z);
        if (groundModel) parent["translation"] = new JsonArray(translation.X, translation.Y, translation.Z);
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
            Vector3 from = original.Positions[i], to = revised.Positions[i];
            Vector3 expected = Vector3.Transform(from * scale, rotation) + translation;
            if (!Finite(from) || !Finite(expected) || !Finite(to)) throw Invalid();
            double toleranceSquared = Math.Max(1e-12,
                Math.Max(DistanceSquared(from, Vector3.Zero), DistanceSquared(expected, Vector3.Zero)) * 4e-12);
            if (DistanceSquared(expected, to) > toleranceSquared) throw Invalid();
            if (DistanceSquared(from, to) > toleranceSquared) changed = true;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!changed) throw Invalid();
        return output;

    }

    private static Vector3 GroundingTranslation(Vector3[] positions, Quaternion rotation, Vector3 scale, CancellationToken ct)
    {
        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        for (int i = 0; i < positions.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            Vector3 transformed = Vector3.Transform(positions[i] * scale, rotation);
            if (!Finite(transformed)) throw Invalid();
            minimum = Vector3.Min(minimum, transformed);
            maximum = Vector3.Max(maximum, transformed);
        }
        // glTF uses +Y-up and metres. Fit the actual rotated/scaled
        // geometry to the plane without reshaping the source mesh.
        return new(-(float)(((double)minimum.X + maximum.X) / 2), -minimum.Y,
            -(float)(((double)minimum.Z + maximum.Z) / 2));
    }

    private static bool Finite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static double DistanceSquared(Vector3 a, Vector3 b)
    {
        double x = (double)a.X - b.X, y = (double)a.Y - b.Y, z = (double)a.Z - b.Z;
        return x * x + y * y + z * z;
    }

    private static InvalidDataException Invalid() => new("This GLB transform is unsupported or could not be verified.");
}
