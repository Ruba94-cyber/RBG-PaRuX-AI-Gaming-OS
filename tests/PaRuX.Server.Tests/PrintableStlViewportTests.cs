using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlViewportTests
{
    [Theory]
    [InlineData(0.65f)]
    [InlineData(1f)]
    [InlineData(2.5f)]
    public void Ruler_measures_top_projection_after_zoom_and_pan_without_editing_stl_bytes(float zoom)
    {
        const int width = 420, height = 288;
        byte[] source = Mesh().Stl, original = source.ToArray();
        var scene = PrintableStlViewport.Read(source);
        var pan = new Vector2(17, -11);
        Vector2 a = scene.ProjectTop(width, height, zoom, new(1, -3), pan);
        Vector2 b = scene.ProjectTop(width, height, zoom, new(4, 1), pan);
        var ruler = new PrintableStlViewport.TopRuler();
        Assert.Null(ruler.Measure());
        var first = scene.PickTopProjected(width, height, zoom, a.X, a.Y, pan);
        Assert.NotNull(first);
        ruler = ruler.Add(first!.Value);
        Assert.Null(ruler.Measure());
        var second = scene.PickTopProjected(width, height, zoom, b.X, b.Y, pan);
        Assert.NotNull(second);
        ruler = ruler.Add(second!.Value);
        var measured = ruler.Measure()!.Value;
        Assert.InRange(measured.Distance, 4.9999, 5.0001);
        Assert.InRange(measured.XSpan, 2.9999, 3.0001);
        Assert.InRange(measured.YSpan, 3.9999, 4.0001);
        Assert.Equal(original, source);
        ruler = ruler.Add(second.Value);
        Assert.Equal(second, ruler.First);
        Assert.Null(ruler.Measure());
    }

    [Fact]
    public void Ruler_respects_viewport_bounds_without_relaxing_the_edit_coordinates()
    {
        const int width = 420, height = 288;
        var scene = PrintableStlViewport.FromGlbMesh(
            [new(-120, 0, 0), new(120, 0, -40), new(0, 1, 0)], [0, 1, 2]);
        Vector2 target = scene.ProjectTop(width, height, 1, new(110, 0));
        Assert.Null(scene.PickTop(width, height, 1, target.X, target.Y));
        Assert.InRange(scene.PickTopProjected(width, height, 1, target.X, target.Y)!.Value.X, 109.9999, 110.0001);
        Assert.Null(scene.PickTopProjected(width, height, 1, -1, 100));
        Assert.Null(scene.PickTopProjected(width, height, float.PositiveInfinity, 100, 100));
        Assert.Null(scene.PickTopProjected(width, height, 1, double.NaN, 100));
        var beyond = scene.ProjectTop(width, height, 1, new(121, 0));
        Assert.Null(scene.PickTopProjected(width, height, 1, beyond.X, beyond.Y));
    }

    [Fact]
    public void Chat_projected_ruler_is_a_separate_read_only_interaction()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.PrintableViewport.cs"));
        int enter = view.IndexOf("ruler.Checked +=", StringComparison.Ordinal);
        int leave = view.IndexOf("ruler.Unchecked +=", StringComparison.Ordinal);
        Assert.True(enter >= 0 && leave > enter);
        Assert.Contains("pick.IsEnabled = false", view[enter..leave]);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = false", view[enter..leave]);
        Assert.Contains("dialog.IsSecondaryButtonEnabled = false", view[enter..leave]);
        int pointerStart = view.IndexOf("image.PointerPressed +=", StringComparison.Ordinal);
        int moveRuler = view.IndexOf("PlaceRulerPoint(point.X, point.Y);", pointerStart, StringComparison.Ordinal);
        int pickHole = view.IndexOf("picked = scene.PickTop(", pointerStart, StringComparison.Ordinal);
        Assert.True(pointerStart >= 0 && moveRuler > pointerStart && pickHole > moveRuler);
        Assert.Contains("ruler.IsChecked == true && CanMeasureProjection()", view[pointerStart..moveRuler]);
        Assert.Contains("e.Handled = true;\n                return;", view[moveRuler..pickHole].Replace("\r\n", "\n"));
        Assert.Contains("pick.IsChecked == true && IsTopView()", view[moveRuler..pickHole]);

        int place = view.IndexOf("void PlaceRulerPoint(", StringComparison.Ordinal);
        int next = view.IndexOf("void UndoRulerPoint(", place, StringComparison.Ordinal);
        Assert.True(place >= 0 && next > place);
        string projected = view[place..next];
        Assert.Contains("if (!CanSelectRulerPoint()) return;", projected);
        Assert.Contains("scene.PickOrthographicProjected(axisView", projected);
        Assert.Contains("rulerSelection = rulerSelection.Add(location);", projected);
        Assert.DoesNotContain("ShowPrintableRevisionAsync", projected);
        Assert.Contains("&& CanMeasureProjection() && scope.IsCurrent();", view);
        Assert.Contains("if (!scope.IsCurrent() || ruler.IsChecked == true) return;", view);
        Assert.Contains("Projected {axes} only, not a surface measurement.", view);
    }

    [Fact]
    public void Preview_read_cancels_after_one_bounded_read_without_probing_the_tail()
    {
        using var cts = new CancellationTokenSource();
        using var stream = new CancelOnReadStream(cts);
        var failure = Assert.Throws<OperationCanceledException>(() =>
            PrintableStlViewport.ReadPreviewBytes(stream, 256 * 1024, cts.Token));
        Assert.Equal(cts.Token, failure.CancellationToken);
        Assert.Equal(1, stream.Reads);
        Assert.InRange(stream.Offered, 1, 64 * 1024);
    }

    [Fact]
    public void Preview_read_keeps_exact_bytes_and_refuses_truncation_or_growth()
    {
        byte[] source = Enumerable.Range(0, 130 * 1024).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream(source);
        Assert.Equal(source, PrintableStlViewport.ReadPreviewBytes(stream, source.Length, default));
        stream.Position = 0;
        Assert.Throws<EndOfStreamException>(() => PrintableStlViewport.ReadPreviewBytes(stream, source.Length + 1, default));
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.ReadPreviewBytes(stream, source.Length - 1, default));
    }

    [Fact]
    public void Retired_scope_refuses_to_parse_even_valid_binary_stl_bytes()
    {
        byte[] source = Mesh().Stl;
        var retired = new CancellationToken(canceled: true);
        Assert.Equal(retired, Assert.Throws<OperationCanceledException>(() =>
            PrintableStlViewport.Read(source, retired)).CancellationToken);
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cancellation) : MemoryStream
    {
        internal int Reads;
        internal int Offered;
        public override int Read(Span<byte> buffer)
        {
            Reads++;
            Offered = buffer.Length;
            cancellation.Cancel();
            return 1;
        }
        public override int ReadByte() => throw new InvalidOperationException("A cancelled read must not probe EOF.");
    }

    [Fact]
    public void Glb_comparison_camera_keeps_the_same_wire_pixel_under_a_wheel_anchor()
    {
        const int edge = 128;
        var scene = PrintableStlViewport.FromGlbMesh([new(-1, 0, 0), new(1, 0, 0), new(0, 0, -1)], [0, 1, 2]);
        var proposed = PrintableStlViewport.FromGlbMesh([new(-2, 0, 0), new(2, 0, 0), new(0, 0, -1)], [0, 1, 2]);
        Vector2 pan = new(0, 6);
        // Both models share the wider comparison span. This point lies on their common base edge.
        Vector2 anchor = new(78, 80.4f);
        Vector2 nextPan = PrintableStlViewport.PanForAnchoredZoom(edge, edge, pan, anchor, 1, 1.4f);
        var before = new byte[edge * edge * 4];
        var after = new byte[before.Length];
        scene.RenderComparisonInto(proposed, before, edge, edge, 0, 0, 1, pan);
        scene.RenderComparisonInto(proposed, after, edge, edge, 0, 0, 1.4f, nextPan);
        int pixel = ((int)anchor.Y * edge + (int)anchor.X) * 4;
        Assert.True(before[pixel] > 28);
        Assert.Equal(before[pixel], after[pixel]);
    }

    [Fact]
    public void Glb_shared_panel_passes_image_space_anchor_and_effective_zoom_into_the_camera()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "LocalGlbPreviewPanel.cs"));
        int begin = view.IndexOf("image.PointerWheelChanged +=", StringComparison.Ordinal);
        int end = view.IndexOf("Draw();", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string wheel = view[begin..end];
        int point = wheel.IndexOf("var wheelPoint = e.GetCurrentPoint(image);", StringComparison.Ordinal);
        Assert.True(point > 0);
        string admission = wheel[..point];
        Assert.Contains("e.Handled || !result.IsLoaded || result.Parent == null || pointer.HasValue", admission);
        Assert.Contains("!LocalGlbPreviewDirection.IsCurrent(ownsPreview)) return;", admission);
        Assert.Contains("pan = PrintableStlViewport.PanForAnchoredZoom(width, height, pan,", wheel);
        Assert.Contains("wheelPoint.Position.Y), (float)priorZoom, (float)zoom.Value);", wheel);
    }

    private static PrintableMesh Mesh()
    {
        var (mesh, _) = PrintableStlBuilder.Build([new("add", "box", 0, 0, 0, 27, 21, 5)]);
        return Assert.IsType<PrintableMesh>(mesh);
    }

    [Fact]
    public void Clipping_keeps_a_wire_that_crosses_the_viewport_with_both_endpoints_outside()
    {
        const int edge = 64;
        var scene = PrintableStlViewport.FromGlbMesh(
            [new(-1, 0, 0), new(1, 0, 0), new(0, 0, -1)], [0, 1, 2]);
        var frame = new byte[edge * edge * 4];
        scene.RenderInto(frame, edge, edge, 0, 0, 2.5f, new Vector2(0, -24));
        for (int x = 0; x < edge; x++)
            Assert.True(frame[(35 * edge + x) * 4] > 28, $"Missing clipped crossing at x={x}");
    }

    [Fact]
    public void Actual_stl_renders_different_top_and_orbit_views_without_mutating_the_file()
    {
        PrintableMesh source = Mesh();
        byte[] exact = source.Stl.ToArray();
        PrintableStlViewport scene = PrintableStlViewport.Read(source.Stl);
        byte[] top = new byte[128 * 96 * 4];
        byte[] orbit = new byte[top.Length];
        scene.RenderInto(top, 128, 96, 0, 0, 1);
        scene.RenderInto(orbit, 128, 96, 35, 55, 1);

        Assert.Equal(source.Triangles, scene.TriangleCount);
        Assert.InRange(scene.PreviewTriangleCount, 1, PrintableStlViewport.MaximumPreviewTriangles);
        Assert.InRange(scene.SizeMm.X, 26.8f, 27.2f);
        Assert.InRange(scene.SizeMm.Z, 4.8f, 5.2f);
        Assert.Contains(top, b => b is > 28 and < 255);
        Assert.False(top.AsSpan().SequenceEqual(orbit));
        Assert.Equal(exact, source.Stl);
        Assert.Throws<ArgumentException>(() => scene.RenderInto(orbit, 128, 96, float.NaN, 0, 1));
    }

    [Fact]
    public void Actual_asymmetric_stl_elevations_show_exact_width_and_height_without_depth_leakage()
    {
        const int width = 128, height = 96;
        PrintableMesh source = Mesh(); // 27 mm X × 21 mm Y × 5 mm Z.
        byte[] exact = source.Stl.ToArray();
        PrintableStlViewport scene = PrintableStlViewport.Read(source.Stl);
        byte[] front = new byte[width * height * 4], side = new byte[front.Length];
        var pan = new Vector2(13, -9);
        scene.RenderAxisInto(PrintableStlViewport.AxisView.Front, front, width, height, 1, pan);
        scene.RenderAxisInto(PrintableStlViewport.AxisView.Side, side, width, height, 1, pan);

        var frontBounds = Bounds(front);
        var sideBounds = Bounds(side);
        Assert.True(frontBounds.Right - frontBounds.Left > sideBounds.Right - sideBounds.Left);
        Assert.Equal((frontBounds.Top, frontBounds.Bottom), (sideBounds.Top, sideBounds.Bottom));

        float scale = height * 0.67f / scene.SizeMm.X;
        AssertBounds(frontBounds, scene.SizeMm.X);
        AssertBounds(sideBounds, scene.SizeMm.Y);
        Assert.Equal(exact, source.Stl);

        void AssertBounds((int Left, int Right, int Top, int Bottom) actual, float horizontalSize)
        {
            Near(actual.Left, width / 2f + pan.X - horizontalSize / 2f * scale);
            Near(actual.Right, width / 2f + pan.X + horizontalSize / 2f * scale);
            Near(actual.Top, height / 2f + pan.Y - scene.SizeMm.Z / 2f * scale);
            Near(actual.Bottom, height / 2f + pan.Y + scene.SizeMm.Z / 2f * scale);
        }

        static void Near(int raster, float expected) => Assert.InRange(MathF.Abs(raster - expected), 0, 0.51f);
        static (int Left, int Right, int Top, int Bottom) Bounds(byte[] frame)
        {
            int left = width, right = -1, top = height, bottom = -1;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (frame[(y * width + x) * 4] == 28) continue;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
            return (left, right, top, bottom);
        }
    }

    [Theory]
    [InlineData(0.65f)]
    [InlineData(1f)]
    [InlineData(2.5f)]
    public void Top_view_round_trips_the_position_at_each_zoom_without_guessing_outside_bounds(float zoom)
    {
        PrintableStlViewport scene = PrintableStlViewport.Read(Mesh().Stl);
        var target = new System.Numerics.Vector2(-6, 3);
        var pixel = scene.ProjectTop(420, 288, zoom, target);
        Assert.Equal(target, scene.PickTop(420, 288, zoom, pixel.X, pixel.Y));
        Assert.Null(scene.PickTop(420, 288, zoom, -1, 150));
        var beyondObject = scene.ProjectTop(420, 288, zoom, new System.Numerics.Vector2(14, 0));
        Assert.Null(scene.PickTop(420, 288, zoom, beyondObject.X, beyondObject.Y));
    }

    [Theory]
    [InlineData(0.65f)]
    [InlineData(1f)]
    [InlineData(2.5f)]
    public void Top_pick_and_crosshair_use_the_same_pan_as_the_rasterizer(float zoom)
    {
        const int width = 128, height = 96;
        const int dx = 24, dy = -16;
        var source = Mesh();
        byte[] exact = source.Stl.ToArray();
        var scene = PrintableStlViewport.Read(source.Stl);
        byte[] centered = new byte[width * height * 4], shifted = new byte[centered.Length];
        var pan = new Vector2(dx, dy);
        var target = new Vector2(-4, 1);
        Vector2 centeredPixel = scene.ProjectTop(width, height, zoom, target);
        Vector2 shiftedPixel = scene.ProjectTop(width, height, zoom, target, pan);
        // Floating-point addition order can differ by one ULP; this tolerance is far below one pixel.
        Assert.InRange(Vector2.Distance(centeredPixel + pan, shiftedPixel), 0, 0.0001f);
        Assert.Equal(target, scene.PickTop(width, height, zoom, shiftedPixel.X, shiftedPixel.Y, pan));
        Assert.Null(scene.PickTop(width, height, zoom, -1, 0, pan));

        scene.RenderInto(centered, width, height, 0, 0, zoom);
        scene.RenderInto(shifted, width, height, 0, 0, zoom, pan);
        int lines = 0;
        for (int y = -dy; y < height; y++)
        for (int x = 0; x < width - dx; x++)
        {
            int from = (y * width + x) * 4, to = ((y + dy) * width + x + dx) * 4;
            if (centered[from] == 28) continue;
            lines++;
            Assert.Equal(centered[from], shifted[to]);
        }
        Assert.True(lines > 10);
        Assert.Equal(exact, source.Stl);
    }

    [Fact]
    public void Extreme_or_non_finite_pan_cannot_move_the_viewport_origin_offscreen()
    {
        Vector2 extreme = PrintableStlViewport.ClampPan(420, 288, new(1e8f, -1e8f));
        Assert.InRange(Vector2.Distance(new(168, -115.2f), extreme), 0, 0.0001f);
        Assert.InRange(210 + extreme.X, 0, 420);
        Assert.InRange(144 + extreme.Y, 0, 288);
        Assert.Equal(Vector2.Zero, PrintableStlViewport.ClampPan(420, 288, new(float.PositiveInfinity, 50)));
    }

    [Theory]
    [InlineData(1f, 1.4f)]
    [InlineData(1.6f, 1f)]
    public void Anchored_zoom_preserves_a_mesh_point_and_its_hole_pick(float from, float to)
    {
        const int width = 420, height = 288;
        var scene = PrintableStlViewport.Read(Mesh().Stl);
        Vector2 target = new(scene.SizeMm.X * 0.25f, scene.SizeMm.Y * 0.25f);
        Vector2 pan = new(22f, -12f);
        Vector2 anchor = scene.ProjectTop(width, height, from, target, pan);
        Vector2 nextPan = PrintableStlViewport.PanForAnchoredZoom(width, height, pan, anchor, from, to);
        Assert.NotEqual(pan, nextPan);
        Vector2 after = scene.ProjectTop(width, height, to, target, nextPan);
        Assert.InRange(Vector2.Distance(anchor, after), 0, 0.001f);
        Vector2 picked = Assert.IsType<Vector2>(scene.PickTop(width, height, to, anchor.X, anchor.Y, nextPan));
        Assert.InRange(Vector2.Distance(target, picked), 0, 0.11f);
    }

    [Theory]
    [InlineData(30, 1.0241136891)]
    [InlineData(120, 1.1)]
    [InlineData(240, 1.21)]
    [InlineData(-240, 0.8264462810)]
    [InlineData(0, 1)]
    [InlineData(int.MaxValue, 2.5)]
    [InlineData(int.MinValue, 0.65)]
    public void Precision_wheel_zoom_respects_delta_magnitude_and_existing_limits(int delta, double expected)
    {
        Assert.Equal(expected, PrintableStlViewport.ZoomForVerticalWheel(1, 0.65, 2.5, delta), precision: 9);
    }

    [Fact]
    public void Anchored_zoom_keeps_existing_pan_limits_and_ignores_invalid_anchors()
    {
        const int width = 420, height = 288;
        Vector2 pan = new(10f, 15f);
        Assert.Equal(pan, PrintableStlViewport.PanForAnchoredZoom(width, height, pan, new(float.NaN, 20), 1, 2));
        Assert.Equal(pan, PrintableStlViewport.PanForAnchoredZoom(width, height, pan, new(width, 20), 1, 2));
        Assert.Equal(pan, PrintableStlViewport.PanForAnchoredZoom(width, height, pan, new(1, 1), 2.5f, 3f));
        Vector2 clamped = PrintableStlViewport.PanForAnchoredZoom(width, height, pan, new(0, 0), 0.65f, 2.5f);
        Assert.Equal(PrintableStlViewport.ClampPan(width, height, new(999, 999)), clamped);
    }

    [Fact]
    public void A_historical_or_changed_stl_does_not_authorize_point_picking()
    {
        byte[] mesh = Mesh().Stl;
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mesh));
        Assert.False(PrintableStlViewport.MatchesReceipt(null, digest));
        Assert.True(PrintableStlViewport.MatchesReceipt(digest.ToLowerInvariant(), digest));
        mesh[0] ^= 1;
        string changed = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mesh));
        Assert.False(PrintableStlViewport.MatchesReceipt(digest, changed));
    }

    [Fact]
    public void Revision_receipt_requires_the_original_bytes_inside_the_generated_folder()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-stl-receipt-");
        try
        {
            string generated = Path.Combine(temp.FullName, "generated");
            Directory.CreateDirectory(generated);
            string selected = Path.Combine(generated, "selected.stl");
            string outside = Path.Combine(temp.FullName, "selected.stl");
            byte[] mesh = Mesh().Stl;
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mesh));
            File.WriteAllBytes(selected, mesh);
            File.WriteAllBytes(outside, mesh);

            Assert.True(PrintableStlViewport.VerifyGeneratedReceipt(generated, selected, digest.ToLowerInvariant(), default));
            Assert.False(PrintableStlViewport.VerifyGeneratedReceipt(generated, selected, null, default));
            Assert.False(PrintableStlViewport.VerifyGeneratedReceipt(generated, selected, string.Empty, default));
            Assert.False(PrintableStlViewport.VerifyGeneratedReceipt(generated, outside, digest, default));
            Assert.False(PrintableStlViewport.VerifyGeneratedReceipt(generated, selected, new string('z', 64), default));

            mesh[0] ^= 1;
            File.WriteAllBytes(selected, mesh);
            Assert.False(PrintableStlViewport.VerifyGeneratedReceipt(generated, selected, digest, default));
            File.Delete(selected);
            Assert.False(PrintableStlViewport.VerifyGeneratedReceipt(generated, selected, digest, default));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Truncated_bad_counts_and_nonfinite_coordinates_are_refused_before_rasterization()
    {
        byte[] original = Mesh().Stl;
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(original[..^1]));
        byte[] wrongCount = original.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongCount.AsSpan(80, 4), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(wrongCount));
        byte[] wrongCoordinate = original.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(wrongCoordinate.AsSpan(96, 4), float.NaN);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(wrongCoordinate));
    }

    [Fact]
    public void Large_triangle_table_retains_a_fixed_sample_and_uses_the_whole_model_bounds()
    {
        byte[] original = Mesh().Stl;
        const int count = 5000;
        var repeated = new byte[84 + count * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(repeated.AsSpan(80, 4), count);
        int originalCount = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(80, 4));
        for (int i = 0; i < count; i++)
            original.AsSpan(84 + (i % originalCount) * 50, 50).CopyTo(repeated.AsSpan(84 + i * 50, 50));
        // A non-sampled first vertex still changes the declared extent.
        BinaryPrimitives.WriteSingleLittleEndian(repeated.AsSpan(96, 4), -100);

        PrintableStlViewport scene = PrintableStlViewport.Read(repeated);
        Assert.Equal(count, scene.TriangleCount);
        Assert.Equal(PrintableStlViewport.MaximumPreviewTriangles, scene.PreviewTriangleCount);
        Assert.True(scene.SizeMm.X > 90);
    }
}
