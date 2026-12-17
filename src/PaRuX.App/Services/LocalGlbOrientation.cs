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

/// <summary>Exact whole model degrees ordered by labelled X, Y and Z axes.</summary>
internal readonly record struct LocalGlbExactAngles(int X, int Y, int Z)
{
    internal static bool TryParse(string text, out LocalGlbExactAngles angles)
    {
        angles = default;
        if (text.Length is < 5 or > 32) return false;
        ReadOnlySpan<char> input = text.AsSpan();
        int first = input.IndexOf(';');
        if (first < 0) return false;
        ReadOnlySpan<char> remainder = input[(first + 1)..];
        int second = remainder.IndexOf(';');
        if (second < 0 || !TryRead(input[..first], out int x)
            || !TryRead(remainder[..second], out int y) || !TryRead(remainder[(second + 1)..], out int z))
            return false;
        angles = new(x, y, z);
        return true;
    }

    private static bool TryRead(ReadOnlySpan<char> part, out int degrees)
    {
        degrees = 0;
        while (!part.IsEmpty && part[0] == ' ') part = part[1..];
        while (!part.IsEmpty && part[^1] == ' ') part = part[..^1];
        if (part.IsEmpty) return false;
        bool negative = part[0] == '-';
        if (part[0] is '-' or '+') part = part[1..];
        if (part.Length is < 1 or > 3) return false;
        int magnitude = 0;
        foreach (char c in part)
        {
            if (c is < '0' or > '9') return false;
            magnitude = magnitude * 10 + c - '0';
        }
        if (magnitude > LocalGlbOrientation.MaximumAngleDegrees) return false;
        degrees = negative ? -magnitude : magnitude;
        return true;
    }
}

internal readonly record struct LocalGlbScalePercent(int X, int Y, int Z)
{
    internal static LocalGlbScalePercent Uniform(int percent) => new(percent, percent, percent);
    internal bool IsIdentity => this == Uniform(100);
    internal bool IsSupported => InRange(X) && InRange(Y) && InRange(Z);
    internal Vector3 Factors => new(X / 100f, Y / 100f, Z / 100f);
    private static bool InRange(int value) =>
        value is >= LocalGlbOrientation.MinimumScalePercent and <= LocalGlbOrientation.MaximumScalePercent;
}

/// <summary>Whole millimetres, entered as signed metres with up to three decimal places.</summary>
internal readonly record struct LocalGlbOffset(int X, int Y, int Z)
{
    internal const int LimitMm = 1_000_000;
    internal bool IsIdentity => this == default;
    internal bool IsSupported => InRange(X) && InRange(Y) && InRange(Z);
    internal Vector3 Metres => new(X / 1000f, Y / 1000f, Z / 1000f);

    private static bool InRange(int value) => value is >= -LimitMm and <= LimitMm;

    internal static bool TryParse(string x, string y, string z, out LocalGlbOffset offset)
    {
        if (TryAxis(x, out int a) && TryAxis(y, out int b) && TryAxis(z, out int c))
        {
            offset = new(a, b, c);
            return true;
        }
        offset = default;
        return false;
    }

    private static bool TryAxis(string text, out int millimetres)
    {
        millimetres = 0;
        if (text.Length is < 1 or > 9) return false;
        int i = text[0] is '-' or '+' ? 1 : 0;
        int start = i, whole = 0;
        for (; i < text.Length && char.IsAsciiDigit(text[i]); i++)
            whole = whole * 10 + text[i] - '0';
        if (i - start is < 1 or > 4) return false;
        int fraction = 0;
        if (i < text.Length)
        {
            if (text[i++] is not ('.' or ',')) return false;
            int fractionStart = i;
            for (; i < text.Length && char.IsAsciiDigit(text[i]); i++)
                fraction = fraction * 10 + text[i] - '0';
            int digits = i - fractionStart;
            if (i != text.Length || digits is < 1 or > 3) return false;
            if (digits == 1) fraction *= 100;
            else if (digits == 2) fraction *= 10;
        }
        int magnitude = whole * 1000 + fraction;
        if (magnitude > LimitMm) return false;
        millimetres = text[0] == '-' ? -magnitude : magnitude;
        return true;
    }
}

