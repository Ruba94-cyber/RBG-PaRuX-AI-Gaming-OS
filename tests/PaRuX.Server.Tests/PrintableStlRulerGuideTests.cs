using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlRulerGuideTests
{
    private static readonly byte[] Guide = [255, 220, 40, 255];

    [Fact]
    public void Projected_guide_clips_two_offscreen_ends_and_keeps_visible_dashes()
    {
        const int width = 64, height = 29;
        byte[] backing = Enumerable.Repeat((byte)77, width * height * 4 + 8).ToArray();
        PrintableStlViewport.DrawProjectedRulerGuide(backing.AsSpan(4, width * height * 4),
            width, height, new(-22, 13), new(91, 13));
        int[] ink = Enumerable.Range(0, width).Where(x => IsGuide(backing.AsSpan(4), width, x, 13)).ToArray();
        Assert.InRange(ink.Length, 30, 48);
        Assert.InRange(ink[0], 0, 4);
        Assert.InRange(ink[^1], width - 5, width - 1);
        Assert.True(ink.Zip(ink.Skip(1)).Any(pair => pair.Second - pair.First > 1));
        for (int y = 0; y < height; y++)
            if (y != 13) Assert.All(backing.Skip(4 + y * width * 4).Take(width * 4), v => Assert.Equal(77, v));
        Assert.All(backing[..4], v => Assert.Equal(77, v));
        Assert.All(backing[^4..], v => Assert.Equal(77, v));
    }

    [Fact]
    public void Diagonal_crossing_is_drawn_and_wholly_outside_or_nonfinite_segments_draw_nothing()
    {
        const int width = 56, height = 48;
        var frame = new byte[width * height * 4];
        PrintableStlViewport.DrawProjectedRulerGuide(frame, width, height, new(-20, -20), new(70, 70));
        int ink = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            if (IsGuide(frame, width, x, y))
            {
                Assert.Equal(x, y);
                ink++;
            }
        Assert.InRange(ink, 25, 34);

        byte[] original = frame.ToArray();
        PrintableStlViewport.DrawProjectedRulerGuide(frame, width, height, new(-200, -1), new(200, -1));
        PrintableStlViewport.DrawProjectedRulerGuide(frame, width, height, new(float.NaN, 1), new(3, 3));
        PrintableStlViewport.DrawProjectedRulerGuide(frame, width, height, new(3, 3), new(3, 3));
        PrintableStlViewport.DrawProjectedRulerGuide(frame.AsSpan(0, frame.Length - 1), width, height, new(1, 1), new(50, 40));
        Assert.Equal(original, frame);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Opposite_projection_keeps_the_same_measured_pair_and_reprojects_its_guide(bool vertical)
    {
        const int width = 160, height = 128;
        byte[] mesh = Mesh(), original = mesh.ToArray();
        var scene = PrintableStlViewport.Read(mesh);
        var ruler = new PrintableStlViewport.TopRuler().Add((-5, 2)).Add((7, 2));
        var pan = new Vector2(9, -4);
        var flipped = ruler.Reflect(vertical);
        var mirror = PrintableStlViewport.ReflectRulerFraming(width, height, pan, default, vertical).Pan;
        var pixels = new byte[width * height * 4];
        var opposite = new byte[pixels.Length];
        scene.DrawRulerGuideInto(ruler, pixels, width, height, 1.2f, pan);
        scene.DrawRulerGuideInto(flipped, opposite, width, height, 1.2f, mirror);
        Assert.Equal(ruler.Measure(), flipped.Measure());
        Assert.Equal(12d, ruler.Measure()!.Value.Distance);
        Assert.Equal(original, mesh);
        Vector2 center = scene.ProjectOrthographic(width, height, 1.2f, new(1, 2), pan);
        Vector2 flippedCenter = scene.ProjectOrthographic(width, height, 1.2f,
            vertical ? new(1, -2) : new(-1, 2), mirror);
        if (vertical) Assert.Equal(height, center.Y + flippedCenter.Y, 4);
        else Assert.Equal(width, center.X + flippedCenter.X, 4);
        Assert.Contains(Enumerable.Range(-5, 11), dx => IsGuide(pixels, width, (int)MathF.Round(center.X) + dx, (int)MathF.Round(center.Y)));
        Assert.Contains(Enumerable.Range(-5, 11), dx => IsGuide(opposite, width, (int)MathF.Round(flippedCenter.X) + dx, (int)MathF.Round(flippedCenter.Y)));
        var undone = new byte[pixels.Length];
        scene.DrawRulerGuideInto(ruler.UndoLast(), undone, width, height, 1.2f, pan);
        Assert.All(undone, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Guide_is_drawn_behind_markers_only_for_a_live_orthographic_measurement()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("void Draw()", StringComparison.Ordinal);
        int phase = source.IndexOf("if (ruler.IsChecked == true && CanMeasureProjection())", start, StringComparison.Ordinal);
        int guide = source.IndexOf("scene.DrawRulerGuideInto(rulerSelection, frame, width, height, (float)zoom.Value, pan);", phase, StringComparison.Ordinal);
        int marker = source.IndexOf("DrawRulerPoint(rulerSelection.First)", phase, StringComparison.Ordinal);
        Assert.True(start >= 0 && phase > start && guide > phase && marker > guide);
        Assert.Contains("not a surface measurement.", source);
    }

    private static bool IsGuide(ReadOnlySpan<byte> bgra, int width, int x, int y) =>
        bgra.Slice((y * width + x) * 4, 4).SequenceEqual(Guide);

    private static byte[] Mesh()
    {
        Vector3[] vertices = [new(-15,-10,-4), new(15,-10,-4), new(15,10,-4), new(-15,10,-4),
            new(-15,-10,4), new(15,-10,4), new(15,10,4), new(-15,10,4)];
        int[] corners = [0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,1,5, 0,5,4, 1,2,6, 1,6,5, 2,3,7, 2,7,6, 3,0,4, 3,4,7];
        byte[] bytes = new byte[84 + corners.Length / 3 * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)(corners.Length / 3));
        for (int i = 0; i < corners.Length; i++)
        {
            var p = vertices[corners[i]];
            int offset = 84 + 50 * (i / 3) + 12 + 12 * (i % 3);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset), p.X);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 4), p.Y);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 8), p.Z);
        }
        return bytes;
    }
}
