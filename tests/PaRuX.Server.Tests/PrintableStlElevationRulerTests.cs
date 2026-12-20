using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlElevationRulerTests
{
    [Theory]
    [InlineData("front", 0.65f)]
    [InlineData("front", 2.5f)]
    [InlineData("side", 0.65f)]
    [InlineData("side", 2.5f)]
    public void Measures_projected_horizontal_and_vertical_offsets_with_only_visible_axes(string orientation, float zoom)
    {
        const int width = 420, height = 288;
        byte[] mesh = Cuboid(), original = mesh.ToArray();
        var scene = PrintableStlViewport.Read(mesh); // 30 mm X × 20 mm Y × 8 mm Z.
        var pan = new Vector2(-22, 11);
        var plane = orientation == "front" ? PrintableStlViewport.AxisView.Front : PrintableStlViewport.AxisView.Side;
        float h = orientation == "front" ? 14 : 9;
        var a = scene.ProjectOrthographic(width, height, zoom, new(h - 3, -2), pan);
        var b = scene.ProjectOrthographic(width, height, zoom, new(h, 2), pan);
        var first = scene.PickOrthographicProjected(plane, width, height, zoom, a.X, a.Y, pan);
        var second = scene.PickOrthographicProjected(plane, width, height, zoom, b.X, b.Y, pan);
        var ruler = new PrintableStlViewport.TopRuler().Add(first!.Value).Add(second!.Value);
        var measure = ruler.Measure()!.Value;
        Assert.InRange(measure.Distance, 4.9999, 5.0001);
        Assert.InRange(measure.XSpan, 2.9999, 3.0001);
        Assert.InRange(measure.YSpan, 3.9999, 4.0001);
        Assert.InRange(ruler.ProjectedInclinationDegrees()!.Value, 53.129, 53.131);
        Assert.Equal(ruler.ProjectedInclinationDegrees(), ruler.Reflect(false).ProjectedInclinationDegrees());
        Assert.Equal(ruler.ProjectedInclinationDegrees(), ruler.Reflect(true).ProjectedInclinationDegrees());
        Assert.Equal(original, mesh);
    }

    [Theory]
    [InlineData(3, 0, 0)]
    [InlineData(0, -4, 90)]
    [InlineData(-7, 7, 45)]
    public void The_projected_angle_is_unsigned_and_independent_of_selection_order(double x, double y, double angle)
    {
        var ruler = new PrintableStlViewport.TopRuler((0, 0), (x, y));
        var reverse = new PrintableStlViewport.TopRuler((x, y), (0, 0));
        Assert.Equal(angle, ruler.ProjectedInclinationDegrees()!.Value, precision: 10);
        Assert.Equal(ruler.ProjectedInclinationDegrees(), reverse.ProjectedInclinationDegrees());
    }

    [Fact]
    public void Incomplete_coincident_or_non_finite_points_cannot_report_an_angle()
    {
        Assert.Null(new PrintableStlViewport.TopRuler((7, 11)).ProjectedInclinationDegrees());
        Assert.Null(new PrintableStlViewport.TopRuler((7, 11), (7, 11)).ProjectedInclinationDegrees());
        Assert.Null(new PrintableStlViewport.TopRuler((double.NaN, 0), (0, 8)).ProjectedInclinationDegrees());
        Assert.Null(new PrintableStlViewport.TopRuler((double.MaxValue, 0), (-double.MaxValue, 8)).ProjectedInclinationDegrees());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Undo_replaces_only_the_latest_projected_point_and_never_mutates_the_mesh(bool oppositeSide)
    {
        const int width = 420, height = 288;
        byte[] mesh = Cuboid(), original = mesh.ToArray();
        var scene = PrintableStlViewport.Read(mesh);
        var pan = new Vector2(-22, 11);
        var view = oppositeSide ? PrintableStlViewport.AxisView.OppositeSide : PrintableStlViewport.AxisView.Front;
        (double X, double Y) Projected(float x, float y)
        {
            var pixel = scene.ProjectOrthographic(width, height, 2, new(x, y), pan);
            return scene.PickOrthographicProjected(view, width, height, 2, pixel.X, pixel.Y, pan)!.Value;
        }

        var first = Projected(-2, -2);
        var wrong = Projected(6, 3);
        var replacement = Projected(1, 2);
        var completed = new PrintableStlViewport.TopRuler().Add(first).Add(wrong);
        var anchored = completed.UndoLast();
        Assert.Equal(first, anchored.First);
        Assert.Null(anchored.Second);
        Assert.Null(anchored.Measure());
        Assert.InRange(anchored.Add(replacement).Measure()!.Value.Distance, 4.9999, 5.0001);
        Assert.Equal(wrong, completed.Second);
        Assert.Equal(default, anchored.UndoLast());
        Assert.Equal(default, default(PrintableStlViewport.TopRuler).UndoLast());
        Assert.Equal(original, mesh);
    }

    [Fact]
    public void A_depth_or_height_outside_the_selected_plane_does_not_become_a_point()
    {
        const int width = 420, height = 288;
        var scene = PrintableStlViewport.Read(Cuboid());
        var frontWidthOnly = scene.ProjectOrthographic(width, height, 1, new(14, 0));
        Assert.NotNull(scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Front, width, height, 1, frontWidthOnly.X, frontWidthOnly.Y));
        Assert.Null(scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Side, width, height, 1, frontWidthOnly.X, frontWidthOnly.Y));

        var topDepthOnly = scene.ProjectOrthographic(width, height, 1, new(0, 7));
        Assert.NotNull(scene.PickTopProjected(width, height, 1, topDepthOnly.X, topDepthOnly.Y));
        Assert.Null(scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Front, width, height, 1, topDepthOnly.X, topDepthOnly.Y));
        Assert.Null(scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Side, width, height, 1, topDepthOnly.X, topDepthOnly.Y));
        Assert.Null(scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Side, width, height, float.NaN, 100, 100));
        Assert.Null(scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Side, width, height, 1, -1, 100));
    }

    [Theory]
    [InlineData("front")]
    [InlineData("side")]
    public void Orthographic_ruler_pixel_scale_agrees_with_the_actual_rendered_cuboid(string orientation)
    {
        const int width = 128, height = 96;
        var scene = PrintableStlViewport.Read(Cuboid());
        var pan = new Vector2(7, -9);
        var frame = new byte[width * height * 4];
        var plane = orientation == "front" ? PrintableStlViewport.AxisView.Front : PrintableStlViewport.AxisView.Side;
        scene.RenderAxisInto(plane, frame, width, height, 1, pan);
        float extent = orientation == "front" ? 15 : 10;
        foreach (float horizontal in new[] { -extent, extent })
        foreach (float vertical in new[] { -4f, 4f })
        {
            var location = scene.ProjectOrthographic(width, height, 1, new(horizontal, vertical), pan);
            int i = ((int)MathF.Round(location.Y) * width + (int)MathF.Round(location.X)) * 4;
            Assert.NotEqual((byte)28, frame[i]);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void The_ruler_accepts_the_rendered_edge_pixel_without_measuring_outside_the_mesh(int sign)
    {
        const int width = 128, height = 96;
        const float zoom = 1.02f;
        var scene = PrintableStlViewport.Read(Cuboid());
        var pan = new Vector2(7, -9);
        var view = PrintableStlViewport.AxisView.Front;
        var frame = new byte[width * height * 4];
        scene.RenderAxisInto(view, frame, width, height, zoom, pan);
        var projected = scene.ProjectOrthographic(width, height, zoom, new(sign * 15, 2), pan);
        int x = (int)MathF.Round(projected.X), y = (int)MathF.Round(projected.Y);
        Assert.NotEqual((byte)28, frame[(y * width + x) * 4]);
        Assert.Null(scene.PickOrthographicProjected(view, width, height, zoom, x, y, pan));

        var edge = scene.PickOrthographicProjected(view, width, height, zoom, x, y, pan, includeRasterEdge: true);
        Assert.NotNull(edge);
        Assert.Equal(sign * 15.0, edge.Value.X);
        Assert.Null(scene.PickOrthographicProjected(view, width, height, zoom, x + sign, y, pan, includeRasterEdge: true));
    }

    [Fact]
    public void Unrelated_views_discard_points_and_the_contextual_flip_never_dispatches_an_edit()
    {
        const string target = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, target));
        Assert.Contains("if (!CanMeasureProjection()) ruler.IsChecked = false;", view);
        Assert.Contains("else if (rulerPlane != axisView)", view);
        Assert.Contains("PrintableStlViewport.TryReflectOrthographic(rulerPlane, axisView, out bool vertical)", view);
        Assert.Contains("rulerSelection = rulerSelection.Reflect(vertical);", view);
        Assert.Contains("(pan, rulerCursor) = PrintableStlViewport.ReflectRulerFraming(width, height, pan, rulerCursor, vertical);", view);
        Assert.Contains("resetFraming: ruler.IsChecked != true || axisView != PrintableStlViewport.AxisView.Bottom);", view);
        Assert.Contains("else\n                    {\n                        rulerSelection = default;", view.Replace("\r\n", "\n"));
        Assert.Contains("Chat_Printable_FlipRulerView", view);
        int start = view.IndexOf("flipRulerView.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("move.Checked +=", start, StringComparison.Ordinal);
        string flip = view[start..end];
        Assert.Contains("closed || !CanSelectRulerPoint()", flip);
        Assert.Contains("SetView(horizontal, opposite.HasValue ? -89 : 0, resetFraming: false, axis: opposite);", flip);
        Assert.DoesNotContain("ShowPrintableRevisionAsync", flip);
        Assert.Contains("scene.PickOrthographicProjected(axisView, width, height, (float)zoom.Value, x, y, pan, includeRasterEdge: true)", view);
        Assert.Contains("Projected {axes} only, not a surface measurement.", view);
        Assert.Contains("if (rulerSelection.ProjectedInclinationDegrees() is { } angle)", view);
        Assert.Contains("Projected angle to horizontal {axes[0]} axis: {degrees}", view);
        Assert.Contains("if (!scope.IsCurrent() || ruler.IsChecked == true) return;", view);
        Assert.Contains("pick.IsChecked == true && IsTopView()", view);
        Assert.Contains("picked = scene.PickTop(", view);
    }

    [Fact]
    public void Ruler_keyboard_home_returns_to_the_model_not_the_screen_center()
    {
        const int width = 420, height = 288;
        byte[] mesh = Cuboid(), original = mesh.ToArray();
        var scene = PrintableStlViewport.Read(mesh);
        var pan = PrintableStlViewport.ClampPan(width, height, new Vector2(130, 100));
        var view = PrintableStlViewport.AxisView.Front;
        Assert.Null(scene.PickOrthographicProjected(view, width, height, 1, width / 2f, height / 2f, pan));
        var center = scene.ProjectOrthographic(width, height, 1, default, pan);
        Assert.Equal((0.0, 0.0), scene.PickOrthographicProjected(view, width, height, 1, center.X, center.Y, pan));
        Assert.Equal(original, mesh);

        const string target = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, target)).Replace("\r\n", "\n");
        int start = source.IndexOf("rulerCursorButton.PreviewKeyDown +=", StringComparison.Ordinal);
        int end = source.IndexOf("rulerCursorButton.Click +=", start, StringComparison.Ordinal);
        string keyboard = source[start..end];
        Assert.Contains("if (!OwnsPlainViewportKey(rulerCursorButton, e) || !CanSelectRulerPoint()) return;", keyboard);
        Assert.Contains("if (e.Key == Windows.System.VirtualKey.Home)\n            {\n                CenterRulerCursor();", keyboard);
        Assert.Contains("scene.ProjectOrthographic(width, height, (float)zoom.Value, default, pan), default);", source);
        Assert.Contains("rulerPlane = axisView;\n            CenterRulerCursor();", source);
    }

    [Theory]
    [InlineData("top", 0.65f)]
    [InlineData("bottom", 2.5f)]
    [InlineData("front", 0.65f)]
    [InlineData("rear", 2.5f)]
    [InlineData("side", 0.65f)]
    [InlineData("oppositeside", 2.5f)]
    public void Opposing_views_keep_an_asymmetric_cable_holders_projected_ruler_and_exact_mesh(string viewName, float zoom)
    {
        const int width = 420, height = 288;
        byte[] mesh = CableHolder(), original = mesh.ToArray();
        string initialDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mesh));
        var scene = PrintableStlViewport.Read(mesh);
        Assert.Equal(new Vector3(36, 24, 8), scene.SizeMm);
        Assert.Equal(PrintableTopologyObservation.Closed,
            PrintableStlViewport.ObserveTopology(mesh, initialDigest, initialDigest, out int? shells));
        Assert.Equal(1, shells);

        PrintableStlViewport.AxisView? from = viewName == "top" ? null
            : Enum.Parse<PrintableStlViewport.AxisView>(viewName, ignoreCase: true);
        Assert.True(PrintableStlViewport.TryOppositeOrthographic(from, out var opposite));
        Assert.NotEqual(from, opposite);
        Assert.True(PrintableStlViewport.TryReflectOrthographic(from, opposite, out bool vertical));
        Assert.Equal(viewName is "top" or "bottom", vertical);
        Assert.True(PrintableStlViewport.TryOppositeOrthographic(opposite, out var back));
        Assert.Equal(from, back);
        var pan = new Vector2(11, -7);
        var cursor = new Vector2(0, height - 1);
        var (reflectedPan, reflectedCursor) = PrintableStlViewport.ReflectRulerFraming(width, height, pan, cursor, vertical);
        Assert.Equal(vertical ? new Vector2(11, 7) : new Vector2(-11, -7), reflectedPan);
        Assert.Equal(vertical ? Vector2.Zero : new Vector2(width - 1, height - 1), reflectedCursor);
        Assert.Equal((pan, cursor), PrintableStlViewport.ReflectRulerFraming(width, height, reflectedPan, reflectedCursor, vertical));
        var a = scene.ProjectOrthographic(width, height, zoom, new(3, -2), pan);
        var b = scene.ProjectOrthographic(width, height, zoom, new(-1, 1), pan);
        var anchor = new PrintableStlViewport.TopRuler().Add(Pick(from, a, pan));
        var two = anchor.Add(Pick(from, b, pan));
        var reflected = two.Reflect(vertical);
        Assert.Equal(two.Measure(), reflected.Measure());
        Assert.Equal(two, reflected.Reflect(vertical));
        Assert.Equal(anchor.Reflect(vertical), reflected.UndoLast());
        Assert.InRange(reflected.Measure()!.Value.Distance, 4.9999, 5.0001);
        AssertProjected(reflected.First!.Value, a);
        AssertProjected(reflected.Second!.Value, b);

        // The visible notch corner stays on an actual rendered edge in both
        // views, even when large zoom crops the extents. Ruler points are not surface hits.
        Vector2 corner = viewName switch
        {
            "top" => new(4, -2),
            "bottom" => new(4, 2),
            "front" => new(4, 4),
            "rear" => new(-4, 4),
            "side" => new(-2, 4),
            _ => new(2, 4)
        };
        var firstCorner = scene.ProjectOrthographic(width, height, zoom, corner, pan);
        var otherCorner = scene.ProjectOrthographic(width, height, zoom,
            vertical ? new(corner.X, -corner.Y) : new(-corner.X, corner.Y), reflectedPan);
        AssertInkNear(from, firstCorner, pan);
        AssertInkNear(opposite, otherCorner, reflectedPan);
        Assert.Equal(original, mesh);
        Assert.Equal(initialDigest, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mesh)));

        (double X, double Y) Pick(PrintableStlViewport.AxisView? plane, Vector2 target, Vector2 framing) =>
            scene.PickOrthographicProjected(plane, width, height, zoom, target.X, target.Y, framing)!.Value;

        void AssertProjected((double X, double Y) point, Vector2 oldPixel)
        {
            var wanted = vertical ? new Vector2(oldPixel.X, height - oldPixel.Y) : new Vector2(width - oldPixel.X, oldPixel.Y);
            var pixel = scene.ProjectOrthographic(width, height, zoom, new((float)point.X, (float)point.Y), reflectedPan);
            Assert.InRange(Vector2.Distance(pixel, wanted), 0, 0.0002f);
            var picked = Pick(opposite, pixel, reflectedPan);
            Assert.InRange(Math.Abs(point.X - picked.X), 0, 0.0001);
            Assert.InRange(Math.Abs(point.Y - picked.Y), 0, 0.0001);
        }

        void AssertInkNear(PrintableStlViewport.AxisView? plane, Vector2 at, Vector2 framing)
        {
            byte[] frame = new byte[width * height * 4];
            if (plane is { } axis) scene.RenderAxisInto(axis, frame, width, height, zoom, framing);
            else scene.RenderInto(frame, width, height, 0, 0, zoom, framing);
            int x = (int)MathF.Round(at.X), y = (int)MathF.Round(at.Y);
            Assert.Contains(Enumerable.Range(-2, 5).SelectMany(dy => Enumerable.Range(-2, 5)
                .Select(dx => (X: x + dx, Y: y + dy))), p =>
                    (uint)p.X < width && (uint)p.Y < height && frame[(p.Y * width + p.X) * 4] != 28);
        }
    }

    [Fact]
    public void Orthographic_reflection_does_not_mix_planes_or_reinterpret_invalid_views()
    {
        var front = PrintableStlViewport.AxisView.Front;
        var side = PrintableStlViewport.AxisView.Side;
        Assert.False(PrintableStlViewport.TryReflectOrthographic(front, side, out _));
        Assert.False(PrintableStlViewport.TryReflectOrthographic(front, null, out _));
        Assert.False(PrintableStlViewport.TryReflectOrthographic(null, null, out _));
        Assert.False(PrintableStlViewport.TryReflectOrthographic(front, front, out _));
        Assert.False(PrintableStlViewport.TryOppositeOrthographic((PrintableStlViewport.AxisView)567, out _));
    }

    private static byte[] CableHolder()
    {
        // Closed L-shaped base with a notch for the cable channel.
        Vector2[] outline = [new(-18, -12), new(18, -12), new(18, -2), new(4, -2), new(4, 12), new(-18, 12)];
        Vector3[] points = outline.Select(p => new Vector3(p, 0)).Concat(outline.Select(p => new Vector3(p, 8))).ToArray();
        (int A, int B, int C)[] face = [(0, 1, 2), (0, 2, 3), (0, 3, 5), (3, 4, 5)];
        var corners = new List<int>();
        foreach (var (a, b, c) in face)
        {
            corners.AddRange([c, b, a]);
            corners.AddRange([a + 6, b + 6, c + 6]);
        }
        for (int a = 0; a < 6; a++)
        {
            int b = (a + 1) % 6;
            corners.AddRange([a, b, b + 6, a, b + 6, a + 6]);
        }
        return Stl(points, corners.ToArray());
    }

    [Theory]
    [InlineData(0.65f)]
    [InlineData(2.5f)]
    public void Underside_mirrors_Y_and_places_projected_ruler_points_at_the_rendered_positions(float zoom)
    {
        Assert.True(Enum.TryParse<PrintableStlViewport.AxisView>("Bottom", out var bottom));
        const int width = 203, height = 187;
        var scene = PrintableStlViewport.Read(Cuboid());
        var pan = new Vector2(3, -4);
        var frame = new byte[width * height * 4];
        scene.RenderAxisInto(bottom, frame, width, height, zoom, pan);

        // The cuboid face diagonal connects (+15,+10) and (-15,-10)
        // in world coordinates. From the underside its Y axis is reversed.
        var a = scene.ProjectOrthographic(width, height, zoom, new(3, -2), pan);
        var b = scene.ProjectOrthographic(width, height, zoom, new(-6, 4), pan);
        AssertInkNear(a);
        AssertInkNear(b);
        var first = scene.PickOrthographicProjected(bottom, width, height, zoom, a.X, a.Y, pan);
        var second = scene.PickOrthographicProjected(bottom, width, height, zoom, b.X, b.Y, pan);
        var ruler = new PrintableStlViewport.TopRuler().Add(first!.Value).Add(second!.Value);
        Assert.InRange(ruler.Measure()!.Value.Distance, 10.8166, 10.8167);
        var outside = scene.ProjectOrthographic(width, height, zoom, new(0, 10.1f), pan);
        Assert.Null(scene.PickOrthographicProjected(bottom, width, height, zoom, outside.X, outside.Y, pan));

        void AssertInkNear(Vector2 position)
        {
            int x = (int)MathF.Round(position.X), y = (int)MathF.Round(position.Y);
            Assert.True(Enumerable.Range(-1, 3).Any(dy => Enumerable.Range(-1, 3)
                .Any(dx => frame[((y + dy) * width + x + dx) * 4] != 28)));
        }
    }

    [Fact]
    public void Underside_is_contextual_and_never_uses_the_hole_picker()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        Assert.Contains("Chat_Printable_BottomView", view);
        Assert.Contains("axis: PrintableStlViewport.AxisView.Bottom", view);
        Assert.Contains("if (!IsTopView() && pick.IsChecked == true) pick.IsChecked = false;", view);
        Assert.Contains("ruler.IsChecked == true, pick.IsChecked == true, IsTopView(), picked);", view);
    }

    [Theory]
    [InlineData(0.65f)]
    [InlineData(2.5f)]
    public void Keyboard_cursor_moves_on_the_rendered_plane_and_uses_the_same_pick(float zoom)
    {
        const int width = 420, height = 288;
        var scene = PrintableStlViewport.Read(Cuboid());
        var pan = new Vector2(6, -6);
        var origin = new Vector2(width / 2f, height / 2f);
        var cursor = PrintableStlViewport.MoveRulerCursor(width, height, origin, new(3, -3));
        Assert.Equal(origin + new Vector2(3, -3), cursor);
        var projected = scene.PickOrthographicProjected(PrintableStlViewport.AxisView.Bottom,
            width, height, zoom, cursor.X, cursor.Y, pan);
        Assert.NotNull(projected);
        var rendered = scene.ProjectOrthographic(width, height, zoom,
            new Vector2((float)projected.Value.X, (float)projected.Value.Y), pan);
        Assert.InRange(Vector2.Distance(rendered, cursor), 0, 0.0001f);
    }

    [Fact]
    public void Keyboard_cursor_remains_on_addressable_pixels_without_accepting_invalid_movement()
    {
        Assert.Equal(new Vector2(0, 7), PrintableStlViewport.MoveRulerCursor(10, 8, new(3, 5), new(-20, 20)));
        Assert.Equal(new Vector2(4, 6), PrintableStlViewport.MoveRulerCursor(10, 8, new(4, 6), new(float.NaN, 1)));
        Assert.Equal(new Vector2(5, 4), PrintableStlViewport.MoveRulerCursor(10, 8, new(float.PositiveInfinity, 0), default));
        Assert.Equal(Vector2.Zero, PrintableStlViewport.MoveRulerCursor(0, 10, new(4, 6), new(-2, 2)));
    }

    [Fact]
    public void Contextual_focused_cursor_and_pointer_share_the_scope_and_projection_guard()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        Assert.Contains("rulerCursorButton.PreviewKeyDown", view);
        Assert.Contains("if (!OwnsPlainViewportKey(rulerCursorButton, e) || !CanSelectRulerPoint()) return;", view);
        Assert.Contains("if (!OwnsPlainViewportKey(holeCursorButton, e) || !CanPickHoleCenter()) return;", view);
        Assert.Contains("OwnsPlainViewportKey(move, e)", view);
        Assert.Contains("!scope.OwnsDialog(dialog)", view);
        Assert.Contains("ReferenceEquals(FocusManager.GetFocusedElement(scope.Root), control)", view);
        Assert.Contains("ReferenceEquals(_showing, dialog) && IsCurrent()", view);
        Assert.Contains("VirtualKey.Control", view);
        Assert.Contains("VirtualKey.Shift", view);
        Assert.Contains("VirtualKey.Menu", view);
        Assert.Contains("VirtualKey.LeftWindows", view);
        Assert.Contains("VirtualKey.RightWindows", view);
        Assert.Contains("if (!LocalMeshPanKeys.TryDelta(e.Key, out Vector2 delta)) return;", view);
        Assert.Contains("if (!e.KeyStatus.WasKeyDown) PlaceRulerPoint(rulerCursor.X, rulerCursor.Y);", view);
        Assert.Contains("rulerCursorButton.Click += (_, _) => PlaceRulerPoint(rulerCursor.X, rulerCursor.Y);", view);
        Assert.Contains("PlaceRulerPoint(point.X, point.Y);", view);
        Assert.Contains("&& CanMeasureProjection() && scope.IsCurrent();", view);
        Assert.Contains("scene.PickOrthographicProjected(axisView", view);
        Assert.Contains("if (!scope.IsCurrent() || ruler.IsChecked == true) return;", view);
    }

    [Fact]
    public void Focused_hole_cursor_and_pointer_place_the_same_projected_center_before_review()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        Assert.Contains("Chat_Printable_HoleCursor", view);
        Assert.Contains("!closed && scope.IsCurrent() && canEdit && pick.IsChecked == true && IsTopView() &&", view);
        Assert.Contains("ruler.IsChecked != true && move.IsChecked != true;", view);
        Assert.Contains("if (!e.KeyStatus.WasKeyDown) PlaceHoleCenter(holeCursor.X, holeCursor.Y);", view);
        Assert.Contains("holeCursorButton.Click += (_, _) => PlaceHoleCenter(holeCursor.X, holeCursor.Y);", view);
        Assert.Contains("PlaceHoleCenter(point.X, point.Y);", view);
        int start = view.IndexOf("void PlaceHoleCenter", StringComparison.Ordinal);
        int end = view.IndexOf("void RotationChanged", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string selection = view[start..end];
        Assert.Contains("if (!CanPickHoleCenter()) return;", selection);
        Assert.Contains("picked = scene.PickTop", selection);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = picked.HasValue;", selection);
        Assert.DoesNotContain("ShowPrintableRevisionAsync", selection);
        Assert.Contains("ruler.IsChecked == true, pick.IsChecked == true, IsTopView(), picked);", view);
    }

    [Theory]
    [InlineData(0.65f)]
    [InlineData(2.5f)]
    public void Rear_elevation_mirrors_asymmetric_x_but_keeps_z_and_ruler_scale(float zoom)
    {
        Assert.True(Enum.TryParse<PrintableStlViewport.AxisView>("Rear", out var rear));
        const int width = 221, height = 201;
        Vector3[] vertices = [new(-12, -7, 0), new(12, -7, 0), new(-12, 7, 0), new(7, 0, 9)];
        byte[] mesh = Stl(vertices, [0,2,1, 0,1,3, 0,3,2, 1,2,3]);
        byte[] original = mesh.ToArray();
        var scene = PrintableStlViewport.Read(mesh);
        var pan = new Vector2(5, 3);
        byte[] front = new byte[width * height * 4], back = new byte[front.Length];
        scene.RenderAxisInto(PrintableStlViewport.AxisView.Front, front, width, height, zoom, pan);
        scene.RenderAxisInto(rear, back, width, height, zoom, pan);
        var frontTip = scene.ProjectOrthographic(width, height, zoom, new(7, 4.5f), pan);
        var rearTip = scene.ProjectOrthographic(width, height, zoom, new(-7, 4.5f), pan);
        Assert.True(InkNear(front, frontTip));
        Assert.False(InkNear(front, rearTip));
        Assert.True(InkNear(back, rearTip));
        Assert.False(InkNear(back, frontTip));

        var p = scene.ProjectOrthographic(width, height, zoom, new(-7, 4), pan);
        var q = scene.ProjectOrthographic(width, height, zoom, new(-4, 0), pan);
        var first = scene.PickOrthographicProjected(rear, width, height, zoom, p.X, p.Y, pan);
        var second = scene.PickOrthographicProjected(rear, width, height, zoom, q.X, q.Y, pan);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.InRange(new PrintableStlViewport.TopRuler().Add(first.Value).Add(second.Value)
            .Measure()!.Value.Distance, 4.99999, 5.00001);
        var tooHigh = scene.ProjectOrthographic(width, height, zoom, new(0, 4.6f), pan);
        Assert.Null(scene.PickOrthographicProjected(rear, width, height, zoom, tooHigh.X, tooHigh.Y, pan));
        Assert.Equal(original, mesh);

        bool InkNear(byte[] pixels, Vector2 location)
        {
            int x = (int)MathF.Round(location.X), y = (int)MathF.Round(location.Y);
            return Enumerable.Range(-1, 3).Any(dy => Enumerable.Range(-1, 3)
                .Any(dx => pixels[((y + dy) * width + x + dx) * 4] != 28));
        }
    }

    [Fact]
    public void Rear_elevation_is_contextual_and_never_uses_the_hole_picker()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Chat_Printable_RearView", view);
        Assert.Contains("axis: PrintableStlViewport.AxisView.Rear", view);
        Assert.Contains("if (!IsTopView() && pick.IsChecked == true) pick.IsChecked = false;", view);
        Assert.Contains("ruler.IsChecked == true, pick.IsChecked == true, IsTopView(), picked);", view);
    }

    [Theory]
    [InlineData(0.65f)]
    [InlineData(2.5f)]
    public void Opposite_side_elevation_mirrors_asymmetric_y_but_keeps_z_and_ruler_scale(float zoom)
    {
        Assert.True(Enum.TryParse<PrintableStlViewport.AxisView>("OppositeSide", out var opposite));
        const int width = 221, height = 201;
        Vector3[] vertices = [new(-7, -12, 0), new(7, -12, 0), new(-7, 12, 0), new(0, 7, 9)];
        byte[] mesh = Stl(vertices, [0,2,1, 0,1,3, 0,3,2, 1,2,3]);
        byte[] original = mesh.ToArray();
        var scene = PrintableStlViewport.Read(mesh);
        var pan = new Vector2(5, 3);
        byte[] front = new byte[width * height * 4], back = new byte[front.Length];
        scene.RenderAxisInto(PrintableStlViewport.AxisView.Side, front, width, height, zoom, pan);
        scene.RenderAxisInto(opposite, back, width, height, zoom, pan);
        var frontTip = scene.ProjectOrthographic(width, height, zoom, new(7, 4.5f), pan);
        var rearTip = scene.ProjectOrthographic(width, height, zoom, new(-7, 4.5f), pan);
        Assert.True(InkNear(front, frontTip));
        Assert.False(InkNear(front, rearTip));
        Assert.True(InkNear(back, rearTip));
        Assert.False(InkNear(back, frontTip));

        var p = scene.ProjectOrthographic(width, height, zoom, new(-7, 4), pan);
        var q = scene.ProjectOrthographic(width, height, zoom, new(-4, 0), pan);
        var first = scene.PickOrthographicProjected(opposite, width, height, zoom, p.X, p.Y, pan);
        var second = scene.PickOrthographicProjected(opposite, width, height, zoom, q.X, q.Y, pan);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.InRange(new PrintableStlViewport.TopRuler().Add(first.Value).Add(second.Value)
            .Measure()!.Value.Distance, 4.99999, 5.00001);
        var tooHigh = scene.ProjectOrthographic(width, height, zoom, new(0, 4.6f), pan);
        Assert.Null(scene.PickOrthographicProjected(opposite, width, height, zoom, tooHigh.X, tooHigh.Y, pan));
        Assert.Equal(original, mesh);

        bool InkNear(byte[] pixels, Vector2 location)
        {
            int x = (int)MathF.Round(location.X), y = (int)MathF.Round(location.Y);
            return Enumerable.Range(-1, 3).Any(dy => Enumerable.Range(-1, 3)
                .Any(dx => pixels[((y + dy) * width + x + dx) * 4] != 28));
        }
    }

    [Fact]
    public void Opposite_side_elevation_is_contextual_and_never_uses_the_hole_picker()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Chat_Printable_OppositeSideView", view);
        Assert.Contains("axis: PrintableStlViewport.AxisView.OppositeSide", view);
        Assert.Contains("if (!IsTopView() && pick.IsChecked == true) pick.IsChecked = false;", view);
        Assert.Contains("ruler.IsChecked == true, pick.IsChecked == true, IsTopView(), picked);", view);
    }

    private static byte[] Cuboid()
    {
        Vector3[] points = [new(-15,-10,-4), new(15,-10,-4), new(15,10,-4), new(-15,10,-4),
            new(-15,-10,4), new(15,-10,4), new(15,10,4), new(-15,10,4)];
        int[] corners = [0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,1,5, 0,5,4, 1,2,6, 1,6,5, 2,3,7, 2,7,6, 3,0,4, 3,4,7];
        return Stl(points, corners);
    }

    private static byte[] Stl(Vector3[] points, int[] corners)
    {
        var bytes = new byte[84 + corners.Length / 3 * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)(corners.Length / 3));
        for (int i = 0; i < corners.Length; i++)
        {
            Vector3 point = points[corners[i]];
            int start = 84 + 50 * (i / 3) + 12 + 12 * (i % 3);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(start), point.X);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(start + 4), point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(start + 8), point.Z);
        }
        return bytes;
    }
}