internal enum LocalGlbTargetAxis { Longest, X, Y, Z }

/// <summary>Requested indexed world-axis extent after rotation, in fixed-point millimetres.</summary>
internal readonly record struct LocalGlbTargetSize(int Millimetres, LocalGlbTargetAxis Axis = LocalGlbTargetAxis.Longest,
    int FractionTenths = 0)
{
    internal const int MaximumMillimetres = 1_000_000;
    // Keep the accepted error for existing whole-mm targets. Fractional targets
    // must fit within half of one 0.1 mm input step, or no copy is offered.
    internal const double ToleranceMetres = 0.00025d;
    internal bool IsSupported => Millimetres is >= 1 and <= MaximumMillimetres
        && FractionTenths is >= 0 and <= 9 && (Millimetres < MaximumMillimetres || FractionTenths == 0)
        && Axis is LocalGlbTargetAxis.Longest or LocalGlbTargetAxis.X or LocalGlbTargetAxis.Y or LocalGlbTargetAxis.Z;
    internal decimal TargetMillimetres => Millimetres + FractionTenths / 10m;
    internal double Metres => (Millimetres * 10 + FractionTenths) / 10000d;
    internal double VerificationToleranceMetres => FractionTenths == 0 ? ToleranceMetres : 0.00005d;

    internal static bool TryParse(string text, out LocalGlbTargetSize target)
    {
        target = default;
        if (text.Length is < 1 or > 9 || text[0] == '0') return false;
        int value = 0, fraction = 0;
        int i = 0;
        for (; i < text.Length && char.IsAsciiDigit(text[i]); i++)
        {
            if (i == 7) return false;
            value = value * 10 + text[i] - '0';
        }
        if (i == 0) return false;
        if (i < text.Length)
        {
            if (text.Length != i + 2 || text[i] is not ('.' or ',') || !char.IsAsciiDigit(text[i + 1])) return false;
            fraction = text[i + 1] - '0';
        }
        var parsed = new LocalGlbTargetSize(value, FractionTenths: fraction);
        if (!parsed.IsSupported) return false;
        target = parsed;
        return true;
    }
}

/// <summary>Three visible, independently fitted world-axis bounds without model rotation.</summary>
internal readonly record struct LocalGlbAxisSizes(LocalGlbTargetSize X, LocalGlbTargetSize Y, LocalGlbTargetSize Z)
{
    internal bool IsSupported => X.Axis == LocalGlbTargetAxis.X && Y.Axis == LocalGlbTargetAxis.Y
        && Z.Axis == LocalGlbTargetAxis.Z && X.IsSupported && Y.IsSupported && Z.IsSupported;

    internal static bool TryParse(string text, out LocalGlbAxisSizes sizes)
    {
        sizes = default;
        if (text.Length is < 5 or > 32 || text.Any(char.IsControl)) return false;
        string[] fields = text.Split(';');
        if (fields.Length != 3 || !LocalGlbTargetSize.TryParse(fields[0].Trim(' '), out var x)
            || !LocalGlbTargetSize.TryParse(fields[1].Trim(' '), out var y)
            || !LocalGlbTargetSize.TryParse(fields[2].Trim(' '), out var z))
            return false;
        sizes = new(x with { Axis = LocalGlbTargetAxis.X }, y with { Axis = LocalGlbTargetAxis.Y },
            z with { Axis = LocalGlbTargetAxis.Z });
        return sizes.IsSupported;
    }
}

internal readonly record struct LocalGlbPlacement(Vector3 BeforeMin, Vector3 BeforeMax, Vector3 AfterMin, Vector3 AfterMax);

