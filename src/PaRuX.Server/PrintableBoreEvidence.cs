using System.Buffers.Binary;
using System.Numerics;

namespace PaRuX.Server;

/// <summary>Checks an emitted bore as well as the planned CSG. This samples representative
/// vertical rays; it is not a continuous clearance or dimensional certification.</summary>
internal static class PrintableBoreEvidence
{
    internal static bool Confirms(PrintableMesh before, PrintableMesh after, double diameter, double thickness, CancellationToken ct) =>
        Confirms(before, after, before.WorldCenter, diameter, thickness, ct);

    internal static bool Confirms(PrintableMesh before, PrintableMesh after, Vector2 boreCenter,
        double diameter, double thickness, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(diameter) || diameter is < 4 or > 20 || !double.IsFinite(thickness) || thickness <= 0
            || !float.IsFinite(boreCenter.X) || !float.IsFinite(boreCenter.Y))
            return false;
        if (Math.Abs(before.WidthMm - after.WidthMm) > 0.2 || Math.Abs(before.DepthMm - after.DepthMm) > 0.2 ||
            Math.Abs(before.HeightMm - after.HeightMm) > 0.2 ||
            Vector2.DistanceSquared(before.WorldCenter, after.WorldCenter) > 0.01f) return false;

        double radius = diameter * 0.5;
        double expected = Math.PI * radius * radius * thickness;
        double removed = before.VolumeMm3 - after.VolumeMm3;
        if (!double.IsFinite(removed) || removed < expected * 0.75 || removed > expected * 1.25) return false;

