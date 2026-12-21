using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Server;

namespace PaRuX.UITests.Infrastructure;

/// <summary>Checks an exact binary STL sample, not the intended design or printer fitness.</summary>
internal static class PrintableStlAcceptance
{
    private const int Prefix = 84;
    private const int TriangleBytes = 50;
    private const int MaximumTriangles = 40_000;
    internal const int MaximumBytes = Prefix + TriangleBytes * MaximumTriangles;

    internal static string? CheckClosedSolid(ReadOnlySpan<byte> bytes) =>
        ReadClosedSolid(bytes, out _);

    private static string? ReadClosedSolid(ReadOnlySpan<byte> bytes, out Vector3[]? solid)
    {
        solid = null;
        if (bytes.Length is < Prefix or > MaximumBytes)
            return "The STL byte length is outside the acceptance range.";
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes[80..]);
        if (count is < 4 or > MaximumTriangles || bytes.Length != Prefix + (long)TriangleBytes * count)
            return "The STL does not contain its declared bounded, nonempty triangle set.";

        var vertices = new Vector3[(int)count * 3];
        var triangles = new (int A, int B, int C)[(int)count];
        for (int face = 0; face < triangles.Length; face++)
        {
            int index = face * 3;
            for (int vertex = 0; vertex < 3; vertex++)
            {
                var point = bytes.Slice(Prefix + face * TriangleBytes + 12 + vertex * 12, 12);
                float x = BinaryPrimitives.ReadSingleLittleEndian(point);
                float y = BinaryPrimitives.ReadSingleLittleEndian(point[4..]);
                float z = BinaryPrimitives.ReadSingleLittleEndian(point[8..]);
                if (!WithinRange(x) || !WithinRange(y) || !WithinRange(z))
                    return "An STL vertex is non-finite or outside the printable coordinate range.";
                vertices[index + vertex] = new(x, y, z);
            }
            triangles[face] = (index, index + 1, index + 2);
        }

        string? error = PrintableStlTopology.Validate(vertices, triangles, Vector3.Zero, CancellationToken.None);
        if (error is null) solid = vertices;
        return error;

