using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace PaRuX.Server;

/// <summary>A small shaded picture of a binary STL, so the owner sees the shape before opening a slicer.</summary>
internal static class PrintablePreview
{
    private const int Size = 520;

    internal static byte[] RenderPng(byte[] stl, CancellationToken ct, Action? afterProjectionForTests = null)
    {
        ct.ThrowIfCancellationRequested();
        int count = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80));
        // Looking from the front right, slightly above.
        Vector3 forward = Vector3.Normalize(new Vector3(-0.55f, 0.72f, -0.5f));
        Vector3 right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitZ));
        Vector3 up = Vector3.Cross(right, forward);
        Vector3 light = Vector3.Normalize(new Vector3(0.4f, -0.7f, 0.8f));

        var points = new Vector3[count * 3];
        var shade = new float[count];
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        for (int t = 0; t < count; t++)
        {
            if ((t & 1023) == 0) ct.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> record = stl.AsSpan(84 + t * 50, 48);
            shade[t] = 0.3f + 0.7f * MathF.Max(0, Vector3.Dot(Read(record), light));
            for (int v = 0; v < 3; v++)
            {
                Vector3 p = Read(record[(12 + v * 12)..]);
                var view = new Vector3(Vector3.Dot(p, right), Vector3.Dot(p, up), Vector3.Dot(p, forward));
                points[t * 3 + v] = view;
                min = Vector2.Min(min, new(view.X, view.Y));
                max = Vector2.Max(max, new(view.X, view.Y));
            }
        }

        afterProjectionForTests?.Invoke();
        ct.ThrowIfCancellationRequested();
        float scale = (Size - 40) / MathF.Max(0.001f, MathF.Max(max.X - min.X, max.Y - min.Y));
        Vector2 middle = (min + max) / 2;
        var depth = new float[Size * Size];
        Array.Fill(depth, float.MaxValue);
        var rgb = new byte[Size * Size * 3];
        for (int i = 0; i < Size * Size; i++) (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = (28, 30, 36);

        Span<Vector3> s = stackalloc Vector3[3];
        for (int t = 0; t < count; t++)
        {
            if ((t & 63) == 0) ct.ThrowIfCancellationRequested();
            for (int v = 0; v < 3; v++)
            {
                Vector3 p = points[t * 3 + v];
                s[v] = new(Size / 2f + (p.X - middle.X) * scale, Size / 2f - (p.Y - middle.Y) * scale, p.Z);
            }
            float area = Edge(s[0], s[1], s[2].X, s[2].Y);
            if (MathF.Abs(area) < 1e-6f) continue;
            int x0 = Math.Max(0, (int)MathF.Min(s[0].X, MathF.Min(s[1].X, s[2].X))),
                x1 = Math.Min(Size - 1, (int)MathF.Ceiling(MathF.Max(s[0].X, MathF.Max(s[1].X, s[2].X)))),
                y0 = Math.Max(0, (int)MathF.Min(s[0].Y, MathF.Min(s[1].Y, s[2].Y))),
                y1 = Math.Min(Size - 1, (int)MathF.Ceiling(MathF.Max(s[0].Y, MathF.Max(s[1].Y, s[2].Y))));
            for (int y = y0; y <= y1; y++)
            {
                if ((y & 31) == 0) ct.ThrowIfCancellationRequested();
                for (int x = x0; x <= x1; x++)
                {
                    float a = Edge(s[1], s[2], x + 0.5f, y + 0.5f) / area, b = Edge(s[2], s[0], x + 0.5f, y + 0.5f) / area;
                    float c = 1 - a - b;
                    if (a < -0.001f || b < -0.001f || c < -0.001f) continue;
                    float z = a * s[0].Z + b * s[1].Z + c * s[2].Z;
                    int at = y * Size + x;
                    if (z >= depth[at]) continue;
                    depth[at] = z;
                    rgb[at * 3] = (byte)(232 * shade[t]);
                    rgb[at * 3 + 1] = (byte)(163 * shade[t]);
                    rgb[at * 3 + 2] = (byte)(76 * shade[t]);
                }
            }
        }
        return Png(rgb, ct);
    }

    private static Vector3 Read(ReadOnlySpan<byte> bytes) => new(BinaryPrimitives.ReadSingleLittleEndian(bytes),
        BinaryPrimitives.ReadSingleLittleEndian(bytes[4..]), BinaryPrimitives.ReadSingleLittleEndian(bytes[8..]));

    private static float Edge(Vector3 a, Vector3 b, float x, float y) => (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);

    private static byte[] Png(byte[] rgb, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var data = new MemoryStream();
        using (var zip = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < Size; y++)
            {
                if ((y & 15) == 0) ct.ThrowIfCancellationRequested();
                zip.WriteByte(0);
                zip.Write(rgb, y * Size * 3, Size * 3);
            }

        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Size);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Size);
        header[8] = 8; // bits per channel
        header[9] = 2; // RGB
        Chunk(png, "IHDR", header, ct);
        Chunk(png, "IDAT", data.ToArray(), ct);
        Chunk(png, "IEND", [], ct);
        ct.ThrowIfCancellationRequested();
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var typed = new byte[4 + body.Length];
        System.Text.Encoding.ASCII.GetBytes(type, typed);
        body.CopyTo(typed, 4);
        var word = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, body.Length);
        png.Write(word);
        png.Write(typed);
        uint crc = 0xFFFFFFFF;
        for (int index = 0; index < typed.Length; index++)
        {
            if ((index & 4095) == 0) ct.ThrowIfCancellationRequested();
            crc ^= typed[index];
            for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        png.Write(word);
    }
}
