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

    internal static string? CheckClosedSolid(ReadOnlySpan<byte> bytes)
    {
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

        return PrintableStlTopology.Validate(vertices, triangles, Vector3.Zero, CancellationToken.None);

        static bool WithinRange(float coordinate) => float.IsFinite(coordinate) && Math.Abs(coordinate) <= 400;
    }
}
