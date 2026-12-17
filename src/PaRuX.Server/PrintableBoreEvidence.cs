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

        // A 0.35 mm radial band at eight angles checks more than removed volume.
        // In particular, an oblique elliptical opening can match every cardinal ray.
        // The further-out cardinal ring still checks the surrounding material.
        float inside = (float)(radius - 0.35), outside = (float)(radius + 0.35), wall = (float)(radius + 1);
        const float diagonal = 0.70710678118f;
        float innerDiagonal = inside * diagonal, outerDiagonal = outside * diagonal;
        Vector2 jitter = new(0.027f, -0.019f);
        const int openingRayCount = 9;
        Vector2[] rays =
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
        Vector2 relative = boreCenter - before.WorldCenter;
        for (int i = 0; i < rays.Length; i++) rays[i] += relative;
        bool[] original = Hits(before.Stl, rays, ct);
        // Keep ray positions fixed in the world: each final mesh normalizes XY to its own bounding center.
        Vector2 delta = before.WorldCenter - after.WorldCenter;
        for (int i = 0; i < rays.Length; i++) rays[i] += delta;
        bool[] revised = Hits(after.Stl, rays, ct);
        return original.All(hit => hit) && !revised.Take(openingRayCount).Any(hit => hit) && revised.Skip(openingRayCount).All(hit => hit);
    }

    private static bool[] Hits(byte[] stl, Vector2[] points, CancellationToken ct)
    {
        var result = new bool[points.Length];
        int faces = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        for (int i = 0; i < faces; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            int offset = 84 + 50 * i + 12;
            Vector2 a = ReadXY(offset), b = ReadXY(offset + 12), c = ReadXY(offset + 24);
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

        Vector2 ReadXY(int offset) => new(BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset + 4, 4)));
        static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;
    }
}
