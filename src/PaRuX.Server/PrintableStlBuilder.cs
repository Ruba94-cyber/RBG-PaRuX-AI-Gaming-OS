using System.Numerics;

namespace PaRuX.Server;

/// <summary>One solid of a printable object. The box that contains it is Width (X), Depth (Y), Height (Z) in millimetres;
/// X and Y are its centre, Z its underside (the bed is Z=0). Rx, Ry, Rz turn it in degrees about the box centre.</summary>
internal sealed record PrintablePart(string Op, string Shape, double X, double Y, double Z,
    double Width, double Depth, double Height, double Rx = 0, double Ry = 0, double Rz = 0);

/// <summary>A closed mesh ready for a slicer, with the facts the owner needs before printing it.</summary>
internal sealed record PrintableMesh(byte[] Stl, double WidthMm, double DepthMm, double HeightMm, double VolumeCm3,
    int Triangles, bool NeedsSupports, double VolumeMm3, Vector2 WorldCenter, float UnscaledHeightMm);

/// <summary>
/// Turns a list of solids into one watertight STL: "add" parts are united, "cut" parts removed, everything below the bed
/// trimmed. The solids are sampled on a grid and meshed with marching tetrahedra, so the surface is closed by construction.
/// No model-written code runs; the input is numbers only.
/// </summary>
internal static class PrintableStlBuilder
{
    internal const int MaximumParts = 40;
    internal const double MaximumSizeMm = 200;
    internal const double MaximumHeightScale = 4;
    private const float MaximumBedContactZMm = 0.025f;
    private const float MinimumBedContactFlatness = 0.9999f;
    private const double MinimumBedContactAreaMm2 = 20;
    internal static readonly string[] Shapes = ["box", "rounded_box", "cylinder_z", "cylinder_x", "cylinder_y", "sphere"];

    // Six tetrahedra around the cube diagonal 0-7 (corner bits are x, y, z). Neighbouring cubes split shared faces alike.
    private static readonly int[][] Tetrahedra =
        [[0, 1, 3, 7], [0, 3, 2, 7], [0, 2, 6, 7], [0, 6, 4, 7], [0, 4, 5, 7], [0, 5, 1, 7]];

    private sealed class Solid
    {
        public required string Shape;
        public required bool Cut;
        public Vector3 Centre, Half;
        public Quaternion Inverse;
        public Vector3 Min, Max;

        public float Distance(Vector3 point)
        {
            Vector3 p = Vector3.Transform(point - Centre, Inverse);
            switch (Shape)
            {
                case "sphere": return Ellipse((p / Half).Length(), Half);
                case "cylinder_z": return Cylinder(p.X / Half.X, p.Y / Half.Y, MathF.Min(Half.X, Half.Y), MathF.Abs(p.Z) - Half.Z);
                case "cylinder_x": return Cylinder(p.Y / Half.Y, p.Z / Half.Z, MathF.Min(Half.Y, Half.Z), MathF.Abs(p.X) - Half.X);
                case "cylinder_y": return Cylinder(p.X / Half.X, p.Z / Half.Z, MathF.Min(Half.X, Half.Z), MathF.Abs(p.Y) - Half.Y);
                default:
                    float round = Shape == "rounded_box" ? MathF.Min(3f, MathF.Min(Half.X, MathF.Min(Half.Y, Half.Z)) * 0.8f) : 0f;
                    Vector3 q = Vector3.Abs(p) - (Half - new Vector3(round));
                    return Vector3.Max(q, Vector3.Zero).Length() + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0) - round;
            }
        }

        private static float Ellipse(float scaled, Vector3 half) => (scaled - 1) * MathF.Min(half.X, MathF.Min(half.Y, half.Z));

