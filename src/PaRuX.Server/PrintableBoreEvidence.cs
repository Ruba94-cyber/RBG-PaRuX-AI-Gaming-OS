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

    // Orthogonal samples of the exact emitted mesh, not a physical fit claim.
    internal static bool ObservesReferenceStandRefit(PrintableMesh before, PrintableMesh after,
        PrintablePart stock, PrintablePart oldLip, PrintablePart newLip, double scale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(scale) || scale < 1 || !(Math.Abs(oldLip.Y - newLip.Y) >= 0.09)
            || !PreservesExteriorBounds(before, after, ct)) return false;

        double oldEdge = oldLip.Y + oldLip.Depth / 2, newEdge = newLip.Y + newLip.Depth / 2;
        // For a large change the lips can be disjoint; halfway between
        // their inner edges would then hit neither lip. Stay safely inside
        // the nearer lip while still comparing a shared location.
        double witness = Math.Max(oldEdge, newEdge) - Math.Min(Math.Abs(oldEdge - newEdge) / 2, oldLip.Depth / 2);
        var samples = new List<Vector2>();
        foreach (double x in new[] { -oldLip.Width / 4, 0.113, oldLip.Width / 4 })
        {
            // Fixed backrest and base, original/revised inward lip boundaries,
            // and the precise point where the two openings differ.
            foreach (double y in new[] { 9.137, 28.173, oldEdge - 0.30, oldEdge + 0.30,
                newEdge - 0.30, newEdge + 0.30, witness })
                samples.Add(new Vector2((float)x, (float)y) - before.WorldCenter);
        }

        double[] a = HighestSurface(before, samples, ct), b = HighestSurface(after, samples, ct);
        double baseTop = (stock.Z + stock.Height) * scale, lipTop = (oldLip.Z + oldLip.Height) * scale;
        if (!(lipTop > baseTop + 1)) return false;
        for (int i = 0; i < samples.Count; i += 7)
        {
            if (!(a[i] > lipTop + 1) || !Near(a[i], b[i]) || !Near(a[i + 1], baseTop) || !Near(b[i + 1], baseTop)
                || !Near(a[i + 2], lipTop) || !Near(a[i + 3], baseTop)
                || !Near(b[i + 4], lipTop) || !Near(b[i + 5], baseTop))
                return false;

            // When the lip moves away from the backrest, this exact witness
            // changes from lip material to floor, and vice versa.
            if (!Near(a[i + 6], newEdge < oldEdge ? lipTop : baseTop)
                || !Near(b[i + 6], newEdge < oldEdge ? baseTop : lipTop))
                return false;
        }
        return true;

        static bool Near(double x, double y) => Math.Abs(x - y) <= .15;
    }

    // Check both sides in the serialized mesh, independently of rounded
    // response dimensions. These are geometric samples, not a physical fit test.
    internal static bool ObservesReferenceStandWidth(PrintableMesh before, PrintableMesh after,
        IReadOnlyList<PrintablePart> oldParts, IReadOnlyList<PrintablePart> newParts, double scale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (oldParts.Count != 3 || newParts.Count != 3 || !double.IsFinite(scale) || scale < 1
            || before.WorldCenter != after.WorldCenter || before.WorldCenter.X != 0
            || oldParts[1].Width == newParts[1].Width) return false;
        for (int i = 0; i < oldParts.Count; i++)
            if ((oldParts[i] with { Width = newParts[i].Width }) != newParts[i]) return false;

        var (oldMin, oldMax) = Bounds(before, ct);
        var (newMin, newMax) = Bounds(after, ct);
        if (!NearX(oldMin.X, -oldParts[0].Width / 2) || !NearX(oldMax.X, oldParts[0].Width / 2)
            || !NearX(newMin.X, -newParts[0].Width / 2) || !NearX(newMax.X, newParts[0].Width / 2)
            || oldMin.Y != newMin.Y || oldMax.Y != newMax.Y || oldMin.Z != 0 || newMin.Z != 0 || !Near(oldMax.Z, newMax.Z))
            return false;

        double stockTop = (oldParts[0].Z + oldParts[0].Height) * scale;
        double lipTop = (oldParts[2].Z + oldParts[2].Height) * scale;
        double lipY = oldParts[2].Y + 0.137;
        double innerLip = oldParts[2].Y + oldParts[2].Depth / 2;
        double[] planes = [28.173, 9.137, lipY, innerLip - 0.30, innerLip + 0.30];
        List<Vector2> points = [];
        foreach (double y in planes) points.Add(Point(0.113, y));
        // At the halfway point of the old and new side boundaries, each
        // width-specific material strip must change on *both* left and right.
        // Include a point within both prior widths to anchor the surface.
        for (int i = 0; i < 3; i++)
        {
            double mid = (oldParts[i].Width + newParts[i].Width) / 4;
            points.Add(Point(-mid, planes[i]));
            points.Add(Point(mid, planes[i]));
        }

        double[] a = HighestSurface(before, points, ct), b = HighestSurface(after, points, ct);
        if (!(a[1] > lipTop + 1) || !Near(a[0], stockTop) || !Near(a[2], lipTop)
            || !Near(a[3], lipTop) || !Near(a[4], stockTop)) return false;
        for (int i = 0; i < planes.Length; i++)
            if (!Near(a[i], b[i])) return false;

        for (int part = 0; part < 3; part++)
        {
            bool grows = newParts[part].Width > oldParts[part].Width;
            // Width changes the mesher sampling pitch. Side facets close to the
            // boundary need not reach the full center height. Independently
            // distinguish each raised surface from its floor/absence at a
            // fixed half-height threshold; the exact bed/base edges and center
            // height samples have tighter checks above.
            double split = part == 0 ? stockTop / 2 : (stockTop + a[part]) / 2;
            for (int index = planes.Length + 2 * part; index < planes.Length + 2 * part + 2; index++)
            {
                double high = grows ? b[index] : a[index], low = grows ? a[index] : b[index];
                if (!double.IsFinite(high) || !(high > split) || !(low < split)) return false;
                if (part == 0 && !double.IsNegativeInfinity(low)) return false;
            }
        }
        return true;

        Vector2 Point(double x, double y) => new Vector2((float)x, (float)y) - before.WorldCenter;
        static bool NearX(double observed, double expected) => Math.Abs(observed - expected) <= .01;
        // Absolute bound on the resampled top and retained inner surfaces, not
        // physical fit or permission to change recipe Z/Y coordinates.
        static bool Near(double observed, double expected) => observed == expected || Math.Abs(observed - expected) <= .15;
    }

    private static double[] HighestSurface(PrintableMesh mesh, List<Vector2> points, CancellationToken ct)
    {
        var result = new double[points.Count];
        Array.Fill(result, double.NegativeInfinity);
        for (int i = 0; i < mesh.Triangles; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            int offset = 84 + 50 * i + 12;
            Vector3 a = Vertex(offset), b = Vertex(offset + 12), c = Vertex(offset + 24);
            double ux = b.X - a.X, uy = b.Y - a.Y, vx = c.X - a.X, vy = c.Y - a.Y;
            double area = ux * vy - uy * vx;
            if (Math.Abs(area) < 1e-8) continue;
            for (int p = 0; p < points.Count; p++)
            {
                double x = points[p].X - a.X, y = points[p].Y - a.Y;
                double u = (x * vy - y * vx) / area, v = (ux * y - uy * x) / area;
                if (u < 0 || v < 0 || u + v > 1) continue;
                result[p] = Math.Max(result[p], a.Z + u * (b.Z - a.Z) + v * (c.Z - a.Z));
            }
        }
        return result;

        Vector3 Vertex(int offset) => new(BinaryPrimitives.ReadSingleLittleEndian(mesh.Stl.AsSpan(offset, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(mesh.Stl.AsSpan(offset + 4, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(mesh.Stl.AsSpan(offset + 8, 4)));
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