/// <summary>Builds a separate, transformed copy of a simple self-contained GLB scene.</summary>
internal static class LocalGlbOrientation
{
    internal const int MaximumSourceBytes = 8 * 1024 * 1024;
    internal const int MinimumScalePercent = 25;
    internal const int MaximumScalePercent = 400;
    private const int MaximumModelVertices = 250_000;

    internal const int MaximumAngleDegrees = 180;

    internal static byte[] RotateCopy(byte[] source, int yawDegrees, int pitchDegrees) =>
        TransformCopy(source, yawDegrees, pitchDegrees, 100);

    internal static byte[] TransformCopy(byte[] source, int yawDegrees, int pitchDegrees, int scalePercent,
        int rollDegrees = 0, CancellationToken cancellationToken = default, bool groundModel = false) =>
        TransformCopy(source, yawDegrees, pitchDegrees, LocalGlbScalePercent.Uniform(scalePercent),
            rollDegrees, cancellationToken, groundModel);

    internal static byte[] TransformCopy(byte[] source, int yawDegrees, int pitchDegrees, LocalGlbScalePercent scalePercent,
        int rollDegrees = 0, CancellationToken cancellationToken = default, bool groundModel = false) =>
        TransformCopy(source, yawDegrees, pitchDegrees, scalePercent, rollDegrees, cancellationToken, groundModel,
            default, out _);

    internal static byte[] TransformCopy(byte[] source, int yawDegrees, int pitchDegrees,
        LocalGlbScalePercent scalePercent, int rollDegrees, CancellationToken cancellationToken, bool groundModel,
        LocalGlbOffset offset, out LocalGlbPlacement placement, bool keepGroundXZ = false, bool useBoundsPivot = false,
        LocalGlbTargetSize? targetSize = null, bool centerXZ = false, LocalGlbAxisSizes? exactAxisSizes = null)
    {
        placement = default;
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Length > MaximumSourceBytes || yawDegrees is < -MaximumAngleDegrees or > MaximumAngleDegrees
            || rollDegrees is < -MaximumAngleDegrees or > MaximumAngleDegrees
            || pitchDegrees is < -MaximumAngleDegrees or > MaximumAngleDegrees || !scalePercent.IsSupported || !offset.IsSupported
            || (!groundModel && keepGroundXZ) || (groundModel && useBoundsPivot) || (centerXZ && (groundModel || useBoundsPivot))
            || (targetSize is { } target && (!target.IsSupported || !scalePercent.IsIdentity))
            || (exactAxisSizes is { } exact && (!exact.IsSupported || targetSize.HasValue || !scalePercent.IsIdentity
                || yawDegrees != 0 || pitchDegrees != 0 || rollDegrees != 0))
            || (targetSize is null && exactAxisSizes is null && yawDegrees == 0 && pitchDegrees == 0 && rollDegrees == 0
                && scalePercent.IsIdentity && !groundModel && !centerXZ && offset.IsIdentity))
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
        (Vector3 Min, Vector3 Max) rotatedBounds = default;
        (Vector3 Min, Vector3 Max) exactBefore = default;
        if (exactAxisSizes is { } axes)
        {
            exactBefore = IndexedBounds(original, cancellationToken);
            scale = new(AxisScale(axes.X), AxisScale(axes.Y), AxisScale(axes.Z));

            float AxisScale(LocalGlbTargetSize requestedAxis)
            {
                double extent = MeasureExtent(exactBefore, requestedAxis.Axis);
                double ratio = requestedAxis.Metres / extent;
                if (!double.IsFinite(ratio) || ratio < MinimumScalePercent / 100d || ratio > MaximumScalePercent / 100d)
                    throw Invalid();
                return (float)ratio;
            }
        }