        Vector2[] rays = VerticalOpeningRays(radius);
        Vector2 relative = boreCenter - before.WorldCenter;
        for (int i = 0; i < rays.Length; i++) rays[i] += relative;
        bool[] original = Hits(before.Stl, rays, ct);
        // Keep ray positions fixed in the world: each final mesh normalizes XY to its own bounding center.
        Vector2 delta = before.WorldCenter - after.WorldCenter;
        for (int i = 0; i < rays.Length; i++) rays[i] += delta;
        bool[] revised = Hits(after.Stl, rays, ct);
        return original.All(hit => hit) && !revised.Take(OpeningRayCount).Any(hit => hit) && revised.Skip(OpeningRayCount).All(hit => hit);
    }

    private const int OpeningRayCount = 9;

    private static Vector2[] VerticalOpeningRays(double radius)
    {
        // A 0.35 mm radial band at eight angles checks more than removed volume.
        // In particular, an oblique elliptical opening can match every cardinal ray.
        // The further-out cardinal ring still checks the surrounding material.
        float inside = (float)(radius - 0.35), outside = (float)(radius + 0.35), wall = (float)(radius + 1);
        const float diagonal = 0.70710678118f;
        float innerDiagonal = inside * diagonal, outerDiagonal = outside * diagonal;
        Vector2 jitter = new(0.027f, -0.019f);
        return
        [
            new(0.113f, 0.071f), new(inside, 0.043f), new(-inside, 0.071f),
            new(0.071f, inside), new(0.043f, -inside),
            new Vector2(innerDiagonal, innerDiagonal) + jitter, new Vector2(-innerDiagonal, innerDiagonal) + jitter,
            new Vector2(innerDiagonal, -innerDiagonal) + jitter, new Vector2(-innerDiagonal, -innerDiagonal) + jitter,
            new(outside, 0.043f), new(-outside, 0.071f), new(0.071f, outside), new(0.043f, -outside),
            new Vector2(outerDiagonal, outerDiagonal) + jitter, new Vector2(-outerDiagonal, outerDiagonal) + jitter,
            new Vector2(outerDiagonal, -outerDiagonal) + jitter, new Vector2(-outerDiagonal, -outerDiagonal) + jitter,
            new(wall, 0.113f), new(-wall, 0.113f), new(0.113f, wall), new(0.113f, -wall)
        ];
    }

    /// <summary>Rechecks samples around every unchanged earlier bore on each serialized mesh.
    /// The caller has already validated each cutter and the common exterior frame.</summary>
    internal static bool PreservesEarlierBores(PrintableMesh before, PrintableMesh after,
        ReadOnlySpan<PrintablePart> earlier, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (before.WorldCenter != after.WorldCenter) return false;
        foreach (var part in earlier)
        {
            ct.ThrowIfCancellationRequested();
            Vector2[] rays = VerticalOpeningRays(part.Width * 0.5);
            Vector2 center = new Vector2((float)part.X, (float)part.Y) - before.WorldCenter;
            for (int i = 0; i < rays.Length; i++) rays[i] += center;
            if (!HasOpening(before, rays) || !HasOpening(after, rays)) return false;
        }
        return true;

        bool HasOpening(PrintableMesh mesh, Vector2[] rays)
        {
            bool[] hit = Hits(mesh.Stl, rays, ct);
            return !hit.Take(OpeningRayCount).Any(found => found) && hit.Skip(OpeningRayCount).All(found => found);
        }
    }

    // Peer-reviewed clip recipes have one box, one Y-axis channel and one
    // top slot. Independently interrogate the serialized mesh down Y (not
    // the vertical Z ray used for an added through hole). This is sampled
    // shape evidence, not an assurance of insertion force or print strength.
    internal static bool ConfirmsReferenceClip(PrintableMesh mesh, PrintablePart[] parts, double scale, CancellationToken ct)
    {
        if (parts is not [var stock, var channel, var slot] || !double.IsFinite(scale) || scale < 1) return false;
        var (min, max) = Bounds(mesh, ct);
        const double extentTolerance = 0.075;
        if (min.Z != 0
            || Math.Abs((double)max.X - min.X - stock.Width) > extentTolerance
            || Math.Abs((double)max.Y - min.Y - stock.Depth) > extentTolerance
            || Math.Abs((double)max.Z - stock.Height * scale) > extentTolerance
            || Math.Abs(mesh.WorldCenter.X) > extentTolerance || Math.Abs(mesh.WorldCenter.Y) > extentTolerance)
            return false;

        const double margin = 0.38;
        double radius = channel.Width / 2, middle = channel.Z + channel.Height / 2;
        double inner = radius - margin, outer = radius + margin;
        double diagonalIn = inner / Math.Sqrt(2), diagonalOut = outer / Math.Sqrt(2);
        double slotHalf = slot.Width / 2, slotNearTop = stock.Height - 0.7;
        Vector2 At(double x, double z) => new((float)x - mesh.WorldCenter.X, (float)(z * scale));
        Vector2[] rays =
        [
            // Void along the complete depth of the clip.
            At(0.047, middle + 0.061), At(inner, middle - 0.071), At(-inner, middle - 0.093),
            At(diagonalIn, middle - diagonalIn), At(-diagonalIn, middle - diagonalIn),
            At(slotHalf - margin, slotNearTop), At(-slotHalf + margin, slotNearTop), At(0.031, slotNearTop),
            // Both outer walls, lower circular boundary and bed still contain stock.
            At(outer, middle - 0.061), At(-outer, middle - 0.093),
            At(diagonalOut, middle - diagonalOut), At(-diagonalOut, middle - diagonalOut),
            At(slotHalf + margin, slotNearTop), At(-slotHalf - margin, slotNearTop), At(0.052, 1)
        ];
        bool[] hits = Hits(mesh.Stl, rays, ct, alongY: true);
        return !hits.Take(8).Any(hit => hit) && hits.Skip(8).All(hit => hit);
    }

    internal static bool ObservesReferenceClipRefit(PrintableMesh before, PrintablePart[] prior,
        PrintableMesh after, PrintablePart[] next, double scale, CancellationToken ct)
    {
        if (prior is not [_, var oldChannel, var oldSlot] || next is not [_, var newChannel, var newSlot]
            || oldChannel.Width == newChannel.Width) return false;
        // Test a point between the old and new boundary on each side.
        // Tolerance checks alone could otherwise accept the old opening for
        // a small change. These samples must switch as the requested fit moves.
        double bore = (oldChannel.Width + newChannel.Width) / 4;
        double slot = (oldSlot.Width + newSlot.Width) / 4;
        bool grew = newChannel.Width > oldChannel.Width;
        return Observes(before, prior, expectedStock: grew) && Observes(after, next, expectedStock: !grew);

        bool Observes(PrintableMesh mesh, PrintablePart[] recipe, bool expectedStock)
        {
            double channelZ = (recipe[1].Z + recipe[1].Height / 2 - 0.017) * scale;
            double slotZ = (recipe[0].Height - 0.7) * scale;
            Vector2 Point(double x, double z) => new((float)x - mesh.WorldCenter.X, (float)z);
            Vector2[] rays = [Point(bore, channelZ), Point(-bore, channelZ), Point(slot, slotZ), Point(-slot, slotZ)];
            return Hits(mesh.Stl, rays, ct, alongY: true).All(hit => hit == expectedStock);
        }
    }

    internal static bool PreservesExteriorBounds(PrintableMesh before, PrintableMesh after, CancellationToken ct)
    {
        if (before.WorldCenter != after.WorldCenter) return false;
        // The response's rounded dimensions are insufficient for a bound edit.
        // Build already requires a flat bed contact patch in each serialized mesh.
        var (oldMin, oldMax) = Bounds(before, ct);
        var (newMin, newMax) = Bounds(after, ct);
        return oldMin.Z == 0 && oldMin == newMin && oldMax == newMax;
    }

    private static (Vector3 Min, Vector3 Max) Bounds(PrintableMesh mesh, CancellationToken ct)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        for (int face = 0; face < mesh.Triangles; face++)
        {
            if ((face & 1023) == 0) ct.ThrowIfCancellationRequested();
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (1 + vertex);
                Vector3 point = new(BinaryPrimitives.ReadSingleLittleEndian(mesh.Stl.AsSpan(offset, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(mesh.Stl.AsSpan(offset + 4, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(mesh.Stl.AsSpan(offset + 8, 4)));
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
            }
        }
        return (min, max);
    }

    // Vertical rays inside the previously verified opening should now meet material.
    // This is a sampled observation, not a continuous clearance or printability claim.
    internal static bool ObservesMaterialAtFormerOpening(PrintableMesh mesh, Vector2 center,
        double diameter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(diameter) || diameter is < 4 or > 20
            || !float.IsFinite(center.X) || !float.IsFinite(center.Y)) return false;
        Vector2 relative = center - mesh.WorldCenter;
        float inner = (float)(diameter * 0.5 - 0.35);
        Vector2[] rays =
        [
            new(0.113f, 0.071f), new(inner, 0.043f), new(-inner, 0.071f),
            new(0.071f, inner), new(0.043f, -inner)
        ];
        for (int i = 0; i < rays.Length; i++) rays[i] += relative;
        return Hits(mesh.Stl, rays, ct).All(hit => hit);
    }

    private static bool[] Hits(byte[] stl, Vector2[] points, CancellationToken ct, bool alongY = false)
    {
        var result = new bool[points.Length];
        int faces = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        for (int i = 0; i < faces; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            int offset = 84 + 50 * i + 12;
            Vector2 a = ReadPlane(offset), b = ReadPlane(offset + 12), c = ReadPlane(offset + 24);
            float area = Cross(b - a, c - a);
            if (MathF.Abs(area) < 1e-8f) continue;
            for (int p = 0; p < points.Length; p++)
            {
                if (result[p]) continue;
                float ab = Cross(b - a, points[p] - a), bc = Cross(c - b, points[p] - b), ca = Cross(a - c, points[p] - c);
                result[p] = area > 0 ? ab >= 0 && bc >= 0 && ca >= 0 : ab <= 0 && bc <= 0 && ca <= 0;
            }
        }
        return result;

        Vector2 ReadPlane(int offset) => new(BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset + (alongY ? 8 : 4), 4)));
        static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;
    }
}