        private static float Cylinder(float u, float v, float radius, float cap) =>
            MathF.Max((MathF.Sqrt(u * u + v * v) - 1) * radius, cap);
    }

    internal enum BuildPhase { PartCoverage, Simplification, Serialization }

    /// <summary>The mesh, or a short reason why these parts do not make one printable object.</summary>
    internal static (PrintableMesh? Mesh, string? Problem) Build(IReadOnlyList<PrintablePart> parts,
        CancellationToken ct = default, double heightScale = 1) => BuildCore(parts, ct, heightScale, null);

    internal static (PrintableMesh? Mesh, string? Problem) BuildForTests(IReadOnlyList<PrintablePart> parts,
        CancellationToken ct, Action<BuildPhase> beforePhase) => BuildCore(parts, ct, 1, beforePhase);

    private static (PrintableMesh? Mesh, string? Problem) BuildCore(IReadOnlyList<PrintablePart> parts,
        CancellationToken ct, double heightScale, Action<BuildPhase>? beforePhase)
    {
        ct.ThrowIfCancellationRequested();
        if (parts is not { Count: > 0 and <= MaximumParts }) return (null, "no parts");
        if (!Within(heightScale, 1, MaximumHeightScale)) return (null, "height scaling is outside the allowed range");
        var solids = new List<Solid>(parts.Count);
        foreach (PrintablePart part in parts)
        {
            if (part is null || part.Op is not ("add" or "cut") || !Shapes.Contains(part.Shape)
                || !Within(part.X, -500, 500) || !Within(part.Y, -500, 500) || !Within(part.Z, -500, 500)
                || !Within(part.Width, 0.5, 500) || !Within(part.Depth, 0.5, 500) || !Within(part.Height, 0.5, 500)
                || !Within(part.Rx, -360, 360) || !Within(part.Ry, -360, 360) || !Within(part.Rz, -360, 360))
                return (null, "a part has values outside the allowed range");
            solids.Add(ToSolid(part));
        }

        Solid[] adds = solids.Where(s => !s.Cut).ToArray(), cuts = solids.Where(s => s.Cut).ToArray();
        if (adds.Length == 0) return (null, "nothing is added");
        Vector3 min = adds.Select(s => s.Min).Aggregate(Vector3.Min), max = adds.Select(s => s.Max).Aggregate(Vector3.Max);
        min.Z = MathF.Max(min.Z, 0);
        Vector3 size = max - min;
        if (size.Z <= 0) return (null, "the object is entirely below the bed");
        if (size.X > MaximumSizeMm + 1 || size.Y > MaximumSizeMm + 1 || size.Z > MaximumSizeMm + 1)
            // The size and the usual cause tell the model how to fix it on the next attempt.
            return (null, FormattableString.Invariant(
                $"the object measures {size.X:0} x {size.Y:0} x {size.Z:0} mm, larger than {MaximumSizeMm} mm on a side; make it smaller, or for a pair or set of identical pieces design only one piece"));

        float step = Math.Clamp(MathF.Max(size.X, MathF.Max(size.Y, size.Z)) / 170f, 0.4f, 1.2f);
        // The odd offset keeps flat faces off the sample points.
        Vector3 origin = min - new Vector3(step * 1.637f);
        int nx = (int)MathF.Ceiling(size.X / step) + 5, ny = (int)MathF.Ceiling(size.Y / step) + 5,
            nz = (int)MathF.Ceiling(size.Z / step) + 5;
        var field = new float[checked(nx * ny * nz)];
        Parallel.For(0, nz, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, k =>
        {
            for (int j = 0; j < ny; j++)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < nx; i++)
                {
                    Vector3 p = origin + new Vector3(i, j, k) * step;
                    float d = float.MaxValue;
                    foreach (Solid s in adds) d = MathF.Min(d, s.Distance(p));
                    foreach (Solid s in cuts) d = MathF.Max(d, -s.Distance(p));
                    d = MathF.Max(d, -p.Z);
                    bool edge = i == 0 || j == 0 || k == 0 || i == nx - 1 || j == ny - 1 || k == nz - 1;
                    field[i + nx * (j + ny * k)] = edge ? MathF.Max(d, step) : d;
                }
            }
        });

        beforePhase?.Invoke(BuildPhase.PartCoverage);
        ct.ThrowIfCancellationRequested();
        // A later shape that the cuts all but erase (a hook post inside its own slot) is a design mistake, not an object.
        for (int a = 1; a < adds.Length; a++)
        {
            long within = 0, left = 0;
            for (int k = 0; k < nz; k++)
            {
                ct.ThrowIfCancellationRequested();
                for (int j = 0; j < ny; j++)
                    for (int i = 0; i < nx; i++)
                    {
                        Vector3 p = origin + new Vector3(i, j, k) * step;
                        if (p.Z <= 0 || adds[a].Distance(p) >= 0) continue;
                        within++;
                        if (field[i + nx * (j + ny * k)] <= 0) left++;
                    }
            }
            ct.ThrowIfCancellationRequested();
            // Without one interior sample above the bed, this addition has
            // no measured coverage. Do not silently export only the base:
            // ask the design loop for a thicker or better placed feature.
            if (within == 0)
                return (null, $"added shape number {a + 1} is too small or too low to resolve on the mesh grid");
            // Compare the exact ratio; truncating within / 10 can hide an entirely erased small feature.
            if (left * 10 < within)
                return (null, $"the cuts remove almost all of added shape number {a + 1}");
        }

        var vertices = new List<Vector3>();
        var triangles = new List<(int A, int B, int C)>();
        var onEdge = new Dictionary<long, int>();
        var corner = new int[8];
        Span<int> inside = stackalloc int[4], outside = stackalloc int[4];

        Vector3 Position(int index) => origin + new Vector3(index % nx, index / nx % ny, index / (nx * ny)) * step;

        int Cross(int a, int b)
        {
            if (a > b) (a, b) = (b, a);
            long key = (long)a * field.Length + b;
            if (onEdge.TryGetValue(key, out int found)) return found;
            float t = Math.Clamp(field[a] / (field[a] - field[b]), 0.02f, 0.98f);
            vertices.Add(Vector3.Lerp(Position(a), Position(b), t));
            return onEdge[key] = vertices.Count - 1;
        }

        // Orientation is decided on the edge midpoints, which never collapse, so the winding is consistent everywhere.
        void Face((int In, int Out) a, (int In, int Out) b, (int In, int Out) c)
        {
            Vector3 ma = Position(a.In) + Position(a.Out), mb = Position(b.In) + Position(b.Out), mc = Position(c.In) + Position(c.Out);
            bool flip = Vector3.Dot(Vector3.Cross(mb - ma, mc - ma), Position(a.Out) - Position(a.In)) < 0;
            int va = Cross(a.In, a.Out), vb = Cross(b.In, b.Out), vc = Cross(c.In, c.Out);
            triangles.Add(flip ? (va, vc, vb) : (va, vb, vc));
        }

        for (int k = 0; k < nz - 1; k++)
        {
            ct.ThrowIfCancellationRequested();
            for (int j = 0; j < ny - 1; j++)
                for (int i = 0; i < nx - 1; i++)
                {
                    int below = 0;
                    for (int c = 0; c < 8; c++)
                    {
                        corner[c] = i + (c & 1) + nx * (j + ((c >> 1) & 1) + ny * (k + ((c >> 2) & 1)));
                        if (field[corner[c]] <= 0) below++;
                    }
                    if (below is 0 or 8) continue;
                    foreach (int[] tet in Tetrahedra)
                    {
                        int n = 0, m = 0;
                        foreach (int c in tet)
                            if (field[corner[c]] <= 0) inside[n++] = corner[c]; else outside[m++] = corner[c];
                        if (n == 1) Face((inside[0], outside[0]), (inside[0], outside[1]), (inside[0], outside[2]));
                        else if (n == 3) Face((inside[0], outside[0]), (inside[1], outside[0]), (inside[2], outside[0]));
                        else if (n == 2)
                        {
                            var a = (inside[0], outside[0]);
                            var b = (inside[0], outside[1]);
                            var c = (inside[1], outside[1]);
                            var d = (inside[1], outside[0]);
                            Face(a, b, c);
                            Face(a, c, d);
                        }
                    }
                    if (triangles.Count > 3_000_000) return (null, "too detailed to mesh");
                }
        }
        return Finish(vertices, triangles, ct, (float)heightScale, beforePhase);
    }

    private static (PrintableMesh?, string?) Finish(List<Vector3> vertices, List<(int A, int B, int C)> triangles,
        CancellationToken ct, float heightScale, Action<BuildPhase>? beforePhase)
    {
        ct.ThrowIfCancellationRequested();
        int work = 0;
        void CheckBatch() { if ((work++ & 1023) == 0) ct.ThrowIfCancellationRequested(); }
        if (triangles.Count == 0) return (null, "nothing is left after the cuts");
        var parent = Enumerable.Range(0, vertices.Count).ToArray();
        int Root(int v)
        {
            while (parent[v] != v) v = parent[v] = parent[parent[v]];
            return v;
        }
        foreach (var (a, b, c) in triangles)
        {
            CheckBatch();
            parent[Root(b)] = Root(a);
            parent[Root(c)] = Root(a);
        }
        var volumes = new Dictionary<int, double>();
        foreach (var (a, b, c) in triangles)
        {
            CheckBatch();
            int root = Root(a);
            volumes[root] = volumes.GetValueOrDefault(root)
                + Vector3.Dot(vertices[a], Vector3.Cross(vertices[b], vertices[c])) / 6.0;
        }
        // Slivers a cubic millimetre or two big are grid noise; a second real body or a sealed cavity is not one object.
        var bodies = new List<KeyValuePair<int, double>>();
        foreach (var body in volumes)
        {
            CheckBatch();
            if (Math.Abs(body.Value) >= 5) bodies.Add(body);
        }
        if (bodies.Count == 0 || bodies.Max(v => v.Value) < 50) return (null, "too small to print");
        if (bodies.Count > 1) return (null, "it falls apart into separate pieces");
        beforePhase?.Invoke(BuildPhase.Simplification);
        ct.ThrowIfCancellationRequested();
        var selected = new List<(int A, int B, int C)>();
        foreach (var triangle in triangles)
        {
            CheckBatch();
            if (Root(triangle.A) == bodies[0].Key) selected.Add(triangle);
        }
        var kept = Simplify(vertices, selected, ct);

        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var (a, b, c) in kept)
        {
            CheckBatch();
            foreach (Vector3 v in new[] { vertices[a], vertices[b], vertices[c] })
            {
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }
        var shift = new Vector3((min.X + max.X) / 2, (min.Y + max.Y) / 2, min.Z);
        Vector3 size = max - min;
        // This is the same bed-shifted float extent as the STL at Z scale
        // one, before either display rounding or the current output scaling.
        float unscaledHeight = size.Z;
        size.Z *= heightScale;
        // The input bounds allow sampling slack. Measure the actual
        // binary32 output coordinates before accepting any of its axes.
        Vector3 outputMin = PrintableStlTopology.OutputPoint(min, shift, heightScale);
        Vector3 outputMax = PrintableStlTopology.OutputPoint(max, shift, heightScale);
        double width = (double)outputMax.X - outputMin.X;
        double depth = (double)outputMax.Y - outputMin.Y;
        double height = (double)outputMax.Z - outputMin.Z;
        if (heightScale != 1 && height > MaximumSizeMm)
            return (null, "the revised object would be taller than 200 mm");
        if (width > MaximumSizeMm || depth > MaximumSizeMm || height > MaximumSizeMm)
            return (null, "the final mesh exceeds 200 mm on one or more axes");

        // Validate the final, shifted coordinates that are actually written to binary STL, not only
        // the pre-decimation marching surface. A failure is fed back to the design retry loop.
        if (PrintableStlTopology.Validate(vertices, kept, shift, ct, heightScale) is { } topologyProblem)
            return (null, topologyProblem);

        beforePhase?.Invoke(BuildPhase.Serialization);
        ct.ThrowIfCancellationRequested();
        double overhang = 0, bedContact = 0;
        using var output = new MemoryStream(84 + kept.Count * 50);
        using (var writer = new BinaryWriter(output))
        {
            writer.Write(new byte[80]);
            writer.Write(kept.Count);
            foreach (var (a, b, c) in kept)
            {
                CheckBatch();
                Vector3 va = PrintableStlTopology.OutputPoint(vertices[a], shift, heightScale);
                Vector3 vb = PrintableStlTopology.OutputPoint(vertices[b], shift, heightScale);
                Vector3 vc = PrintableStlTopology.OutputPoint(vertices[c], shift, heightScale);
                Vector3 cross = Vector3.Cross(vb - va, vc - va);
                float area = cross.Length() / 2;
                Vector3 normal = area > 0 ? Vector3.Normalize(cross) : Vector3.UnitZ;
                // Keep the existing supports heuristic separate. An underside
                // near the bed can still be sloped and touch only at an edge.
                if (normal.Z < -0.72f && (va.Z + vb.Z + vc.Z) / 3 >= 1.2f)
                    overhang += area;
                if (normal.Z <= -MinimumBedContactFlatness
                    && MathF.Max(va.Z, MathF.Max(vb.Z, vc.Z)) <= MaximumBedContactZMm)
                    bedContact += -0.5d * cross.Z; // Actual footprint in the ground plane.
                foreach (Vector3 v in new[] { normal, va, vb, vc })
                {
                    writer.Write(v.X);
                    writer.Write(v.Y);
                    writer.Write(v.Z);
                }
                writer.Write((ushort)0);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (bedContact < MinimumBedContactAreaMm2) return (null, "no flat face to stand on the bed");
        double volumeMm3 = bodies[0].Value * heightScale;
        byte[] stl = output.ToArray();
        ct.ThrowIfCancellationRequested();
        return (new PrintableMesh(stl, Math.Round(size.X, 1), Math.Round(size.Y, 1), Math.Round(size.Z, 1),
            Math.Round(volumeMm3 / 1000, 1), kept.Count, overhang > 100, volumeMm3, new Vector2(shift.X, shift.Y),
            unscaledHeight), null);
    }

    // The grid gives hundreds of thousands of triangles, mostly on flat faces. Edges are collapsed while the surface moves
    // less than a twentieth of a millimetre; the shared-neighbour test keeps the mesh closed.
    private static List<(int A, int B, int C)> Simplify(List<Vector3> vertices,
        List<(int A, int B, int C)> mesh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const double tolerance = 0.05 * 0.05;
        const int terms = 10;
        // Flat arrays: this loop visits millions of edges, so it must not allocate per face or per attempt.
        int faceCount = mesh.Count;
        var faces = new int[checked(faceCount * 3)]; // A removed face starts with -1.
        var around = new List<int>?[vertices.Count];
        var quadric = new double[checked(vertices.Count * terms)];
        Span<double> plane = stackalloc double[terms];
        for (int f = 0; f < faceCount; f++)
        {
            if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
            (faces[f * 3], faces[f * 3 + 1], faces[f * 3 + 2]) = mesh[f];
            Vector3 origin = vertices[faces[f * 3]];
            Vector3 normal = Vector3.Cross(vertices[faces[f * 3 + 1]] - origin, vertices[faces[f * 3 + 2]] - origin);
            normal = normal.LengthSquared() > 0 ? Vector3.Normalize(normal) : Vector3.Zero;
            double a = normal.X, b = normal.Y, c = normal.Z, d = -Vector3.Dot(normal, origin);
            (plane[0], plane[1], plane[2], plane[3], plane[4]) = (a * a, a * b, a * c, a * d, b * b);
            (plane[5], plane[6], plane[7], plane[8], plane[9]) = (b * c, b * d, c * c, c * d, d * d);
            for (int e = 0; e < 3; e++)
            {
                int v = faces[f * 3 + e];
                (around[v] ??= new List<int>(8)).Add(f);
                for (int i = 0; i < terms; i++) quadric[v * terms + i] += plane[i];
            }
        }

        var seen = new int[vertices.Count];
        var shared = new int[vertices.Count];
        int attempt = 0;
        // A refused edge gives the same answer until a collapse touches one of its ends' neighbourhoods. "changed" holds the
        // last collapse that did, "refused" the collapse count when the edge was last refused, so later passes skip the rest.
        var changed = new int[vertices.Count];
        var refused = new int[faces.Length];
        Array.Fill(refused, -1);
        int collapses = 0;

        static double Cost(ReadOnlySpan<double> q, Vector3 p)
        {
            double x = p.X, y = p.Y, z = p.Z;
            return q[0] * x * x + 2 * q[1] * x * y + 2 * q[2] * x * z + 2 * q[3] * x + q[4] * y * y + 2 * q[5] * y * z
                + 2 * q[6] * y + q[7] * z * z + 2 * q[8] * z + q[9];
        }

        bool Flips(int end, int u, int v, Vector3 target)
        {
            foreach (int f in around[end]!)
            {
                int a = faces[f * 3], b = faces[f * 3 + 1], c = faces[f * 3 + 2];
                if ((a == u || b == u || c == u) && (a == v || b == v || c == v)) continue;
                Vector3 pa = vertices[a], pb = vertices[b], pc = vertices[c];
                Vector3 before = Vector3.Cross(pb - pa, pc - pa);
                if (a == end) pa = target; else if (b == end) pb = target; else pc = target;
                Vector3 after = Vector3.Cross(pb - pa, pc - pa);
                if (after.LengthSquared() < 1e-10f || Vector3.Dot(before, after) < 0.3f * before.Length() * after.Length())
                    return true;
            }
            return false;
        }

        void MarkChanged(List<int> touched)
        {
            foreach (int f in touched)
                for (int e = f * 3; e < f * 3 + 3; e++)
                    if (faces[e] >= 0) changed[faces[e]] = collapses;
        }

        bool Collapse(int u, int v)
        {
            Span<double> q = stackalloc double[terms];
            for (int i = 0; i < terms; i++) q[i] = quadric[u * terms + i] + quadric[v * terms + i];
            Vector3 pu = vertices[u], pv = vertices[v];
            Vector3 target = (pu + pv) / 2;
            double best = Cost(q, target);
            if (Cost(q, pu) is var atU && atU < best) (best, target) = (atU, pu);
            if (Cost(q, pv) is var atV && atV < best) (best, target) = (atV, pv);
            if (best > tolerance) return false;

            List<int> aroundU = around[u]!, aroundV = around[v]!;
            attempt++;
            int common = 0;
            foreach (int f in aroundU)
                for (int e = f * 3; e < f * 3 + 3; e++)
                    if (faces[e] != u && faces[e] != v) seen[faces[e]] = attempt;
            foreach (int f in aroundV)
                for (int e = f * 3; e < f * 3 + 3; e++)
                {
                    int w = faces[e];
                    if (seen[w] != attempt || shared[w] == attempt) continue;
                    shared[w] = attempt;
                    common++;
                }
            if (common != 2 || Flips(u, u, v, target) || Flips(v, u, v, target)) return false;

            collapses++;
            MarkChanged(aroundV);
            vertices[u] = target;
            for (int i = 0; i < terms; i++) quadric[u * terms + i] += quadric[v * terms + i];
            around[v] = null;
            foreach (int f in aroundV)
            {
                int a = f * 3;
                if (faces[a] == u || faces[a + 1] == u || faces[a + 2] == u)
                {
                    for (int e = a; e < a + 3; e++)
                        if (faces[e] != v) around[faces[e]]!.Remove(f);
                    faces[a] = faces[a + 1] = faces[a + 2] = -1;
                }
                else
                {
                    faces[faces[a] == v ? a : faces[a + 1] == v ? a + 1 : a + 2] = u;
                    aroundU.Add(f);
                }
            }
            MarkChanged(aroundU);
            return true;
        }

        for (int pass = 0; pass < 8; pass++)
        {
            int collapsed = 0;
            for (int f = 0; f < faceCount; f++)
            {
                if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
                for (int e = 0; e < 3 && faces[f * 3] >= 0; e++)
                {
                    int slot = f * 3 + e, u = faces[slot], v = faces[f * 3 + (e + 1) % 3];
                    if (refused[slot] >= changed[u] && refused[slot] >= changed[v]) continue;
                    if (Collapse(u, v)) collapsed++;
                    else refused[slot] = collapses;
                }
            }
            if (collapsed < faceCount / 500) break;
        }
        var result = new List<(int A, int B, int C)>();
        for (int f = 0; f < faceCount; f++)
        {
            if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (faces[f * 3] >= 0) result.Add((faces[f * 3], faces[f * 3 + 1], faces[f * 3 + 2]));
        }
        return result;
    }

    /// <summary>Conservative proof for an explicitly located bore: one unrotated rectangular stock block
    /// spans the cylindrical cutter plus a 2 mm material ring. No existing cut crosses the ring
    /// and no taller addition could be marked or partially drilled. The source must have built successfully.</summary>
    internal static PrintablePart? PlanThroughHole(
        IReadOnlyList<PrintablePart> parts, Vector2 center, double diameter)
    {
        if (parts.Count >= MaximumParts || !Within(diameter, 4, 20)
            || !float.IsFinite(center.X) || !float.IsFinite(center.Y)) return null;
        float reach = (float)(diameter * 0.5 + 2.0);
        Solid[] solids = parts.Select(ToSolid).ToArray();
        for (int i = 0; i < parts.Count; i++)
        {
            PrintablePart p = parts[i];
            if (p.Op != "add" || p.Shape != "box" || p.Z != 0 || p.Height < 2 ||
                p.Rx != 0 || p.Ry != 0 || p.Rz != 0) continue;
            Solid stock = solids[i];
            if (center.X - reach < stock.Min.X || center.X + reach > stock.Max.X ||
                center.Y - reach < stock.Min.Y || center.Y + reach > stock.Max.Y) continue;

            if (solids.Any(s => s.Min.X < center.X + reach && s.Max.X > center.X - reach
                && s.Min.Y < center.Y + reach && s.Max.Y > center.Y - reach
                && (s.Cut ? s.Min.Z < stock.Max.Z && s.Max.Z > 0 : s.Max.Z > stock.Max.Z)))
                continue;

            // Extend past the bed and stock top so this is a through-cut, never a blind recess.
            return new("cut", "cylinder_z", center.X, center.Y, -1, diameter, diameter, stock.Max.Z + 2);
        }
        return null;
    }

    private static bool Within(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;

    private static Solid ToSolid(PrintablePart part)
    {
        var half = new Vector3((float)part.Width, (float)part.Depth, (float)part.Height) / 2;
        var centre = new Vector3((float)part.X, (float)part.Y, (float)part.Z + half.Z);
        const float radians = MathF.PI / 180;
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)part.Rz * radians)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)part.Ry * radians)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, (float)part.Rx * radians);
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var local = new Vector3((c & 1) == 0 ? -half.X : half.X, (c & 2) == 0 ? -half.Y : half.Y, (c & 4) == 0 ? -half.Z : half.Z);
            Vector3 world = centre + Vector3.Transform(local, turn);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }
        return new Solid
        {
            Shape = part.Shape, Cut = part.Op == "cut", Centre = centre, Half = half,
            Inverse = Quaternion.Inverse(turn), Min = min, Max = max
        };
    }
}
