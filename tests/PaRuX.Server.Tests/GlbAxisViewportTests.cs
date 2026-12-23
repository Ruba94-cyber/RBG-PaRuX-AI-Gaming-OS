using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbAxisViewportTests
{
    private const int Edge = 128;

    [Theory]
    [InlineData("Top", 86, 42)]
    [InlineData("Front", 86, 64)]
    [InlineData("Side", 42, 64)]
    public void Glb_axis_view_projects_the_exact_Y_up_plane(string view, int width, int height)
    {
        var model = Mesh();
        var axis = Enum.Parse<PrintableStlViewport.AxisView>(view);
        var frame = new byte[Edge * Edge * 4];
        model.RenderAxisInto(axis, frame, Edge, Edge, 1);
        var (left, top, right, bottom) = Extents(frame);
        Assert.Equal(width, right - left);
        Assert.Equal(height, bottom - top);
        // Translation solely along the omitted axis cannot alter the projection.
        var translated = Mesh(view switch
        {
            "Top" => new(0, 7, 0), "Front" => new(0, 0, 7), _ => new(7, 0, 0)
        });
        var next = new byte[frame.Length];
        translated.RenderAxisInto(axis, next, Edge, Edge, 1);
        Assert.Equal(frame, next);
    }

    [Theory]
    [InlineData("Top", true, false)]
    [InlineData("Front", true, true)]
    [InlineData("Side", false, true)]
    public void Both_comparison_modes_stay_on_the_exact_same_plane(string view, bool movesRight, bool movesUp)
    {
        var baseline = Mesh();
        var translated = Mesh(new(6, 4, 0));
        var axis = Enum.Parse<PrintableStlViewport.AxisView>(view);
        var before = new byte[Edge * Edge * 4];
        var after = new byte[before.Length];
        baseline.RenderComparisonInto(translated, before, Edge, Edge, 53, -43, 1, axis: axis);
        translated.RenderComparisonInto(baseline, after, Edge, Edge, -31, 64, 1, axis: axis);
        Assert.Equal(before, after);

        baseline.RenderComparisonInto(translated, before, Edge, Edge, 53, -43, 1, keepModelPositions: true, axis: axis);
        translated.RenderComparisonInto(baseline, after, Edge, Edge, -31, 64, 1, keepModelPositions: true, axis: axis);
        var a = Extents(before);
        var b = Extents(after);
        Assert.Equal(movesRight, b.Left > a.Left);
        Assert.Equal(movesUp, b.Top < a.Top);
        Assert.InRange((b.Right - b.Left) - (a.Right - a.Left), -1, 1);
        Assert.InRange((b.Bottom - b.Top) - (a.Bottom - a.Top), -1, 1);
    }

    [Fact]
    public void Ordinary_orbit_angles_remain_independent_with_no_axis_selected()
    {
        var baseline = Mesh();
        var other = Mesh(new(2, 1, 3));
        var before = new byte[Edge * Edge * 4];
        var after = new byte[before.Length];
        baseline.RenderComparisonInto(other, before, Edge, Edge, 35, 55, 1);
        baseline.RenderComparisonInto(other, after, Edge, Edge, 0, 0, 1);
        Assert.False(before.AsSpan().SequenceEqual(after));
    }

    [Fact]
    public void Both_models_use_the_same_contextual_camera_without_a_mesh_edit()
    {
        const string relative = "src/PaRuX.App/Services/LocalGlbPreviewPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("scene.RenderAxisInto(direction", view);
        Assert.Contains("comparisonOriginal.RenderComparisonInto(scene, frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan, keepModelPositions, axis)", view);
        Assert.Contains("scene.RenderComparisonInto(comparisonOriginal, frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan, keepModelPositions, axis)", view);
        Assert.Contains("reset.Click += (_, _) => ApplyCamera(Camera.Default with { KeepModelPositions = keepModelPositions });", view);
        // 476f36a55 moved the camera record into its own linked source.
        Assert.Contains("static LocalGlbPreviewCamera Default => new(35, 55, 1, 0, default);",
            File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/LocalGlbPreviewCamera.cs")));
        Assert.Contains("view.SelectedIndex = camera.Direction;", view);
        Assert.Contains("yaw.Value = camera.Yaw;", view);
        Assert.Contains("pitch.Value = camera.Pitch;", view);
        Assert.Contains("zoom.Value = camera.Zoom;", view);
        Assert.Contains("pan = camera.Pan;", view);
        Assert.DoesNotContain("File.Write", view);
    }

    private static PrintableStlViewport Mesh(Vector3 offset = default)
    {
        const string metadata = """
            {"asset":{"version":"2.0"},"buffers":[{"byteLength":36}],
             "bufferViews":[{"buffer":0,"byteLength":36}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"}],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0}}]}],
             "nodes":[{"mesh":0}],"scenes":[{"nodes":[0]}],"scene":0}
            """;
        byte[] json = System.Text.Encoding.UTF8.GetBytes(metadata.PadRight((metadata.Length + 3) & ~3));
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(0x46546c67u);
        writer.Write(2u);
        writer.Write((uint)(12 + 8 + json.Length + 8 + 36));
        writer.Write((uint)json.Length);
        writer.Write(0x4e4f534au);
        writer.Write(json);
        writer.Write(36u);
        writer.Write(0x004e4942u);
        foreach (var vertex in new[] { offset, offset + new Vector3(8, 6, 4), offset + new Vector3(0, 6, 0) })
        {
            writer.Write(vertex.X); writer.Write(vertex.Y); writer.Write(vertex.Z);
        }
        byte[] bytes = buffer.ToArray();
        byte[] before = bytes.ToArray();
        var scene = LocalGlbPreview.Read(bytes);
        Assert.Equal(before, bytes);
        return scene;
    }

    private static (int Left, int Top, int Right, int Bottom) Extents(byte[] frame)
    {
        int left = Edge, top = Edge, right = 0, bottom = 0;
        for (int y = 0; y < Edge; y++)
        for (int x = 0; x < Edge; x++)
        {
            if (frame[(y * Edge + x) * 4] <= 28) continue;
            left = Math.Min(x, left); top = Math.Min(y, top);
            right = Math.Max(x, right); bottom = Math.Max(y, bottom);
        }
        Assert.True(right > left && bottom > top);
        return (left, top, right, bottom);
    }
}
