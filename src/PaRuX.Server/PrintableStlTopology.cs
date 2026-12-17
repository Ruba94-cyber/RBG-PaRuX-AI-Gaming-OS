using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace PaRuX.Server;

/// <summary>Validates the topology of one emitted STL surface, including vertex fans and noncoplanar shells. This
/// does not certify geometric clearance, strength, or nonlocal self-intersections.</summary>
internal static class PrintableStlTopology
{
    internal static Vector3 OutputPoint(Vector3 source, Vector3 shift, float heightScale)
    {
        Vector3 result = source - shift;
        result.Z *= heightScale;
        return result;
    }

    private readonly record struct EdgeUse(int FromCorner, int ToCorner, int Opposite, bool Ascending, bool Paired = false);

    internal static string? Validate(IReadOnlyList<Vector3> vertices,
        IReadOnlyList<(int A, int B, int C)> triangles, Vector3 shift, CancellationToken ct, float heightScale = 1) =>
        ValidateCore(vertices, triangles, shift, ct, heightScale, out _, rejectMultipleOutwardShells: true);

    internal static string? InspectClosedShells(IReadOnlyList<Vector3> vertices,
        IReadOnlyList<(int A, int B, int C)> triangles, CancellationToken ct, out int? shellCount) =>
        ValidateCore(vertices, triangles, Vector3.Zero, ct, 1, out shellCount);

    private readonly record struct ExactPlane(BigInteger A, BigInteger B, BigInteger C, BigInteger D)
    {
        internal bool HasNormal => !A.IsZero || !B.IsZero || !C.IsZero;

        internal static ExactPlane Through(Vector3 a, Vector3 b, Vector3 c)
        {
            var (ax, ay, az) = Exact(a);
            var (bx, by, bz) = Exact(b);
            var (cx, cy, cz) = Exact(c);
            bx -= ax; by -= ay; bz -= az;
            cx -= ax; cy -= ay; cz -= az;
            BigInteger x = by * cz - bz * cy;
            BigInteger y = bz * cx - bx * cz;
            BigInteger z = bx * cy - by * cx;
            return new(x, y, z, x * ax + y * ay + z * az);
        }

        internal bool Contains(Vector3 point)
        {
            var (x, y, z) = Exact(point);
            return A * x + B * y + C * z == D;
        }

        internal static BigInteger SixSignedVolume(Vector3 a, Vector3 b, Vector3 c)
        {
            var (ax, ay, az) = Exact(a);
            var (bx, by, bz) = Exact(b);
            var (cx, cy, cz) = Exact(c);
            return ax * (by * cz - bz * cy) + ay * (bz * cx - bx * cz) + az * (bx * cy - by * cx);
        }

        private static (BigInteger X, BigInteger Y, BigInteger Z) Exact(Vector3 p) =>
            (Units(p.X), Units(p.Y), Units(p.Z));

        // Every finite binary32 coordinate is an exact integer multiple of
        // 2^-149. Integer predicates distinguish a genuine tiny thickness
        // from plane-rounding error without a millimetre tolerance.
        private static BigInteger Units(float value)
        {
            int bits = BitConverter.SingleToInt32Bits(value);
            int exponent = (bits >> 23) & 0xFF;
            int fraction = bits & 0x7FFFFF;
            if (exponent != 0) fraction |= 0x800000;
            BigInteger significand = bits < 0 ? -fraction : fraction;
            return exponent == 0 ? significand : significand << (exponent - 1);
        }
    }

    private static string? ValidateCore(IReadOnlyList<Vector3> vertices,
        IReadOnlyList<(int A, int B, int C)> triangles, Vector3 shift, CancellationToken ct,
        float heightScale, out int? shellCount, bool rejectMultipleOutwardShells = false)
    {
        shellCount = null;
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
            Vector3 va = OutputPoint(vertices[a], shift, heightScale);
            Vector3 vb = OutputPoint(vertices[b], shift, heightScale);
            Vector3 vc = OutputPoint(vertices[c], shift, heightScale);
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
        // At this point each welded vertex has exactly one connected fan.
        // Connect the three corners of every face inside the same structure;
        // its remaining roots now represent disconnected surface shells.
        for (int k = 0; k < parent.Length; k += 3)
        {
            if (k % 3072 == 0) ct.ThrowIfCancellationRequested();
            Join(k, k + 1);
            Join(k, k + 2);
        }
        // Closed incidence and axis bounds can still describe a folded
        // planar sheet tilted across all three axes. For each distinct
        // shell, choose the plane of a face and require one exact vertex
        // off that plane before reporting a closed surface shell.
        var planes = new Dictionary<int, ExactPlane?>();
        for (int i = 0; i < triangles.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            int root = Root(i * 3);
            if (planes.ContainsKey(root)) continue;
            var (a, b, c) = triangles[i];
            var plane = ExactPlane.Through(
                OutputPoint(vertices[a], shift, heightScale),
                OutputPoint(vertices[b], shift, heightScale),
                OutputPoint(vertices[c], shift, heightScale));
            if (!plane.HasNormal) return "a closed surface shell has a collinear face";
            planes.Add(root, plane);
        }
        int pendingPlanes = planes.Count;
        int visited = 0;
        foreach (var (point, id) in coordinates)
        {
            if ((visited++ & 1023) == 0) ct.ThrowIfCancellationRequested();
            int root = Root(fan[id]);
            if (planes[root] is not { } plane || plane.Contains(point)) continue;
            planes[root] = null;
            if (--pendingPlanes == 0) break;
        }
        ct.ThrowIfCancellationRequested();
        if (pendingPlanes != 0) return "a closed surface shell is entirely coplanar";
        // A connected part may also have an inward-oriented cavity boundary.
        // Count only outward-oriented shells in the exceptional multi-shell
        // export case. Exact signed volume is translation-invariant for these
        // closed surfaces; it does not prove containment or self-intersection.
        if (rejectMultipleOutwardShells && planes.Count > 1)
        {
            var volume = new Dictionary<int, BigInteger>(planes.Count);
            for (int i = 0; i < triangles.Count; i++)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                int root = Root(i * 3);
                var (a, b, c) = triangles[i];
                volume[root] = volume.GetValueOrDefault(root) + ExactPlane.SixSignedVolume(
                    OutputPoint(vertices[a], shift, heightScale),
                    OutputPoint(vertices[b], shift, heightScale),
                    OutputPoint(vertices[c], shift, heightScale));
            }
            int outward = 0;
            foreach (BigInteger signed in volume.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (signed.Sign > 0 && ++outward > 1)
                    return "the final mesh has multiple outward closed surface shells";
            }
        }
        shellCount = planes.Count;
        ct.ThrowIfCancellationRequested();
        return null;
    }
}