        if (targetSize is { } requested)
        {
            rotatedBounds = IndexedBounds(original, cancellationToken, rotation);
            double multiplier = requested.Metres / MeasureExtent(rotatedBounds, requested.Axis);
            if (!double.IsFinite(multiplier) || multiplier < MinimumScalePercent / 100d
                || multiplier > MaximumScalePercent / 100d)
                throw Invalid();
            scale = new Vector3((float)multiplier);
        }
        // A visible GLB surface is defined by the active triangle indices, not every
        // accessor slot. An unused point below it must not raise the entire model.
        var placementBounds = groundModel || centerXZ
            ? IndexedBounds(original, cancellationToken, rotation, scale) : default;
        Vector3 placementMidpoint = (groundModel && !keepGroundXZ) || centerXZ
            ? Midpoint(placementBounds.Min, placementBounds.Max) : Vector3.Zero;
        Vector3 placementShift = new(-placementMidpoint.X, groundModel ? -placementBounds.Min.Y : 0, -placementMidpoint.Z);
        var indexedBefore = exactAxisSizes.HasValue ? exactBefore : useBoundsPivot || targetSize.HasValue || centerXZ || groundModel
            ? IndexedBounds(original, cancellationToken) : default;
        Vector3 pivot = useBoundsPivot ? Midpoint(indexedBefore.Min, indexedBefore.Max) : Vector3.Zero;
        // A parent similarity/affine transform still rotates/scales about the
        // origin. Translate its output so the reviewed world-space pivot stays put.
        Vector3 compensation = useBoundsPivot ? pivot - Vector3.Transform(pivot * scale, rotation) : Vector3.Zero;
        Vector3 translation = placementShift + compensation + offset.Metres;
        if (!Finite(translation)) throw Invalid();
        int parentIndex = nodes.Count;
        var parent = new JsonObject
        {
            ["rotation"] = new JsonArray(rotation.X, rotation.Y, rotation.Z, rotation.W),
            ["children"] = roots.DeepClone()
        };
        if (scale != Vector3.One) parent["scale"] = new JsonArray(scale.X, scale.Y, scale.Z);
        if (groundModel || useBoundsPivot || centerXZ || !offset.IsIdentity)
            parent["translation"] = new JsonArray(translation.X, translation.Y, translation.Z);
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
        Vector3 beforeMin = original.Positions[0], beforeMax = beforeMin;
        Vector3 afterMin = revised.Positions[0], afterMax = afterMin;
        for (int i = 0; i < original.VertexCount; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            Vector3 from = original.Positions[i], to = revised.Positions[i];
            Vector3 expected = Vector3.Transform(from * scale, rotation) + translation;
            if (useBoundsPivot)
            {
                // Check against pivot-relative geometry, not only the parent
                // matrix that we just wrote. Large world coordinates must not
                // hide a placement or precision loss on an individual axis.
                expected = AroundPivot(from) + offset.Metres;
                if (!PreservesPivotAxis(expected.X, to.X, pivot.X)
                    || !PreservesPivotAxis(expected.Y, to.Y, pivot.Y)
                    || !PreservesPivotAxis(expected.Z, to.Z, pivot.Z))
                    throw Invalid();
            }
            if (!Finite(from) || !Finite(expected) || !Finite(to)) throw Invalid();
            double toleranceSquared = Math.Max(1e-12,
                Math.Max(DistanceSquared(from, Vector3.Zero), DistanceSquared(expected, Vector3.Zero)) * 4e-12);
            if (DistanceSquared(expected, to) > toleranceSquared) throw Invalid();
            // The new placement promises each lateral coordinate independently.
            // A large vertical coordinate cannot mask a sideways deviation.
            if (keepGroundXZ && (!SameLateralAxis(expected.X, to.X) || !SameLateralAxis(expected.Z, to.Z)))
                throw Invalid();
            if (centerXZ && (!WithinPlacementTolerance(to.X, expected.X)
                || !WithinPlacementTolerance(to.Y, expected.Y) || !WithinPlacementTolerance(to.Z, expected.Z)))
                throw Invalid();
            if (!offset.IsIdentity)
            {
                // Very large imported coordinates can round small moves away in glTF floats.
                // Verify each requested axis separately against the unshifted model.
                Vector3 unshifted = useBoundsPivot ? AroundPivot(from)
                    : Vector3.Transform(from * scale, rotation) + placementShift;
                if (!PreservesDisplacement(unshifted.X, to.X, offset.X) ||
                    !PreservesDisplacement(unshifted.Y, to.Y, offset.Y) ||
                    !PreservesDisplacement(unshifted.Z, to.Z, offset.Z))
                    throw Invalid();
            }
            if (DistanceSquared(from, to) > toleranceSquared || (!offset.IsIdentity && from != to)) changed = true;
            beforeMin = Vector3.Min(beforeMin, from); beforeMax = Vector3.Max(beforeMax, from);
            afterMin = Vector3.Min(afterMin, to); afterMax = Vector3.Max(afterMax, to);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!changed) throw Invalid();
        if (useBoundsPivot || targetSize.HasValue || centerXZ || groundModel || exactAxisSizes.HasValue)
        {
            (beforeMin, beforeMax) = indexedBefore;
            (afterMin, afterMax) = IndexedBounds(revised, cancellationToken);
        }
        if (groundModel &&
            (!WithinPlacementTolerance(afterMin.Y, offset.Y / 1000d)
            || (keepGroundXZ
                ? !WithinPlacementTolerance(afterMin.X, (double)placementBounds.Min.X + offset.X / 1000d)
                    || !WithinPlacementTolerance(afterMax.X, (double)placementBounds.Max.X + offset.X / 1000d)
                    || !WithinPlacementTolerance(afterMin.Z, (double)placementBounds.Min.Z + offset.Z / 1000d)
                    || !WithinPlacementTolerance(afterMax.Z, (double)placementBounds.Max.Z + offset.Z / 1000d)
                : !WithinPlacementTolerance(((double)afterMin.X + afterMax.X) / 2, offset.X / 1000d)
                    || !WithinPlacementTolerance(((double)afterMin.Z + afterMax.Z) / 2, offset.Z / 1000d))
            || !WithinPlacementTolerance((double)afterMax.X - afterMin.X, (double)placementBounds.Max.X - placementBounds.Min.X)
            || !WithinPlacementTolerance((double)afterMax.Y - afterMin.Y, (double)placementBounds.Max.Y - placementBounds.Min.Y)
            || !WithinPlacementTolerance((double)afterMax.Z - afterMin.Z, (double)placementBounds.Max.Z - placementBounds.Min.Z)))
            throw Invalid();
        if (centerXZ &&
            (!WithinPlacementTolerance(((double)afterMin.X + afterMax.X) / 2, offset.X / 1000d)
            || !WithinPlacementTolerance(((double)afterMin.Z + afterMax.Z) / 2, offset.Z / 1000d)
            || !WithinPlacementTolerance(afterMin.Y, (double)placementBounds.Min.Y + offset.Y / 1000d)
            || !WithinPlacementTolerance(afterMax.Y, (double)placementBounds.Max.Y + offset.Y / 1000d)
            || !WithinPlacementTolerance((double)afterMax.X - afterMin.X, (double)placementBounds.Max.X - placementBounds.Min.X)
            || !WithinPlacementTolerance((double)afterMax.Z - afterMin.Z, (double)placementBounds.Max.Z - placementBounds.Min.Z)))
            throw Invalid();
        if (targetSize is { } verified)
        {
            double tolerance = verified.VerificationToleranceMetres;
            if (Math.Abs(MeasureExtent((afterMin, afterMax), verified.Axis) - verified.Metres) > tolerance
                || !ExtentMatches(rotatedBounds.Min.X, rotatedBounds.Max.X, afterMin.X, afterMax.X, tolerance)
                || !ExtentMatches(rotatedBounds.Min.Y, rotatedBounds.Max.Y, afterMin.Y, afterMax.Y, tolerance)
                || !ExtentMatches(rotatedBounds.Min.Z, rotatedBounds.Max.Z, afterMin.Z, afterMax.Z, tolerance))
                throw Invalid();
        }
        if (exactAxisSizes is { } verifiedAxes
            && !(AxisMeetsTarget(verifiedAxes.X) && AxisMeetsTarget(verifiedAxes.Y) && AxisMeetsTarget(verifiedAxes.Z)))
            throw Invalid();
        placement = new(beforeMin, beforeMax, afterMin, afterMax);
        return output;

