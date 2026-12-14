using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlInteriorGapTests
{
    internal static byte[] Clip(double heightScale = 1)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret("Create a cable clip for a 5 mm cable", out var recipe, out var error));
        Assert.Null(error);
        Assert.NotNull(recipe);
        var (mesh, problem) = PrintableStlBuilder.Build(recipe.Parts, default, heightScale);
        Assert.True(mesh is not null, problem);
        return mesh!.Stl;
    }

    [Fact]
    public void Actual_generated_clip_distinguishes_channel_from_mouth_without_editing_bytes()
    {
        byte[] bytes = Clip();
        string digest = Digest(bytes);
        var scene = PrintableStlViewport.Read(bytes);
        Assert.Equal(PrintableTopologyObservation.Closed, PrintableStlViewport.ObserveTopology(bytes, digest, digest, out int? shells));
        Assert.Equal(1, shells);
        double channel = Assert.IsType<double>(scene.MeasureCenteredGap(bytes, 5.7, PrintableGapAxis.X, default));
        double mouth = Assert.IsType<double>(scene.MeasureCenteredGap(bytes, 9.5, PrintableGapAxis.X, default));
        Assert.InRange(channel, 5.57, 5.62);
        Assert.InRange(mouth, 3.73, 3.78);
        Assert.Equal(digest, Digest(bytes));
    }

    [Theory]
    [InlineData(5.7)]
    [InlineData(9.5)]
    public void Rotated_clip_has_the_same_centered_clearance_along_y(double height)
    {
        byte[] source = Clip();
        var original = PrintableStlViewport.Read(source);
        double expected = Assert.IsType<double>(original.MeasureCenteredGap(source, height, PrintableGapAxis.X, default));
        Assert.Null(original.MeasureCenteredGap(source, height, PrintableGapAxis.Y, default));

        byte[] rotated = (byte[])source.Clone();
        for (int face = 0; face < original.TriangleCount; face++)
        {
            for (int point = 0; point < 4; point++)
            {
                var xy = rotated.AsSpan(84 + 50 * face + point * 12, 8);
                float x = BinaryPrimitives.ReadSingleLittleEndian(xy);
                float y = BinaryPrimitives.ReadSingleLittleEndian(xy[4..]);
                // Rotate both normal and vertices by 90 degrees; translate the
                // vertices so the proof cannot rely on absolute zero centers.
                BinaryPrimitives.WriteSingleLittleEndian(xy, -y + (point == 0 ? 0 : 20));
                BinaryPrimitives.WriteSingleLittleEndian(xy[4..], x + (point == 0 ? 0 : 30));
            }
        }

        string digest = Digest(rotated);
        var scene = PrintableStlViewport.Read(rotated);
        Assert.Equal(PrintableTopologyObservation.Closed, PrintableStlViewport.ObserveTopology(rotated, digest, digest, out int? shells));
        Assert.Equal(1, shells);
        double observed = Assert.IsType<double>(scene.MeasureCenteredGap(rotated, height, PrintableGapAxis.Y, default));
        Assert.InRange(Math.Abs(observed - expected), 0, 0.00001);
        Assert.Null(scene.MeasureCenteredGap(rotated, height, PrintableGapAxis.X, default));
        Assert.Null(scene.MeasureCenteredGap(rotated, height, (PrintableGapAxis)999, default));
        Assert.Equal(digest, Digest(rotated));
    }

    [Fact]
    public void Gap_uses_physical_height_in_the_current_mesh_not_the_recipe_or_projection()
    {
        byte[] bytes = Clip(1.25);
        var scene = PrintableStlViewport.Read(bytes);
        double gap = Assert.IsType<double>(scene.MeasureCenteredGap(bytes, 9.5 * 1.25, PrintableGapAxis.X, default));
        Assert.InRange(gap, 3.73, 3.78);
        Assert.NotEqual(gap, scene.MeasureCenteredGap(bytes, 9.5, PrintableGapAxis.X, default));
    }

    [Fact]
    public void Closed_solid_has_no_inner_gap_and_clipped_or_cancelled_observations_do_not_pass()
    {
        var (mesh, problem) = PrintableStlBuilder.Build([new("add", "box", 0, 0, 0, 12, 12, 12)], default);
        Assert.True(mesh is not null, problem);
        byte[] bytes = mesh!.Stl;
        var scene = PrintableStlViewport.Read(bytes);
        Assert.Null(scene.MeasureCenteredGap(bytes, 5.7, PrintableGapAxis.X, default));
        Assert.Null(scene.MeasureCenteredGap(bytes.AsSpan(0, bytes.Length - 1), 5.7, PrintableGapAxis.X, default));
        Assert.Throws<OperationCanceledException>(() =>
            scene.MeasureCenteredGap(bytes, 5.7, PrintableGapAxis.X, new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(20)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Refuses_outside_and_nonfinite_base_relative_heights(double height)
    {
        byte[] bytes = Clip();
        var scene = PrintableStlViewport.Read(bytes);
        Assert.Null(scene.MeasureCenteredGap(bytes, height, PrintableGapAxis.X, default));
    }

    [Fact]
    public void Actual_triangle_edge_on_the_probe_is_not_counted_as_an_unambiguous_crossing()
    {
        byte[] bytes = Clip();
        var scene = PrintableStlViewport.Read(bytes);
        // Compute a real shared-edge intersection with Y=0, near the known mouth.
        double? chosen = null;
        for (int face = 0; face < scene.TriangleCount && chosen is null; face++)
        {
            for (int i = 0; i < 3; i++)
            {
                int a = 84 + 50 * face + 12 + i * 12;
                int b = 84 + 50 * face + 12 + ((i + 1) % 3) * 12;
                double y1 = Single(a + 4), y2 = Single(b + 4);
                if (y1 * y2 >= 0) continue;
                double t = -y1 / (y2 - y1);
                double x = Single(a) + t * (Single(b) - Single(a));
                double z = Single(a + 8) + t * (Single(b + 8) - Single(a + 8));
                if (Math.Abs(x) is > 1.7 and < 2.0 && z is > 9 and < 10)
                    chosen = z;
            }
        }
        Assert.NotNull(chosen);
        Assert.Null(scene.MeasureCenteredGap(bytes, chosen.Value, PrintableGapAxis.X, default));
        Assert.NotNull(scene.MeasureCenteredGap(bytes, 9.5, PrintableGapAxis.X, default));

        double Single(int start) => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(start, 4));
    }

    [Fact]
    public void The_contextual_probe_requires_one_verified_shell_and_a_live_chat_snapshot()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("topology == PrintableTopologyObservation.Closed && shells == 1 ? bytes : null", view);
        Assert.Contains("BuildPrintableGapReview(scene, gapSource, () => !closed && scope.IsCurrent(), scope.Token)", view);
        Assert.Contains("!ownsView() || ct.IsCancellationRequested || revision != inputRevision", view);
        Assert.Contains("scene.MeasureCenteredGap(heldBytes, z, direction, ct)", view);
        Assert.Contains("axis.SelectionChanged += (_, _) => RetireMeasurement()", view);
        Assert.Contains("axis.SelectedIndex is not (0 or 1)", view);
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
