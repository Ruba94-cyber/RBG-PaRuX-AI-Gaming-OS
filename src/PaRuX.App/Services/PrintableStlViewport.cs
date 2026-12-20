using System;
using System.Buffers.Binary;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using PaRuX.Server;

namespace PaRuX.Services;

internal enum PrintableTopologyObservation { NotChecked, Closed, Issue }
internal enum PrintableGapAxis { X, Y }
internal enum PrintableBuildVolumeFit { InvalidVolume, CurrentAxes, QuarterTurnOnBed, ExceedsVolume }

internal readonly record struct PrintableGapSection(double HeightMm, double? GapMm);
internal readonly record struct PrintableGapProfile(PrintableGapSection Lower, PrintableGapSection Middle, PrintableGapSection Upper);

/// <summary>A bounded, local binary-STL wireframe for inspection. This is not a mesh edit or validation result.</summary>
internal sealed class PrintableStlViewport
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal const int MaximumPreviewTriangles = 1200;
    private const int Prefix = 84;
    private const int TriangleBytes = 50;
    private readonly Vector3[] _triangles;
    private readonly Vector3 _center;
    private readonly Vector3 _min;
    private readonly Vector3 _max;
    private readonly float _span;
    private readonly int[]? _wireColors;
    internal bool HasPreviewColors => _wireColors?.Any(rgb => rgb >= 0) == true;
    internal int TriangleCount { get; }
    internal int PreviewTriangleCount => _triangles.Length / 3;
    internal Vector3 SizeMm { get; }
    internal const float BedToleranceMm = 0.05f;
    /// <summary>Sum of downward triangle projections near Z=0, not footprint union or printability.</summary>
    internal double? BedFaceProjectionMm2 { get; }

    /// <summary>Sum over all faces, including overlapping or internal triangles; not a material estimate.</summary>
    internal double? MeshSurfaceAreaMm2 { get; }
    private readonly double? _signedVolumeMm3;

    // Only the exact receipt's closed, coherently wound single shell earns a reported
    // volume. This is the magnitude of the signed sum, not a proof of solid intersections.
    internal double? ObservedSingleShellVolumeMm3(PrintableTopologyObservation topology, int? shells) =>
        topology == PrintableTopologyObservation.Closed && shells == 1
            && _signedVolumeMm3 is double signed && signed != 0 ? Math.Abs(signed) : null;

    private PrintableStlViewport(Vector3[] triangles, Vector3 min, Vector3 max, int triangleCount,
        int[]? wireColors = null, double? bedFaceProjectionMm2 = null, double? meshSurfaceAreaMm2 = null,
        double? signedVolumeMm3 = null)
    {
        BedFaceProjectionMm2 = bedFaceProjectionMm2;
        MeshSurfaceAreaMm2 = meshSurfaceAreaMm2;
        _signedVolumeMm3 = signedVolumeMm3;
        _triangles = triangles;
        _wireColors = wireColors;
        _min = min;
        _max = max;
        _center = (min + max) / 2;
        SizeMm = max - min;
        _span = Math.Max(SizeMm.X, Math.Max(SizeMm.Y, SizeMm.Z));
        TriangleCount = triangleCount;
    }

    internal readonly record struct AxisClearance(double X, double Y, double Z)
    {
        internal bool Fits => X >= 0 && Y >= 0 && Z >= 0;

        internal static string Describe(double margin, bool italian)
        {
            if (margin == 0) return italian ? "0 (a filo)" : "0 (exact)";
            string sign = margin > 0 ? "+" : "−";
            double magnitude = Math.Abs(margin);
            if (magnitude < 0.01) return sign + (italian ? "(<0,01)" : "(<0.01)");
            return sign + magnitude.ToString("0.##", CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US"));
        }
    }

    internal readonly record struct BuildVolumeReview(AxisClearance Current, AxisClearance QuarterTurn)
    {
        internal PrintableBuildVolumeFit Fit => Current.Fits ? PrintableBuildVolumeFit.CurrentAxes
            : QuarterTurn.Fits ? PrintableBuildVolumeFit.QuarterTurnOnBed : PrintableBuildVolumeFit.ExceedsVolume;
    }

    internal PrintableBuildVolumeFit CompareBuildVolume(string width, string depth, string height) =>
        ReviewBuildVolume(width, depth, height)?.Fit ?? PrintableBuildVolumeFit.InvalidVolume;

    /// <summary>Compares full mesh extents with caller-entered usable volume. No positioning or slicer clearance is assumed.</summary>
    internal BuildVolumeReview? ReviewBuildVolume(string width, string depth, string height)
    {
        if (!TryReadVolumeAxis(width, out double x) || !TryReadVolumeAxis(depth, out double y)
            || !TryReadVolumeAxis(height, out double z))
            return null;
        double meshX = (double)_max.X - _min.X;
        double meshY = (double)_max.Y - _min.Y;
        double meshZ = (double)_max.Z - _min.Z;
        return new(new(x - meshX, y - meshY, z - meshZ), new(x - meshY, y - meshX, z - meshZ));
    }

    private static bool TryReadVolumeAxis(string? input, out double value)
    {
        value = 0;
        if (input is null) return false;
        string text = input.Trim();
        if (text.Length is < 1 or > 9 || text[0] is < '0' or > '9' || text[^1] is < '0' or > '9'
            || text.Any(c => c is not (>= '0' and <= '9' or '.' or ',')))
            return false;
        int separator = text.IndexOfAny(['.', ',']);
        if (separator >= 0 && text.Length - separator is not (2 or 3)) return false;
        return double.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
            && value is > 0 and <= 10000;
    }

    internal static byte[] ReadGeneratedBytes(string generatedDirectory, string localPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string generated = Path.TrimEndingDirectorySeparator(Path.GetFullPath(generatedDirectory));
        string path = Path.GetFullPath(localPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(path), generated, comparison)
            || !string.Equals(Path.GetExtension(path), ".stl", StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("This is not an ordinary local generated STL.");
        for (DirectoryInfo? directory = new(generated); directory != null; directory = directory.Parent)
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("The generated directory redirects outside the local STL store.");

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadPreviewBytes(file, file.Length, ct);
    }

    internal static byte[] ReadPreviewBytes(Stream source, long length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (length is < Prefix or > MaximumBytes)
            throw new InvalidDataException("The STL is outside the preview size limit.");
        byte[] bytes = new byte[(int)length];
        const int ReadChunkBytes = 64 * 1024;
        for (int offset = 0; offset < bytes.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int read = source.Read(bytes.AsSpan(offset, Math.Min(ReadChunkBytes, bytes.Length - offset)));
            ct.ThrowIfCancellationRequested();
            if (read == 0) throw new EndOfStreamException("The STL length changed while reading.");
            offset += read;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException("The STL length changed while reading.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    internal static bool VerifyGeneratedReceipt(string generatedDirectory, string localPath, string? digest, CancellationToken ct)
    {
        try
        {
            if (digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit)) return false;
            byte[] bytes = ReadGeneratedBytes(generatedDirectory, localPath, ct);
            string actual = Convert.ToHexString(SHA256.HashData(bytes));
            ct.ThrowIfCancellationRequested();
            return MatchesReceipt(digest, actual);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        { return false; }
    }

    internal static PrintableStlViewport Read(ReadOnlySpan<byte> bytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length is < Prefix or > MaximumBytes)
            throw new InvalidDataException("The binary STL is not within the preview size limit.");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4));
        if (count < 4 || Prefix + TriangleBytes * (long)count != bytes.Length)
            throw new InvalidDataException("The binary STL triangle table is incomplete.");
        int take = Math.Min((int)count, MaximumPreviewTriangles);
        var points = new Vector3[take * 3];
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        int target = 0;
        double projectedArea = 0, surfaceArea = 0, sixTimesVolume = 0;
        Vector3 volumeOrigin = default;
        Span<Vector3> corners = stackalloc Vector3[3];
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            bool sample = (long)i * take / count != (long)(i + 1) * take / count;
            int start = Prefix + TriangleBytes * i + 12;
            for (int corner = 0; corner < 3; corner++)
            {
                ReadOnlySpan<byte> xyz = bytes.Slice(start + corner * 12, 12);
                var point = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(xyz),
                    BinaryPrimitives.ReadSingleLittleEndian(xyz[4..]), BinaryPrimitives.ReadSingleLittleEndian(xyz[8..]));
                if (!InBounds(point.X) || !InBounds(point.Y) || !InBounds(point.Z))
                    throw new InvalidDataException("The STL has unsupported coordinates.");
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
                if (sample) points[target++] = point;
                corners[corner] = point;
            }
            Vector3 a = corners[0], b = corners[1], c = corners[2];
            if (i == 0) volumeOrigin = a;
            // Do the differences/products in double, and center the signed sum on
            // the first vertex to avoid subtracting large nearly equal world-space terms.
            double bx = (double)b.X - a.X, by = (double)b.Y - a.Y, bz = (double)b.Z - a.Z;
            double cx = (double)c.X - a.X, cy = (double)c.Y - a.Y, cz = (double)c.Z - a.Z;
            double nx = by * cz - bz * cy, ny = bz * cx - bx * cz, nz = bx * cy - by * cx;
            surfaceArea += Math.Sqrt(nx * nx + ny * ny + nz * nz) / 2;
            sixTimesVolume += ((double)a.X - volumeOrigin.X) * nx + ((double)a.Y - volumeOrigin.Y) * ny
                + ((double)a.Z - volumeOrigin.Z) * nz;
            if (NearBed(a.Z) && NearBed(b.Z) && NearBed(c.Z))
            {
                if (nz < 0) projectedArea += -nz / 2;
            }
        }
        Vector3 size = max - min;
        if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
            throw new InvalidDataException("The STL has no three-dimensional bounds.");
        ct.ThrowIfCancellationRequested();
        return new PrintableStlViewport(points, min, max, (int)count,
            bedFaceProjectionMm2: NearBed(min.Z) ? projectedArea : null,
            meshSurfaceAreaMm2: surfaceArea, signedVolumeMm3: sixTimesVolume / 6);

        static bool NearBed(float z) => Math.Abs(z) <= BedToleranceMm;
        static bool InBounds(float value) => float.IsFinite(value) && Math.Abs(value) <= 400;
    }

    internal const int MaximumTopologyTriangles = 40_000;

    // Evaluate exact emitted coordinates, never the decimated drawing. The cap bounds
    // allocations for edge/fan verification; exceeding it gives no topology observation.
    internal static PrintableTopologyObservation ObserveTopology(ReadOnlySpan<byte> bytes,
        string? expectedSha256, string actualSha256, CancellationToken ct = default)
        => ObserveTopology(bytes, expectedSha256, actualSha256, out _, ct);

    internal static PrintableTopologyObservation ObserveTopology(ReadOnlySpan<byte> bytes,
        string? expectedSha256, string actualSha256, out int? shellCount, CancellationToken ct = default)
    {
        shellCount = null;
        ct.ThrowIfCancellationRequested();
        if (!MatchesReceipt(expectedSha256, actualSha256) || bytes.Length < Prefix)
            return PrintableTopologyObservation.NotChecked;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4));
        if (count < 4 || Prefix + TriangleBytes * (long)count != bytes.Length)
            return PrintableTopologyObservation.Issue;
        if (count > MaximumTopologyTriangles) return PrintableTopologyObservation.NotChecked;
        var vertices = new Vector3[(int)count * 3];
        var triangles = new (int, int, int)[(int)count];
        for (int i = 0; i < triangles.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            for (int j = 0; j < 3; j++)
            {
                var cell = bytes.Slice(Prefix + TriangleBytes * i + 12 + j * 12, 12);
                vertices[i * 3 + j] = new(BinaryPrimitives.ReadSingleLittleEndian(cell),
                    BinaryPrimitives.ReadSingleLittleEndian(cell[4..]), BinaryPrimitives.ReadSingleLittleEndian(cell[8..]));
            }
            triangles[i] = (i * 3, i * 3 + 1, i * 3 + 2);
        }
        return PrintableStlTopology.InspectClosedShells(vertices, triangles, ct, out shellCount) is null
            ? PrintableTopologyObservation.Closed : PrintableTopologyObservation.Issue;
    }

    // A single exact cross-section line, not a fit test. Call only with the
    // held bytes of this viewport after verifying the receipt and one closed shell.
    internal double? MeasureCenteredGap(ReadOnlySpan<byte> bytes, double heightAboveBaseMm,
        PrintableGapAxis axis, CancellationToken ct) =>
        MeasureGapAtPoint(bytes, heightAboveBaseMm, axis, 0, 0, requireSingleGap: true, ct);

    // Offsets specify the chosen point in world X/Y relative to the unsampled
    // bounds center, not a presumed hole center or an absolute STL origin.
    internal double? MeasureGapAtPoint(ReadOnlySpan<byte> bytes, double heightAboveBaseMm,
        PrintableGapAxis axis, double xOffsetMm, double yOffsetMm, CancellationToken ct) =>
        MeasureGapAtPoint(bytes, heightAboveBaseMm, axis, xOffsetMm, yOffsetMm, requireSingleGap: false, ct);

    /// <summary>Three sampled sections only. Does not prove a continuous opening, diameter or printable fit.</summary>
    internal PrintableGapProfile? MeasureGapProfile(ReadOnlySpan<byte> bytes, double lowerHeightMm, double upperHeightMm,
        PrintableGapAxis axis, (double X, double Y)? offsets, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        double middle = lowerHeightMm + (upperHeightMm - lowerHeightMm) / 2;
        if (!(0 < lowerHeightMm && lowerHeightMm < middle && middle < upperHeightMm
            && upperHeightMm < (double)_max.Z - _min.Z)
            || axis is not (PrintableGapAxis.X or PrintableGapAxis.Y) || !HasGapTriangleInventory(bytes)
            || (offsets is { } point && (!double.IsFinite(point.X) || !double.IsFinite(point.Y)))) return null;

        var lower = new PrintableGapSection(lowerHeightMm, MeasureGapAtPoint(bytes, lowerHeightMm, axis,
            offsets?.X ?? 0, offsets?.Y ?? 0, requireSingleGap: offsets is null, ct));
        var center = new PrintableGapSection(middle, MeasureGapAtPoint(bytes, middle, axis,
            offsets?.X ?? 0, offsets?.Y ?? 0, requireSingleGap: offsets is null, ct));
        var upper = new PrintableGapSection(upperHeightMm, MeasureGapAtPoint(bytes, upperHeightMm, axis,
            offsets?.X ?? 0, offsets?.Y ?? 0, requireSingleGap: offsets is null, ct));
        ct.ThrowIfCancellationRequested();
        return new(lower, center, upper);
    }

    private bool HasGapTriangleInventory(ReadOnlySpan<byte> bytes) =>
        TriangleCount is > 0 and <= MaximumTopologyTriangles
        && bytes.Length == Prefix + TriangleBytes * TriangleCount
        && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4)) == TriangleCount;

    private double? MeasureGapAtPoint(ReadOnlySpan<byte> bytes, double heightAboveBaseMm,
        PrintableGapAxis axis, double xOffsetMm, double yOffsetMm, bool requireSingleGap, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (axis is not (PrintableGapAxis.X or PrintableGapAxis.Y) || !double.IsFinite(heightAboveBaseMm) || heightAboveBaseMm <= 0 ||
            heightAboveBaseMm >= (double)_max.Z - _min.Z ||
            !HasGapTriangleInventory(bytes)) return null;

        double probeX = ((double)_min.X + _max.X) / 2 + xOffsetMm;
        double probeY = ((double)_min.Y + _max.Y) / 2 + yOffsetMm;
        const double edgeToleranceMm = 1e-8;
        if (!(probeX > _min.X + edgeToleranceMm && probeX < _max.X - edgeToleranceMm
            && probeY > _min.Y + edgeToleranceMm && probeY < _max.Y - edgeToleranceMm)) return null;
        bool alongX = axis == PrintableGapAxis.X;
        double targetY = alongX ? probeY : probeX;
        double targetZ = _min.Z + heightAboveBaseMm;
        double selectedX = alongX ? probeX : probeY;
        // Bound both persistent stack space and the amount of crossing sorting.
        Span<(double X, int Direction)> crossings = stackalloc (double, int)[64];
        int crossingLimit = requireSingleGap ? 4 : crossings.Length;
        int n = 0;
        for (int face = 0; face < TriangleCount; face++)
        {
            if ((face & 255) == 0) ct.ThrowIfCancellationRequested();
            int offset = Prefix + TriangleBytes * face + 12;
            var a = Point(bytes.Slice(offset, 12));
            var b = Point(bytes.Slice(offset + 12, 12));
            var c = Point(bytes.Slice(offset + 24, 12));
            if (targetY < Math.Min(a.Y, Math.Min(b.Y, c.Y)) - edgeToleranceMm ||
                targetY > Math.Max(a.Y, Math.Max(b.Y, c.Y)) + edgeToleranceMm ||
                targetZ < Math.Min(a.Z, Math.Min(b.Z, c.Z)) - edgeToleranceMm ||
                targetZ > Math.Max(a.Z, Math.Max(b.Z, c.Z)) + edgeToleranceMm) continue;

            double area = Cross(b.Y - a.Y, b.Z - a.Z, c.Y - a.Y, c.Z - a.Z);
            var ab = Edge(a, b);
            var bc = Edge(b, c);
            var ca = Edge(c, a);
            double largest = Math.Max(ab.Tolerance, Math.Max(bc.Tolerance, ca.Tolerance));
            int direction = area >= 0 ? 1 : -1;
            if (area != 0 && (ab.Side * direction < -ab.Tolerance || bc.Side * direction < -bc.Tolerance ||
                ca.Side * direction < -ca.Tolerance)) continue;
            if (Math.Abs(area) <= largest)
            {
                // In the YZ projection this triangle is a point, segment or
                // nearly degenerate. Its overlap is not an unambiguous crossing.
                if (area != 0 || (Math.Abs(ab.Side) <= ab.Tolerance && Math.Abs(bc.Side) <= bc.Tolerance &&
                    Math.Abs(ca.Side) <= ca.Tolerance)) return null;
                continue;
            }

            // Do not guess parity through a vertex, edge, or near-tangent face.
            if (Math.Abs(ab.Side) <= ab.Tolerance || Math.Abs(bc.Side) <= bc.Tolerance ||
                Math.Abs(ca.Side) <= ca.Tolerance || n == crossingLimit) return null;
            double x = (bc.Side * a.X + ca.Side * b.X + ab.Side * c.X) / area;
            if (!double.IsFinite(x)) return null;
            // A small bounded insertion sort keeps the exact crossing order.
            int at = n++;
            while (at > 0 && crossings[at - 1].X > x)
            {
                crossings[at] = crossings[at - 1];
                at--;
            }
            crossings[at] = (x, direction);
        }

        ct.ThrowIfCancellationRequested();
        if (n < 4 || (n & 1) != 0) return null;
        for (int i = 1; i < n; i++)
            if (crossings[i].X - crossings[i - 1].X <= edgeToleranceMm ||
                crossings[i].Direction == crossings[i - 1].Direction) return null;
        // A closed shell is outside before the first crossing. After sorting,
        // [0,1] is material; each [odd, next even] pair is an interior opening.
        // Never return exterior space, material, or a point on a boundary.
        for (int left = 1; left < n - 1; left += 2)
            if (crossings[left].X + edgeToleranceMm < selectedX && selectedX < crossings[left + 1].X - edgeToleranceMm)
                return crossings[left + 1].X - crossings[left].X;
        return null;

        // Treat the chosen horizontal axis as the probe's X and the other
        // horizontal axis as its fixed Y. Z stays relative to the same mesh base.
        (double X, double Y, double Z) Point(ReadOnlySpan<byte> raw)
        {
            double u = BinaryPrimitives.ReadSingleLittleEndian(raw);
            double v = BinaryPrimitives.ReadSingleLittleEndian(raw[4..]);
            return (alongX ? u : v, alongX ? v : u, BinaryPrimitives.ReadSingleLittleEndian(raw[8..]));
        }

        static double Cross(double ay, double az, double by, double bz) => ay * bz - az * by;

        (double Side, double Tolerance) Edge((double X, double Y, double Z) first,
            (double X, double Y, double Z) second)
        {
            double dy = second.Y - first.Y;
            double dz = second.Z - first.Z;
            return (Cross(dy, dz, targetY - first.Y, targetZ - first.Z),
                edgeToleranceMm * Math.Max(1, Math.Abs(dy) + Math.Abs(dz)));
        }
    }

    internal static PrintableStlViewport FromGlbMesh(ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices,
        ReadOnlySpan<GlbWireColorRun> colors = default)
    {
        if (positions.IsEmpty || indices.Length < 3 || indices.Length % 3 != 0)
            throw new InvalidDataException("A GLB preview requires complete triangles.");
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (Vector3 v in positions)
        {
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)
                || Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z))) > 1e15f)
                throw new InvalidDataException("GLB coordinates exceed the preview range.");
        }
        int count = indices.Length / 3, take = Math.Min(count, MaximumPreviewTriangles);
        var points = new Vector3[take * 3];
        int[]? sampledColors = colors.IsEmpty ? null : new int[take];
        if (sampledColors != null) Array.Fill(sampledColors, -1);
        int target = 0, color = 0;
        for (int i = 0; i < count; i++)
        {
            bool sample = (long)i * take / count != (long)(i + 1) * take / count;
            if (sample && sampledColors != null)
            {
                while (color < colors.Length && i >= colors[color].FirstTriangle + colors[color].TriangleCount) color++;
                if (color < colors.Length && i >= colors[color].FirstTriangle)
                    sampledColors[target / 3] = colors[color].Rgb;
            }
            for (int j = 0; j < 3; j++)
            {
                int index = indices[3 * i + j];
                if ((uint)index >= (uint)positions.Length)
                    throw new InvalidDataException("The GLB triangle references a missing vertex.");
                // Frame the indexed mesh, including triangles not sampled for drawing.
                // Unreferenced accessor positions cannot change the visible extent.
                Vector3 point = ToZUp(positions[index]);
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
                if (sample) points[target++] = point;
            }
        }
        Vector3 size = max - min;
        float span = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (span < 1e-10f) throw new InvalidDataException("The GLB geometry has no visible extent.");
        return new PrintableStlViewport(points, min, max, count, sampledColors);

        static Vector3 ToZUp(Vector3 point) => new(point.X, -point.Z, point.Y);
    }

    internal static bool MatchesReceipt(string? expected, string actual) =>
        expected is { Length: 64 } && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    internal Vector2? PickTop(int width, int height, float zoom, double pixelX, double pixelY, Vector2 pan = default)
    {
        if (PickTopProjected(width, height, zoom, pixelX, pixelY, pan) is not { } point
            || Math.Abs(point.X) > 90 || Math.Abs(point.Y) > 90)
            return null;
        return new((float)Math.Round(point.X, 1), (float)Math.Round(point.Y, 1));
    }

    /// <summary>Projected XY offset from the bounds center. This does not intersect the surface or prove material exists.</summary>
    internal (double X, double Y)? PickTopProjected(
        int width, int height, float zoom, double pixelX, double pixelY, Vector2 pan = default) =>
        PickOrthographicProjected(null, width, height, zoom, pixelX, pixelY, pan);

    /// <summary>Offsets in the displayed XY, XZ or YZ plane; not a surface hit test.</summary>
    internal (double X, double Y)? PickOrthographicProjected(AxisView? elevation,
        int width, int height, float zoom, double pixelX, double pixelY, Vector2 pan = default, bool includeRasterEdge = false)
    {
        var limits = elevation switch
        {
            null or AxisView.Bottom => new Vector2(SizeMm.X, SizeMm.Y),
            AxisView.Front or AxisView.Rear => new Vector2(SizeMm.X, SizeMm.Z),
            AxisView.Side or AxisView.OppositeSide => new Vector2(SizeMm.Y, SizeMm.Z),
            _ => default
        };
        if (limits.X <= 0 || limits.Y <= 0 || width <= 0 || height <= 0 || !float.IsFinite(zoom)
            || !double.IsFinite(pixelX) || !double.IsFinite(pixelY)
            || pixelX < 0 || pixelY < 0 || pixelX >= width || pixelY >= height)
            return null;
        float scale = Scale(width, height, zoom);
        if (!float.IsFinite(scale) || scale <= 0) return null;
        pan = ClampPan(width, height, pan);
        double x = (pixelX - width / 2.0 - pan.X) / scale, y = (height / 2.0 + pan.Y - pixelY) / scale;
        double halfX = limits.X / 2.0, halfY = limits.Y / 2.0;
        // A rendered edge can round outward by half a raster pixel. This
        // read-only ruler allowance never extends the measured model bounds.
        double tolerance = includeRasterEdge ? 0.5 / scale : 0;
        if (Math.Abs(x) > halfX + tolerance || Math.Abs(y) > halfY + tolerance)
            return null;
        return (Math.Clamp(x, -halfX, halfX), Math.Clamp(y, -halfY, halfY));
    }

    internal readonly record struct RevisionReviewSelection(bool Hole, Vector2? PickedCenter)
    {
        internal static RevisionReviewSelection? Capture(
            bool hole, bool ownsReview, bool canEdit, bool rulerActive, bool pickActive, bool isTopView, Vector2? picked)
        {
            if (!ownsReview || !canEdit || rulerActive) return null;
            if (!hole) return new(false, null);
            if (!pickActive) return picked is null ? new(true, null) : null;
            return isTopView && picked is { } point && float.IsFinite(point.X) && float.IsFinite(point.Y)
                ? new(true, point) : null;
        }
    }

    internal readonly record struct TopRuler((double X, double Y)? First = null, (double X, double Y)? Second = null)
    {
        internal TopRuler Add((double X, double Y) point) =>
            First is not null && Second is null ? new(First, point) : new(First: point);

        internal TopRuler UndoLast() => Second is not null ? new(First: First) : default;

        internal TopRuler Reflect(bool vertical) => new(ReflectPoint(First, vertical), ReflectPoint(Second, vertical));

        private static (double X, double Y)? ReflectPoint((double X, double Y)? point, bool vertical) =>
            point is { } p ? vertical ? (p.X, -p.Y) : (-p.X, p.Y) : null;

        /// <summary>Unsigned angle to the projected horizontal axis, not a surface slope.</summary>
        internal double? ProjectedInclinationDegrees()
        {
            if (First is not { } a || Second is not { } b) return null;
            double x = Math.Abs(b.X - a.X), y = Math.Abs(b.Y - a.Y);
            if (!double.IsFinite(x) || !double.IsFinite(y) || (x == 0 && y == 0)) return null;
            return Math.Atan2(y, x) * (180 / Math.PI);
        }

        internal (double Distance, double XSpan, double YSpan)? Measure()
        {
            if (First is not { } a || Second is not { } b) return null;
            double x = Math.Abs(b.X - a.X), y = Math.Abs(b.Y - a.Y);
            return (Math.Sqrt(x * x + y * y), x, y);
        }
    }

    /// <summary>Draw the selected distance guide in the preview bitmap only.</summary>
    internal void DrawRulerGuideInto(TopRuler ruler, Span<byte> bgra, int width, int height, float zoom, Vector2 pan)
    {
        if (ruler.First is not { } a || ruler.Second is not { } b || !float.IsFinite(zoom)) return;
        Vector2 first = ProjectOrthographic(width, height, zoom, new((float)a.X, (float)a.Y), pan);
        Vector2 second = ProjectOrthographic(width, height, zoom, new((float)b.X, (float)b.Y), pan);
        DrawProjectedRulerGuide(bgra, width, height, first, second);
    }

    internal static void DrawProjectedRulerGuide(Span<byte> bgra, int width, int height, Vector2 a, Vector2 b)
    {
        if (width <= 0 || height <= 0 || width > bgra.Length / 4 / height
            || !float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y)
            || a == b) return;

        // Clip before rasterizing: a panned/zoomed pair may cross the frame
        // even with both endpoints outside. Never iterate the off-screen span.
        double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
        double first = 0, last = 1;
        if (!Clip(-dx, a.X) || !Clip(dx, (double)width - 1 - a.X)
            || !Clip(-dy, a.Y) || !Clip(dy, (double)height - 1 - a.Y)) return;

        double length = Math.Max(Math.Abs(dx), Math.Abs(dy));
        // Rounding in clipping must not put the work beyond the raster dimensions.
        int steps = (int)Math.Min(Math.Ceiling(length * (last - first)), Math.Max(width, height));
        for (int i = 0; i <= steps; i++)
        {
            double time = steps == 0 ? first : first + (last - first) * i / steps;
            if (length * time % 8 >= 5) continue;
            int x = (int)Math.Round(a.X + dx * time), y = (int)Math.Round(a.Y + dy * time);
            if ((uint)x >= (uint)width || (uint)y >= (uint)height) continue;
            int pixel = (y * width + x) * 4;
            bgra[pixel] = 255;
            bgra[pixel + 1] = 220;
            bgra[pixel + 2] = 40;
            bgra[pixel + 3] = 255;
        }

        bool Clip(double direction, double edge)
        {
            if (direction == 0) return edge >= 0;
            double limit = edge / direction;
            if (direction < 0) first = Math.Max(first, limit);
            else last = Math.Min(last, limit);
            return first <= last;
        }
    }

    // All orthographic planes share the same pixel transform after selecting
    // their two visible coordinates. Hidden depth never enters the ruler.
    internal Vector2 ProjectTop(int width, int height, float zoom, Vector2 offset, Vector2 pan = default) =>
        ProjectOrthographic(width, height, zoom, offset, pan);

    internal Vector2 ProjectOrthographic(int width, int height, float zoom, Vector2 offset, Vector2 pan = default)
    {
        float scale = Scale(width, height, zoom);
        pan = ClampPan(width, height, pan);
        return new(width / 2f + pan.X + offset.X * scale, height / 2f + pan.Y - offset.Y * scale);
    }

    /// <summary>Keep the keyboard ruler cursor on the addressable preview pixels.</summary>
    internal static Vector2 MoveRulerCursor(int width, int height, Vector2 current, Vector2 delta)
    {
        if (width <= 0 || height <= 0) return Vector2.Zero;
        if (!float.IsFinite(current.X) || !float.IsFinite(current.Y)) current = new(width / 2f, height / 2f);
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y)) delta = default;
        return new(Math.Clamp(current.X + delta.X, 0, width - 1), Math.Clamp(current.Y + delta.Y, 0, height - 1));
    }

    /// <summary>Pan offsets are screen pixels, with the origin kept inside the viewport.</summary>
    internal static Vector2 ClampPan(int width, int height, Vector2 pan)
    {
        if (width <= 0 || height <= 0 || !float.IsFinite(pan.X) || !float.IsFinite(pan.Y)) return Vector2.Zero;
        return new(Math.Clamp(pan.X, -width * 0.4f, width * 0.4f), Math.Clamp(pan.Y, -height * 0.4f, height * 0.4f));
    }

    // Windows reports 120 delta units per detent; high-resolution wheels may
    // report a fraction and coalesced input may report multiple detents.
    internal static double ZoomForVerticalWheel(double zoom, double minimum, double maximum, int delta)
    {
        return Math.Clamp(zoom * Math.Pow(1.1, delta / 120d), minimum, maximum);
    }

    internal static Vector2 PanForAnchoredZoom(int width, int height, Vector2 pan, Vector2 anchor,
        float previousZoom, float nextZoom)
    {
        pan = ClampPan(width, height, pan);
        if (width <= 0 || height <= 0 || !float.IsFinite(anchor.X) || !float.IsFinite(anchor.Y)
            || anchor.X < 0 || anchor.X >= width || anchor.Y < 0 || anchor.Y >= height
            || !float.IsFinite(previousZoom) || !float.IsFinite(nextZoom)) return pan;
        float scaleRatio = Math.Clamp(nextZoom, 0.65f, 2.5f) / Math.Clamp(previousZoom, 0.65f, 2.5f);
        if (scaleRatio == 1) return pan; // A wheel tick at the zoom limit must not drift.
        var center = new Vector2(width * 0.5f, height * 0.5f);
        return ClampPan(width, height, pan + (anchor - center - pan) * (1 - scaleRatio));
    }

    private float Scale(int width, int height, float zoom) =>
        Math.Min(width, height) * 0.67f / _span * Math.Clamp(zoom, 0.65f, 2.5f);

    internal enum AxisView { Front, Side, Bottom, Rear, OppositeSide, Top }

    /// <summary>Exact opposite views of one projection, not unrelated coordinate planes.</summary>
    internal static bool TryOppositeOrthographic(AxisView? current, out AxisView? opposite)
    {
        opposite = current switch
        {
            null => AxisView.Bottom,
            AxisView.Bottom => null,
            AxisView.Front => AxisView.Rear,
            AxisView.Rear => AxisView.Front,
            AxisView.Side => AxisView.OppositeSide,
            AxisView.OppositeSide => AxisView.Side,
            _ => null
        };
        return current is null or AxisView.Bottom or AxisView.Front or AxisView.Rear or AxisView.Side or AxisView.OppositeSide;
    }

    /// <summary>Front/rear and side/opposite-side mirror the horizontal coordinate;
    /// top/bottom mirror the vertical coordinate. Keep the hidden depth out.</summary>
    internal static bool TryReflectOrthographic(AxisView? from, AxisView? to, out bool vertical)
    {
        vertical = from is null or AxisView.Bottom;
        return TryOppositeOrthographic(from, out AxisView? opposite) && to == opposite;
    }

    internal static (Vector2 Pan, Vector2 Cursor) ReflectRulerFraming(
        int width, int height, Vector2 pan, Vector2 cursor, bool vertical)
    {
        pan = ClampPan(width, height, pan);
        cursor = MoveRulerCursor(width, height, cursor, default);
        if (width <= 0 || height <= 0) return default;
        // Pan follows the continuous projection center. The keyboard cursor
        // mirrors across addressable pixels (0..size-1), so edge flips are reversible.
        return vertical
            ? (new(pan.X, -pan.Y), new(cursor.X, height - 1 - cursor.Y))
            : (new(-pan.X, pan.Y), new(width - 1 - cursor.X, cursor.Y));
    }

    internal void RenderInto(byte[] frame, int width, int height, float yaw, float pitch, float zoom, Vector2 pan = default)
        => RenderWithSpan(frame, width, height, yaw, pitch, zoom, pan, _span);

    // Exact Z-up elevations: front shows X/Z, side shows Y/Z. Using explicit
    // basis vectors prevents the hidden depth axis from leaking into height.
    // Rear reverses X and viewing depth while keeping Z up.
    // Bottom keeps X to the right and reverses Y and viewing depth.
    internal void RenderAxisInto(AxisView axis, byte[] frame, int width, int height, float zoom, Vector2 pan = default)
        => RenderWithSpan(frame, width, height, 0, 0, zoom, pan, _span, AxisProjection(axis));

    private static Matrix4x4 AxisProjection(AxisView axis) => axis switch
    {
        AxisView.Top => Matrix4x4.Identity,
        AxisView.Front => new(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1),
        AxisView.Side => new(0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1),
        AxisView.OppositeSide => new(0, 0, -1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1),
        AxisView.Rear => new(-1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1),
        AxisView.Bottom => new(1, 0, 0, 0, 0, -1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(axis))
    };

    // Keep scale identical whichever version is visible. A centered
    // comparison is useful for shape; a joint frame also shows placement.
    internal void RenderComparisonInto(PrintableStlViewport other, byte[] frame, int width, int height,
        float yaw, float pitch, float zoom, Vector2 pan = default, bool keepModelPositions = false, AxisView? axis = null)
    {
        Matrix4x4? projection = axis is { } knownAxis ? AxisProjection(knownAxis) : null;
        if (!keepModelPositions)
        {
            RenderWithSpan(frame, width, height, yaw, pitch, zoom, pan, Math.Max(SizeMm.Length(), other.SizeMm.Length()), projection);
            return;
        }

        // Use the full indexed bounds, not only the drawn sample. A joint
        // diagonal fits both versions under arbitrary camera rotation.
        Vector3 min = Vector3.Min(_min, other._min);
        Vector3 extent = Vector3.Max(_max, other._max) - min;
        RenderWithSpan(frame, width, height, yaw, pitch, zoom, pan, extent.Length(), projection,
            frameCenter: min + extent * 0.5f);
    }

    private void RenderWithSpan(byte[] frame, int width, int height, float yaw, float pitch, float zoom, Vector2 pan, float fitSpan,
        Matrix4x4? projection = null, Vector3? frameCenter = null)
    {
        if (width is < 32 or > 512 || height is < 32 or > 512)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (frame.Length != width * height * 4)
            throw new ArgumentException("The BGRA buffer does not match the preview dimensions.", nameof(frame));
        if (!float.IsFinite(yaw) || !float.IsFinite(pitch) || !float.IsFinite(zoom))
            throw new ArgumentException("The camera values must be finite.");
        pan = ClampPan(width, height, pan);
        float scale = Math.Min(width, height) * 0.67f / fitSpan * Math.Clamp(zoom, 0.65f, 2.5f);
        const float radians = MathF.PI / 180;
        Matrix4x4 rotation = projection ?? (Matrix4x4.CreateRotationZ(yaw % 360 * radians)
            * Matrix4x4.CreateRotationX(Math.Clamp(pitch, -89, 89) * radians));
        // Position the model in the common camera, without changing its
        // local wire shading or re-transforming the geometry.
        Vector3 positioned = frameCenter is Vector3 center
            ? Vector3.Transform(_center - center, rotation) : default;
        const uint bgra = 0xff10151c;
        MemoryMarshal.Cast<byte, uint>(frame.AsSpan()).Fill(
            BitConverter.IsLittleEndian ? bgra : BinaryPrimitives.ReverseEndianness(bgra));

        for (int i = 0; i < _triangles.Length; i += 3)
        {
            Vector3 a = Rotate(_triangles[i]), b = Rotate(_triangles[i + 1]), c = Rotate(_triangles[i + 2]);
            byte light = (byte)Math.Clamp(150 + (a.Z + b.Z + c.Z) * 32 / _span, 100, 220);
            int rgb = _wireColors?[i / 3] ?? -1;
            byte blue = rgb < 0 ? light : Tint(rgb & 255, light);
            byte green = rgb < 0 ? (byte)(light * 0.82) : Tint((rgb >> 8) & 255, light);
            byte red = rgb < 0 ? (byte)(light * 0.55) : Tint((rgb >> 16) & 255, light);
            Draw(a, b, blue, green, red);
            Draw(b, c, blue, green, red);
            Draw(c, a, blue, green, red);
        }

        Vector3 Rotate(Vector3 value) => Vector3.Transform(value - _center, rotation);

        // Even a black material keeps a visible wire against the viewport background.
        static byte Tint(int channel, byte light) => (byte)(48 + channel * light * 3 / (255 * 4));

        void Draw(Vector3 from, Vector3 to, byte blue, byte green, byte red)
        {
            float x = width * 0.5f + pan.X + (from.X + positioned.X) * scale,
                y = height * 0.5f + pan.Y - (from.Y + positioned.Y) * scale;
            float dx = (to.X - from.X) * scale, dy = (from.Y - to.Y) * scale;
            int steps = Math.Clamp((int)MathF.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy))), 1, 1200);
            int first = 0, last = steps;
            if (x < 0 || x >= width || y < 0 || y >= height
                || x + dx < 0 || x + dx >= width || y + dy < 0 || y + dy >= height)
            {
                double begin = 0, end = 1;
                // Clip conservatively before rasterization, without changing
                // the step grid, order, interpolation, or per-pixel rounding.
                if (!IntersectViewport(x, dx, width, ref begin, ref end)
                    || !IntersectViewport(y, dy, height, ref begin, ref end))
                    return;
                first = Math.Max(0, (int)Math.Floor(begin * steps) - 1);
                last = Math.Min(steps, (int)Math.Ceiling(end * steps) + 1);
            }
            for (int i = first; i <= last; i++)
            {
                float t = (float)i / steps;
                int px = (int)MathF.Round(x + dx * t), py = (int)MathF.Round(y + dy * t);
                if ((uint)px >= (uint)width || (uint)py >= (uint)height) continue;
                int index = (py * width + px) * 4;
                frame[index] = Math.Max(frame[index], blue);
                frame[index + 1] = Math.Max(frame[index + 1], green);
                frame[index + 2] = Math.Max(frame[index + 2], red);
            }
        }
    }

    private static bool IntersectViewport(float origin, float delta, int extent, ref double begin, ref double end)
    {
        // Screen coordinates are bounded by the fitted preview scale. A
        // full-pixel guard is wider than half-pixel rounding and float error.
        const double lower = -1;
        double upper = extent;
        if (delta == 0) return origin >= lower && origin <= upper;
        double lo = (lower - origin) / delta, hi = (upper - origin) / delta;
        if (lo > hi) (lo, hi) = (hi, lo);
        begin = Math.Max(begin, lo);
        end = Math.Min(end, hi);
        return begin <= end;
    }
}
