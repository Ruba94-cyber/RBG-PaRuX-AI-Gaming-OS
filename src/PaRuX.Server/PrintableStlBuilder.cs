using System.Numerics;

namespace PaRuX.Server;

/// <summary>One solid of a printable object. The box that contains it is Width (X), Depth (Y), Height (Z) in millimetres;
/// X and Y are its centre, Z its underside (the bed is Z=0). Rx, Ry, Rz turn it in degrees about the box centre.</summary>
internal sealed record PrintablePart(string Op, string Shape, double X, double Y, double Z,
    double Width, double Depth, double Height, double Rx = 0, double Ry = 0, double Rz = 0);

/// <summary>A closed mesh ready for a slicer, with the facts the owner needs before printing it.</summary>
internal sealed record PrintableMesh(byte[] Stl, double WidthMm, double DepthMm, double HeightMm, double VolumeCm3,
    int Triangles, bool NeedsSupports, double VolumeMm3, Vector2 WorldCenter);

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
            if (within > 0 && left < within / 10)
                return (null, $"the cuts remove almost all of added shape number {parts.Where(x => x.Op == "add").Take(a + 1).Count()}");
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
        size.Z *= heightScale;
        if (heightScale != 1 && size.Z > MaximumSizeMm)
            return (null, "the revised object would be taller than 200 mm");

        // Validate the final, shifted coordinates that are actually written to binary STL, not only
        // the pre-decimation marching surface. A failure is fed back to the design retry loop.
        if (PrintableStlTopology.Validate(vertices, kept, shift, ct, heightScale) is { } topologyProblem)
            return (null, topologyProblem);

        beforePhase?.Invoke(BuildPhase.Serialization);
        ct.ThrowIfCancellationRequested();
        double overhang = 0, bed = 0;
        using var output = new MemoryStream(84 + kept.Count * 50);
        using (var writer = new BinaryWriter(output))
        {
            writer.Write(new byte[80]);
            writer.Write(kept.Count);
            foreach (var (a, b, c) in kept)
            {
                CheckBatch();
                Vector3 va = OutputPoint(vertices[a], shift, heightScale);
                Vector3 vb = OutputPoint(vertices[b], shift, heightScale);
                Vector3 vc = OutputPoint(vertices[c], shift, heightScale);
                Vector3 cross = Vector3.Cross(vb - va, vc - va);
                float area = cross.Length() / 2;
                Vector3 normal = area > 0 ? Vector3.Normalize(cross) : Vector3.UnitZ;
                if (normal.Z < -0.72f)
                {
                    if ((va.Z + vb.Z + vc.Z) / 3 < 1.2f) bed += area; else overhang += area;
                }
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
        if (bed < 20) return (null, "no flat face to stand on the bed");
        double volumeMm3 = bodies[0].Value * heightScale;
        byte[] stl = output.ToArray();
        ct.ThrowIfCancellationRequested();
        return (new PrintableMesh(stl, Math.Round(size.X, 1), Math.Round(size.Y, 1), Math.Round(size.Z, 1),
            Math.Round(volumeMm3 / 1000, 1), kept.Count, overhang > 100, volumeMm3, new Vector2(shift.X, shift.Y)), null);
    }

    // The grid gives hundreds of thousands of triangles, mostly on flat faces. Edges are collapsed while the surface moves
    // less than a twentieth of a millimetre; the shared-neighbour test keeps the mesh closed.
    private static List<(int A, int B, int C)> Simplify(List<Vector3> vertices,
        List<(int A, int B, int C)> mesh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const double tolerance = 0.05 * 0.05;
        var faces = new int[mesh.Count][];
        for (int f = 0; f < faces.Length; f++)
        {
            if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
            var item = mesh[f];
            faces[f] = [item.A, item.B, item.C];
        }
        var around = new List<int>?[vertices.Count];
        var quadric = new double[vertices.Count][];
        for (int f = 0; f < faces.Length; f++)
        {
            if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
            int[] face = faces[f];
            Vector3 normal = Vector3.Cross(vertices[face[1]] - vertices[face[0]], vertices[face[2]] - vertices[face[0]]);
            normal = normal.LengthSquared() > 0 ? Vector3.Normalize(normal) : Vector3.Zero;
            double a = normal.X, b = normal.Y, c = normal.Z, d = -Vector3.Dot(normal, vertices[face[0]]);
            double[] plane = [a * a, a * b, a * c, a * d, b * b, b * c, b * d, c * c, c * d, d * d];
            foreach (int v in face)
            {
                (around[v] ??= new List<int>(8)).Add(f);
                quadric[v] ??= new double[10];
                for (int i = 0; i < 10; i++) quadric[v][i] += plane[i];
            }
        }

        double Cost(int u, int v, Vector3 p)
        {
            double x = p.X, y = p.Y, z = p.Z;
            double Q(int i) => quadric[u][i] + quadric[v][i];
            return Q(0) * x * x + 2 * Q(1) * x * y + 2 * Q(2) * x * z + 2 * Q(3) * x + Q(4) * y * y + 2 * Q(5) * y * z
                + 2 * Q(6) * y + Q(7) * z * z + 2 * Q(8) * z + Q(9);
        }

        var seenU = new HashSet<int>();
        var common = new HashSet<int>();
        bool Collapse(int u, int v)
        {
            Vector3 middle = (vertices[u] + vertices[v]) / 2;
            Vector3 target = middle;
            double best = Cost(u, v, middle);
            foreach (Vector3 candidate in new[] { vertices[u], vertices[v] })
                if (Cost(u, v, candidate) is var cost && cost < best) (best, target) = (cost, candidate);
            if (best > tolerance) return false;

            seenU.Clear();
            common.Clear();
            foreach (int f in around[u]!)
                foreach (int w in faces[f])
                    if (w != u && w != v) seenU.Add(w);
            foreach (int f in around[v]!)
                foreach (int w in faces[f])
                    if (seenU.Contains(w)) common.Add(w);
            if (common.Count != 2) return false;

            foreach (int end in new[] { u, v })
                foreach (int f in around[end]!)
                {
                    int[] face = faces[f];
                    if (face.Contains(u) && face.Contains(v)) continue;
                    Vector3 P(int w) => w == u || w == v ? target : vertices[w];
                    Vector3 before = Vector3.Cross(vertices[face[1]] - vertices[face[0]], vertices[face[2]] - vertices[face[0]]);
                    Vector3 after = Vector3.Cross(P(face[1]) - P(face[0]), P(face[2]) - P(face[0]));
                    if (after.LengthSquared() < 1e-10f || Vector3.Dot(before, after) < 0.3f * before.Length() * after.Length())
                        return false;
                }

            vertices[u] = target;
            for (int i = 0; i < 10; i++) quadric[u][i] += quadric[v][i];
            foreach (int f in around[v]!.ToArray())
            {
                int[] face = faces[f];
                if (face.Contains(u))
                {
                    foreach (int w in face)
                        if (w != v) around[w]!.Remove(f);
                    faces[f] = [];
                }
                else
                {
                    face[Array.IndexOf(face, v)] = u;
                    around[u]!.Add(f);
                }
            }
            around[v] = null;
            return true;
        }

        for (int pass = 0; pass < 8; pass++)
        {
            int collapsed = 0;
            for (int f = 0; f < faces.Length; f++)
            {
                if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
                for (int e = 0; e < 3 && faces[f].Length == 3; e++)
                    if (Collapse(faces[f][e], faces[f][(e + 1) % 3])) collapsed++;
            }
            if (collapsed < faces.Length / 500) break;
        }
        var result = new List<(int A, int B, int C)>();
        for (int f = 0; f < faces.Length; f++)
        {
            if ((f & 1023) == 0) ct.ThrowIfCancellationRequested();
            int[] face = faces[f];
            if (face.Length == 3) result.Add((face[0], face[1], face[2]));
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

    internal static Vector3 OutputPoint(Vector3 source, Vector3 shift, float heightScale)
    {
        Vector3 result = source - shift;
        result.Z *= heightScale;
        return result;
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

/// <summary>Validates the topology of one emitted STL surface, including vertex fans. This
/// does not certify geometric clearance, strength, or nonlocal self-intersections.</summary>
internal static class PrintableStlTopology
{
    private readonly record struct EdgeUse(int FromCorner, int ToCorner, int Opposite, bool Ascending, bool Paired = false);

    internal static string? Validate(IReadOnlyList<Vector3> vertices,
        IReadOnlyList<(int A, int B, int C)> triangles, Vector3 shift, CancellationToken ct, float heightScale = 1)
    {
        ct.ThrowIfCancellationRequested();
        if (triangles.Count < 4) return "the final mesh has too few faces to enclose a solid";
        var parent = new int[checked(triangles.Count * 3)];
        Array.Fill(parent, -1);
        // Weld exact output coordinates. A slicer sees STL triangles, not the mesher's vertex IDs.
        var coordinates = new Dictionary<Vector3, int>();
        var ids = new int[vertices.Count];
        Array.Fill(ids, -1);
        var edges = new Dictionary<(int Low, int High), EdgeUse>(Math.Min(triangles.Count, 200_000));
        int unpaired = 0;

        int VertexId(int index, Vector3 point)
        {
            if (ids[index] >= 0) return ids[index];
            if (!coordinates.TryGetValue(point, out int id))
            {
                id = coordinates.Count;
                coordinates.Add(point, id);
            }
            return ids[index] = id;
        }

        int Root(int node)
        {
            while (parent[node] >= 0)
            {
                if (parent[parent[node]] >= 0) parent[node] = parent[parent[node]];
                node = parent[node];
            }
            return node;
        }

        void Join(int a, int b)
        {
            a = Root(a);
            b = Root(b);
            if (a == b) return;
            if (parent[a] > parent[b]) (a, b) = (b, a);
            parent[a] += parent[b];
            parent[b] = a;
        }

        string? CheckEdge(int from, int to, int opposite, int fromCorner, int toCorner)
        {
            bool ascending = from < to;
            var edge = ascending ? (from, to) : (to, from);
            if (!edges.TryGetValue(edge, out EdgeUse first))
            {
                edges.Add(edge, new EdgeUse(fromCorner, toCorner, opposite, ascending));
                unpaired++;
                return null;
            }

            if (first.Paired) return "the final mesh has an edge shared by more than two faces";
            if (first.Opposite == opposite) return "the final mesh has duplicate faces";
            if (first.Ascending == ascending) return "the final mesh has inconsistent face winding";
            edges[edge] = first with { Paired = true };
            unpaired--;
            Join(first.FromCorner, toCorner);
            Join(first.ToCorner, fromCorner);
            return null;
        }

        for (int i = 0; i < triangles.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var (a, b, c) = triangles[i];
            if ((uint)a >= (uint)vertices.Count || (uint)b >= (uint)vertices.Count || (uint)c >= (uint)vertices.Count)
                return "the final mesh has an invalid vertex index";
            Vector3 va = PrintableStlBuilder.OutputPoint(vertices[a], shift, heightScale);
            Vector3 vb = PrintableStlBuilder.OutputPoint(vertices[b], shift, heightScale);
            Vector3 vc = PrintableStlBuilder.OutputPoint(vertices[c], shift, heightScale);
            Vector3 cross = Vector3.Cross(vb - va, vc - va);
            float areaSquared = cross.LengthSquared();
            if (!(areaSquared > 0) || !float.IsFinite(areaSquared))
                return "the final mesh has a degenerate or non-finite face";
            int u = VertexId(a, va), v = VertexId(b, vb), w = VertexId(c, vc);
            int k = i * 3;
            string? problem = CheckEdge(u, v, w, k, k + 1)
                ?? CheckEdge(v, w, u, k + 1, k + 2)
                ?? CheckEdge(w, u, v, k + 2, k);
            if (problem is not null) return problem;
        }

        if (unpaired != 0) return "the final mesh has an open edge";

        // Edge incidence alone lets two closed surfaces touch at a single point. Every vertex
        // instead needs exactly one connected fan of its incident face corners.
        var fan = new int[coordinates.Count];
        Array.Fill(fan, -1);
        bool SingleFan(int vertex, int corner)
        {
            int id = ids[vertex], root = Root(corner);
            if (fan[id] < 0) fan[id] = root;
            return fan[id] == root;
        }

        for (int i = 0; i < triangles.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var (a, b, c) = triangles[i];
            int k = i * 3;
            if (!SingleFan(a, k) || !SingleFan(b, k + 1) || !SingleFan(c, k + 2))
                return "the final mesh has a non-manifold vertex";
        }
        ct.ThrowIfCancellationRequested();
        return null;
    }
}
