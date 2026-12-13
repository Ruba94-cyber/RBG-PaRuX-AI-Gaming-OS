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
        double channel = Assert.IsType<double>(scene.MeasureCenteredXGap(bytes, 5.7, default));
        double mouth = Assert.IsType<double>(scene.MeasureCenteredXGap(bytes, 9.5, default));
        Assert.InRange(channel, 5.57, 5.62);
        Assert.InRange(mouth, 3.73, 3.78);
        Assert.Equal(digest, Digest(bytes));
    }

    [Fact]
    public void Gap_uses_physical_height_in_the_current_mesh_not_the_recipe_or_projection()
    {
        byte[] bytes = Clip(1.25);
        var scene = PrintableStlViewport.Read(bytes);
        double gap = Assert.IsType<double>(scene.MeasureCenteredXGap(bytes, 9.5 * 1.25, default));
        Assert.InRange(gap, 3.73, 3.78);
        Assert.NotEqual(gap, scene.MeasureCenteredXGap(bytes, 9.5, default));
    }

    [Fact]
    public void Closed_solid_has_no_inner_gap_and_clipped_or_cancelled_observations_do_not_pass()
    {
        var (mesh, problem) = PrintableStlBuilder.Build([new("add", "box", 0, 0, 0, 12, 12, 12)], default);
        Assert.True(mesh is not null, problem);
        byte[] bytes = mesh!.Stl;
        var scene = PrintableStlViewport.Read(bytes);
        Assert.Null(scene.MeasureCenteredXGap(bytes, 5.7, default));
        Assert.Null(scene.MeasureCenteredXGap(bytes.AsSpan(0, bytes.Length - 1), 5.7, default));
        Assert.Throws<OperationCanceledException>(() =>
            scene.MeasureCenteredXGap(bytes, 5.7, new CancellationToken(canceled: true)));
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
        Assert.Null(scene.MeasureCenteredXGap(bytes, height, default));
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
        Assert.Null(scene.MeasureCenteredXGap(bytes, chosen.Value, default));
        Assert.NotNull(scene.MeasureCenteredXGap(bytes, 9.5, default));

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
        Assert.Contains("!ownsView() || ct.IsCancellationRequested || revision != heightRevision", view);
        Assert.Contains("scene.MeasureCenteredXGap(heldBytes, z, ct)", view);
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