        bool AxisMeetsTarget(LocalGlbTargetSize axis) =>
            Math.Abs(MeasureExtent((afterMin, afterMax), axis.Axis) - axis.Metres) <= axis.VerificationToleranceMetres;
        Vector3 AroundPivot(Vector3 from) => Vector3.Transform((from - pivot) * scale, rotation) + pivot;
        bool ExtentMatches(float min, float max, float savedMin, float savedMax, double tolerance) =>
            Math.Abs(((double)max - min) * scale.X - ((double)savedMax - savedMin)) <= tolerance;
    }

    private static (Vector3 Min, Vector3 Max) IndexedBounds(GlbMeshData mesh, CancellationToken ct,
        Quaternion? rotation = null, Vector3? worldScale = null)
    {
        if (mesh.TriangleIndices.Length == 0) throw Invalid();
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        Vector3 origin = mesh.Positions[mesh.TriangleIndices[0]];
        for (int i = 0; i < mesh.TriangleIndices.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            Vector3 position = mesh.Positions[mesh.TriangleIndices[i]];
            // Extents are translation-invariant. Rotating relative to one referenced
            // position avoids avoidable precision loss from an off-origin scene.
            if (rotation is { } q)
                position = worldScale is { } scale
                    ? Vector3.Transform(position * scale, q)
                    : Vector3.Transform(position - origin, q);
            if (!Finite(position)) throw Invalid();
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }
        return (min, max);
    }

    private static bool WithinPlacementTolerance(double actual, double expected) =>
        Math.Abs(actual - expected) <= 0.00025d;

    private static double MeasureExtent((Vector3 Min, Vector3 Max) bounds, LocalGlbTargetAxis axis) => axis switch
    {
        LocalGlbTargetAxis.X => (double)bounds.Max.X - bounds.Min.X,
        LocalGlbTargetAxis.Y => (double)bounds.Max.Y - bounds.Min.Y,
        LocalGlbTargetAxis.Z => (double)bounds.Max.Z - bounds.Min.Z,
        LocalGlbTargetAxis.Longest => Math.Max((double)bounds.Max.X - bounds.Min.X,
            Math.Max((double)bounds.Max.Y - bounds.Min.Y, (double)bounds.Max.Z - bounds.Min.Z)),
        _ => throw Invalid()
    };

    private static Vector3 Midpoint(Vector3 min, Vector3 max) => new(
        (float)(((double)min.X + max.X) / 2),
        (float)(((double)min.Y + max.Y) / 2),
        (float)(((double)min.Z + max.Z) / 2));

    private static bool PreservesPivotAxis(float expected, float actual, float pivot) =>
        Math.Abs((double)expected - actual) <= Math.Max(0.00025d, Math.Abs((double)expected - pivot) * 0.000002d);

    private static bool PreservesDisplacement(float before, float after, int millimetres) =>
        millimetres == 0 || Math.Abs((double)after - before - millimetres / 1000d) <= 0.00025d;

    private static bool SameLateralAxis(float expected, float actual) =>
        Math.Abs((double)actual - expected) <= Math.Max(0.000001d, Math.Abs((double)expected) * 0.000002d);

    private static bool Finite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static double DistanceSquared(Vector3 a, Vector3 b)
    {
        double x = (double)a.X - b.X, y = (double)a.Y - b.Y, z = (double)a.Z - b.Z;
        return x * x + y * y + z * z;
    }

    private static InvalidDataException Invalid() => new("This GLB transform is unsupported or could not be verified.");
}
