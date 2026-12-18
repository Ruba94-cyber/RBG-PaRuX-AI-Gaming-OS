using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlBedProjectionTests
{
    [Theory]
    [InlineData("Crea una clip per un cavo da 5 mm", 11.6, 12.0)]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", 82.0, 78.0)]
    public void Deterministic_reference_stl_has_measurable_bed_faces(string prompt, double width, double depth)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(prompt, out var recipe, out var error));
        Assert.Null(error);
        Assert.NotNull(recipe);
        var (mesh, problem) = PrintableStlBuilder.Build(recipe.Parts, default, recipe.HeightScale);
        Assert.True(mesh is not null, problem);
        var scene = PrintableStlViewport.Read(mesh!.Stl);
        Assert.InRange(scene.SizeMm.X, width - 0.21, width + 0.21);
        Assert.InRange(scene.SizeMm.Y, depth - 0.21, depth + 0.21);
        Assert.True(scene.BedFaceProjectionMm2 > width * depth / 2,
            $"Expected substantial measured underside, observed {scene.BedFaceProjectionMm2} mm².");
        Assert.True(scene.BedFaceProjectionMm2 <= width * depth * 1.02);
    }

    [Fact]
    public void Full_table_includes_downward_faces_not_sampled_by_the_viewport()
    {
        Vector3[] bottom = [new(0, 0, 0), new(10, 12, 0), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        byte[] source = Binary(Enumerable.Repeat(other, PrintableStlViewport.MaximumPreviewTriangles).Prepend(bottom));
        byte[] original = (byte[])source.Clone();
        var scene = PrintableStlViewport.Read(source);
        Assert.Equal(60.0, scene.BedFaceProjectionMm2);
        Assert.Equal(new Vector3(10, 12, 4), scene.SizeMm);
        Assert.Equal(PrintableStlViewport.MaximumPreviewTriangles, scene.PreviewTriangleCount);
        Assert.Equal(original, source);
    }

    [Theory]
    [InlineData(0.01f, true)]
    [InlineData(-0.049f, true)]
    [InlineData(0.051f, false)]
    [InlineData(-0.051f, false)]
    public void Every_vertex_of_a_measured_triangle_must_be_in_band(float corner, bool counted)
    {
        Vector3[] surface = [new(0, 0, 0), new(10, 12, corner), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        var scene = PrintableStlViewport.Read(Binary([surface, other, other, other]));
        double? expected = counted ? 60 : corner < 0 ? null : 0;
        Assert.Equal(expected, scene.BedFaceProjectionMm2);
    }

    [Fact]
    public void Upward_or_degenerate_faces_do_not_count_and_a_raised_mesh_is_outside_band()
    {
        Vector3[] up = [new(0, 0, 0), new(10, 0, 0), new(10, 12, 0)];
        Vector3[] flatLine = [new(0, 0, 0), new(2, 0, 0), new(4, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        Assert.Equal(0.0, PrintableStlViewport.Read(Binary([up, flatLine, other, other])).BedFaceProjectionMm2);
        var raised = new[] { up, flatLine, other, other }.Select(t => t.Select(v => v + Vector3.UnitZ).ToArray());
        Assert.Null(PrintableStlViewport.Read(Binary(raised)).BedFaceProjectionMm2);
    }

    [Fact]
    public void Incomplete_nonfinite_and_cancelled_meshes_do_not_produce_a_measurement()
    {
        Vector3[] face = [new(0, 0, 0), new(10, 12, 0), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        byte[] source = Binary([face, other, other, other]);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(source.AsSpan(0, source.Length - 1)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PrintableStlViewport.Read(source, cancelled.Token));
        BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(84 + 12), float.NaN);
        Assert.Throws<InvalidDataException>(() => PrintableStlViewport.Read(source));
    }

    [Theory]
    [InlineData("10", "12", "4", "CurrentAxes")]
    [InlineData("12.0", "10,0", "4.1", "QuarterTurnOnBed")]
    [InlineData("10", "12", "3.9", "ExceedsVolume")]
    [InlineData("9.9", "12.1", "4", "ExceedsVolume")]
    [InlineData("0", "12", "4", "InvalidVolume")]
    [InlineData("10e0", "12", "4", "InvalidVolume")]
    [InlineData("10,000", "12", "4", "InvalidVolume")]
    [InlineData("10.01", "12,02", "4", "CurrentAxes")]
    [InlineData("10", "12", "3,99", "ExceedsVolume")]
    [InlineData("12.01", "10,02", "4", "QuarterTurnOnBed")]
    [InlineData("10.0,1", "12", "4", "InvalidVolume")]
    [InlineData("10000.1", "12", "4", "InvalidVolume")]
    public void Build_volume_checks_current_axes_and_a_quarter_turn_without_editing(string x, string y, string z, string fit)
    {
        Vector3[] baseFace = [new(-5, -6, 0), new(5, 6, 0), new(5, -6, 0)];
        Vector3[] top = [new(-5, -6, 4), new(5, -6, 4), new(5, 6, 4)];
        byte[] source = Binary([baseFace, top, top, top]);
        byte[] original = (byte[])source.Clone();
        var scene = PrintableStlViewport.Read(source);
        Assert.Equal(fit, scene.CompareBuildVolume(x, y, z).ToString());
        Assert.Equal(new Vector3(10, 12, 4), scene.SizeMm);
        Assert.Equal(original, source);
    }

    [Fact]
    public void Build_volume_uses_unsampled_extrema_and_unrounded_dimensions()
    {
        Vector3[] beyond = [new(-0.02f, 0, 0), new(10, 12, 0), new(10, 0, 0)];
        Vector3[] other = [new(0, 0, 4), new(10, 0, 4), new(10, 12, 4)];
        byte[] source = Binary(Enumerable.Repeat(other, PrintableStlViewport.MaximumPreviewTriangles).Prepend(beyond));
        var scene = PrintableStlViewport.Read(source);
        Assert.Equal(PrintableBuildVolumeFit.ExceedsVolume, scene.CompareBuildVolume("10", "12", "4"));
        Assert.Equal(PrintableBuildVolumeFit.CurrentAxes, scene.CompareBuildVolume("10.1", "12", "4"));
    }

    [Fact]
    public void Build_volume_UI_is_under_receipt_verified_scope_and_does_not_save_or_send()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.PrintableViewport.cs")).ReplaceLineEndings("\n");
        int owned = view.IndexOf("if (canEdit)\n        {", StringComparison.Ordinal);
        int wiring = view.IndexOf("BuildPrintableVolumeReview(scene, () => !closed && scope.IsCurrent())", StringComparison.Ordinal);
        int body = view.IndexOf("private static Expander BuildPrintableVolumeReview", StringComparison.Ordinal);
        int end = view.IndexOf("private static StackPanel BuildPrintableGapReview", StringComparison.Ordinal);
        Assert.True(owned >= 0 && wiring > owned && body > wiring && end > body);
        string control = view[body..end];
        Assert.Contains("if (!ownsView()) return;", control);
        Assert.Contains("width.TextChanged += ClearResult;", control);
        Assert.Contains("depth.TextChanged += ClearResult;", control);
        Assert.Contains("height.TextChanged += ClearResult;", control);
        Assert.Contains("scene.ReviewBuildVolume", control);
        Assert.DoesNotContain("Publish", control);
        Assert.DoesNotContain("Save", control);
    }

    private static byte[] Binary(IEnumerable<Vector3[]> triangles)
    {
        var items = triangles.ToArray();
        byte[] bytes = new byte[84 + items.Length * 50];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)items.Length);
        for (int i = 0; i < items.Length; i++)
        for (int j = 0; j < 3; j++)
        {
            Vector3 point = items[i][j];
            var slot = bytes.AsSpan(84 + 50 * i + 12 + 12 * j);
            BinaryPrimitives.WriteSingleLittleEndian(slot, point.X);
            BinaryPrimitives.WriteSingleLittleEndian(slot[4..], point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(slot[8..], point.Z);
        }
        return bytes;
    }
}