        static bool WithinRange(float coordinate) => float.IsFinite(coordinate) && Math.Abs(coordinate) <= 400;
    }

    // This verifies the geometry of only the named reference fixtures. The result
    // says nothing about fit, strength, slicer support or suitability for printing.
    internal static string? CheckReferenceRevision(ReadOnlySpan<byte> original, ReadOnlySpan<byte> revision, bool cableClip)
    {
        if (original.SequenceEqual(revision)) return "The follow-up did not produce different STL bytes.";
        if (ReadClosedSolid(original, out Vector3[]? before) is { } beforeError) return "Original: " + beforeError;
        if (ReadClosedSolid(revision, out Vector3[]? after) is { } afterError) return "Revision: " + afterError;
        var a = Measure(before!);
        var b = Measure(after!);
        if (Math.Abs(a.MinZ) > 0.001f || Math.Abs(b.MinZ) > 0.001f || a.BedArea < 20 || b.BedArea < 20)
            return "The exact outputs do not both have a flat, downward bed-contact patch at Z=0.";

        if (cableClip)
        {
            // The test requests a 5 mm nominal cable and then explicitly refits to 8 mm.
            if (!Near(a.Size, new(11.6f, 12, 11.6f)) || !Near(b.Size, new(14.6f, 12, 14.6f)))
                return "Clip extents do not match the reviewed 5 mm / 8 mm reference and refit.";
            // A sample 3.4 mm off the channel center was stock in the first
            // model and must lie in the new channel. Sample another point in
            // the new wall. Neither is a measurement of physical clearance.
            if (ThroughRay(before!, new Vector2(3.4f, 5.85f), alongY: true)
                || !ThroughRay(after!, new Vector2(3.4f, 7.35f), alongY: true)
                || ThroughRay(after!, new Vector2(5.5f, 7.35f), alongY: true))
                return "The clip refit did not preserve the expected sampled channel and wall geometry.";
            return null;
        }

        // Tilted phone stand: width 72 + 10, depth 78, backrest upper edge
        // 3 + 60*cos(20°) + 5*sin(20°). The placed bore cannot change extents.
        float standHeight = 3 + 60 * MathF.Cos(MathF.PI / 9) + 5 * MathF.Sin(MathF.PI / 9);
        if (!Near(a.Size, new(82, 78, standHeight)) || !Near(b.Size, a.Size))
            return "Phone stand extents changed or do not match the reviewed reference.";
        // The compound shell may cross the same ray several times. An open
        // bore must have no intersection, not merely an even intersection count.
        Vector2 center = new(0, -25);
        foreach (var direction in new[] { Vector2.UnitX, -Vector2.UnitX, Vector2.UnitY, -Vector2.UnitY })
        {
            Vector2 inner = center + direction * 2.2f + new Vector2(.03f, .04f);
            Vector2 outer = center + direction * 2.9f + new Vector2(.03f, .04f);
            if (ThroughRay(before!, inner) || !ThroughRay(after!, inner) || ThroughRay(after!, outer))
                return "The exact 5 mm bore did not remove the sampled stock while retaining its surrounding wall.";
        }
        return null;

        static bool Near(Vector3 left, Vector3 right) =>
            Math.Abs(left.X - right.X) <= .15f && Math.Abs(left.Y - right.Y) <= .15f && Math.Abs(left.Z - right.Z) <= .15f;
    }

    // Independent check of emitted triangles for the retained-hole width
    // scenario; recipe fields are not evidence of a surviving opening.
    internal static string? CheckStandWidthWithHoles(ReadOnlySpan<byte> original, ReadOnlySpan<byte> revision,
        float originalWidth, float newWidth, IReadOnlyList<(Vector2 Center, float Diameter)> holes)
    {
        if (original.SequenceEqual(revision)) return "The follow-up did not produce different STL bytes.";
        if (ReadClosedSolid(original, out Vector3[]? before) is { } beforeError) return "Original: " + beforeError;
        if (ReadClosedSolid(revision, out Vector3[]? after) is { } afterError) return "Revision: " + afterError;
        var a = Measure(before!);
        var b = Measure(after!);
        if (Math.Abs(a.MinZ) > .001f || Math.Abs(b.MinZ) > .001f || a.BedArea < 20 || b.BedArea < 20
            || Math.Abs(a.Size.X - originalWidth) > .01f || Math.Abs(b.Size.X - newWidth) > .01f
            || Math.Abs(a.Size.Y - b.Size.Y) > .01f || Math.Abs(a.Size.Z - b.Size.Z) > .15f)
            return "The separate revision changed an unrequested dimension or did not retain the flat base.";
        foreach (var (center, diameter) in holes)
            foreach (var direction in new[] { Vector2.UnitX, -Vector2.UnitX, Vector2.UnitY, -Vector2.UnitY })
            {
                var jitter = new Vector2(.03f, .04f);
                Vector2 inside = center + direction * (diameter * .5f - .3f) + jitter;
                Vector2 outside = center + direction * (diameter * .5f + .4f) + jitter;
                if (!ThroughRay(before!, inside) || !ThroughRay(after!, inside)
                    || ThroughRay(before!, outside) || ThroughRay(after!, outside))
                    return "A retained hole no longer matches the original opening and surrounding stock at the same position.";
            }
        return null;
    }

    private static (Vector3 Size, float MinZ, double BedArea) Measure(Vector3[] vertices)
    {
        Vector3 min = vertices[0], max = vertices[0];
        double bedArea = 0;
        for (int i = 0; i < vertices.Length; i += 3)
        {
            Vector3 a = vertices[i], b = vertices[i + 1], c = vertices[i + 2];
            min = Vector3.Min(min, Vector3.Min(a, Vector3.Min(b, c)));
            max = Vector3.Max(max, Vector3.Max(a, Vector3.Max(b, c)));
            if (Math.Abs(a.Z) <= .001f && Math.Abs(b.Z) <= .001f && Math.Abs(c.Z) <= .001f)
                bedArea -= Math.Min(0, Cross(new(b.X - a.X, b.Y - a.Y), new(c.X - a.X, c.Y - a.Y))) / 2;
        }
        return (max - min, min.Z, bedArea);
    }

    private static bool ThroughRay(Vector3[] vertices, Vector2 point, bool alongY = false)
    {
        for (int i = 0; i < vertices.Length; i += 3)
        {
            Vector2 a = Project(vertices[i]), b = Project(vertices[i + 1]), c = Project(vertices[i + 2]);
            double area = Cross(b - a, c - a);
            if (Math.Abs(area) < 1e-8) continue;
            double ab = Cross(b - a, point - a), bc = Cross(c - b, point - b), ca = Cross(a - c, point - c);
            if (area > 0 ? ab >= 0 && bc >= 0 && ca >= 0 : ab <= 0 && bc <= 0 && ca <= 0)
                return false;
        }
        return true;

        Vector2 Project(Vector3 v) => new(v.X, alongY ? v.Z : v.Y);
    }

    private static double Cross(Vector2 a, Vector2 b) => (double)a.X * b.Y - (double)a.Y * b.X;
}
