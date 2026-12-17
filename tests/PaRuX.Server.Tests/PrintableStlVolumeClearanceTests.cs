using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlVolumeClearanceTests
{
    [Fact]
    public void Full_mesh_reports_exact_fit_and_per_axis_shortfall_in_both_bed_orientations()
    {
        byte[] source = Mesh();
        byte[] original = (byte[])source.Clone();
        var scene = PrintableStlViewport.Read(source);
        var review = Assert.IsType<PrintableStlViewport.BuildVolumeReview>(scene.ReviewBuildVolume("12", "10", "4"));
        Assert.Equal(PrintableBuildVolumeFit.QuarterTurnOnBed, review.Fit);
        Assert.Equal(new PrintableStlViewport.AxisClearance(2, -2, 0), review.Current);
        Assert.Equal(new PrintableStlViewport.AxisClearance(0, 0, 0), review.QuarterTurn);
        Assert.Equal(review.Fit, scene.CompareBuildVolume("12", "10", "4"));
        Assert.Equal(original, source);
    }

    [Fact]
    public void Vertical_shortfall_is_not_erased_by_a_quarter_turn_or_display_rounding()
    {
        var scene = PrintableStlViewport.Read(Mesh(extraHeight: 0.02f));
        var review = scene.ReviewBuildVolume("12", "10", "4")!.Value;
        Assert.Equal(PrintableBuildVolumeFit.ExceedsVolume, review.Fit);
        Assert.Equal(review.Current.Z, review.QuarterTurn.Z);
        Assert.Equal("−(<0.1)", PrintableStlViewport.AxisClearance.Describe(review.Current.Z, false));
        Assert.Equal("+(<0,1)", PrintableStlViewport.AxisClearance.Describe(-review.Current.Z, true));
    }

    [Fact]
    public void Invalid_volume_cannot_publish_partial_clearances()
    {
        var scene = PrintableStlViewport.Read(Mesh());
        Assert.Null(scene.ReviewBuildVolume("12", "10,0", "4,00"));
        Assert.Equal("+2,5", PrintableStlViewport.AxisClearance.Describe(2.5, true));
        Assert.Equal("0 (exact)", PrintableStlViewport.AxisClearance.Describe(0, false));
    }

    [Fact]
    public void Volume_panel_explains_both_orientations_without_editing_and_checks_ownership()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string compare = view.Split("private static Expander BuildPrintableVolumeReview(", StringSplitOptions.None)[1]
            .Split("void ClearResult(", StringSplitOptions.None)[0];
        Assert.Contains("if (!ownsView()) return;", compare);
        Assert.Contains("scene.ReviewBuildVolume(width.Text, depth.Text, height.Text)", compare);
        Assert.Contains("Axes(margins.Current)", compare);
        Assert.Contains("Axes(margins.QuarterTurn)", compare);
        Assert.Contains("rounded for display", compare);
        Assert.Contains("if (ownsView()) result.Text = summary;", compare);
        Assert.Contains("does not verify printability", compare);
        Assert.DoesNotContain("Save", compare);
    }

    private static byte[] Mesh(float extraHeight = 0)
    {
        Vector3[][] faces =
        [
            [new(-5, -6, 0), new(5, 6, 0), new(5, -6, 0)],
            [new(-5, -6, 4), new(5, -6, 4), new(5, 6, 4 + extraHeight)],
            [new(-5, -6, 4), new(5, 6, 4 + extraHeight), new(-5, 6, 4)],
            [new(-5, -6, 0), new(-5, 6, 0), new(5, 6, 0)]
        ];
        byte[] bytes = new byte[84 + 50 * faces.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)faces.Length);
        for (int face = 0; face < faces.Length; face++)
        for (int corner = 0; corner < 3; corner++)
        {
            Vector3 point = faces[face][corner];
            var target = bytes.AsSpan(84 + face * 50 + 12 + corner * 12);
            BinaryPrimitives.WriteSingleLittleEndian(target, point.X);
            BinaryPrimitives.WriteSingleLittleEndian(target[4..], point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(target[8..], point.Z);
        }
        return bytes;
    }
}
