using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbTargetSizeTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(90, true)]
    [InlineData(45, true)]
    public void A_cable_label_footprint_can_be_read_back_at_57_mm_after_rotation(int roll, bool unreferencedOutlier)
    {
        byte[] source = CableLabelBlank(unreferencedOutlier), originalBytes = source.ToArray();
        byte[] result = Transform(source, new(57), out LocalGlbPlacement placement, roll, useBoundsPivot: true);

        var mesh = LocalGlbPreview.ReadMesh(result);
        var original = LocalGlbPreview.ReadMesh(source);
        var used = mesh.TriangleIndices.Select(index => mesh.Positions[index]).ToArray();
        var min = new Vector3(used.Min(p => p.X), used.Min(p => p.Y), used.Min(p => p.Z));
        var max = new Vector3(used.Max(p => p.X), used.Max(p => p.Y), used.Max(p => p.Z));
        Vector3 mm = (max - min) * 1000;
        double factor = roll == 45 ? 57 / (60 / Math.Sqrt(2)) : 57 / 40d;
        AssertClose(roll == 0 ? 57 : roll == 90 ? 20 * factor : 57, mm.X);
        AssertClose(roll == 0 ? 20 * factor : 57, mm.Y);
        AssertClose(10 * factor, mm.Z);
        Assert.Equal(min, placement.AfterMin);
        Assert.Equal(max, placement.AfterMax);
        Assert.Equal(original.TriangleIndices, mesh.TriangleIndices);
        Assert.Equal(36, mesh.TriangleIndices.Length);
        Assert.Equal(unreferencedOutlier ? 9 : 8, mesh.VertexCount);
        Assert.Equal(Binary(source), Binary(result));
        Assert.Equal(originalBytes, source);
        Vector3 displayed = LocalGlbPreview.ModelBoundsMetres(LocalGlbPreview.Read(result)) * 1000;
        AssertClose(57, Math.Max(displayed.X, Math.Max(displayed.Y, displayed.Z)));
    }

    [Theory]
    [InlineData(1, 0, 60, 60, 30, 15)]
    [InlineData(1, 90, 55, 55, 110, 27.5)]
    [InlineData(2, 0, 50, 100, 50, 25)]
    [InlineData(3, 90, 30, 60, 120, 30)]
    public void A_selected_axis_sets_the_exact_final_dimension_without_stretching_the_others(
        int axis, int roll, int millimetres, double x, double y, double z)
    {
        byte[] source = CableLabelBlank(true), snapshot = source.ToArray();
        byte[] copy = Transform(source, new(millimetres, (LocalGlbTargetAxis)axis), out var placement,
            roll, ground: true, offset: new(2, 7, -3));
        Vector3 displayed = LocalGlbPreview.ModelBoundsMetres(LocalGlbPreview.Read(copy)) * 1000;
        AssertClose(x, displayed.X);
        AssertClose(y, displayed.Y);
        AssertClose(z, displayed.Z);
        AssertClose(7, placement.AfterMin.Y * 1000);
        Assert.Equal(LocalGlbPreview.ReadMesh(source).TriangleIndices, LocalGlbPreview.ReadMesh(copy).TriangleIndices);
        Assert.Equal(Binary(source), Binary(copy));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Axis_fit_rejects_flat_selected_dimensions_invalid_axis_and_excessive_scaling()
    {
        byte[] source = CableLabelBlank(false);
        int start = 28 + (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteSingleLittleEndian(source.AsSpan(start + i * 12 + 8), 0.2f);
        byte[] snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => Transform(source, new(5, LocalGlbTargetAxis.Z), out _));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(10, (LocalGlbTargetAxis)4), out _));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(1, LocalGlbTargetAxis.X), out _));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(100, LocalGlbTargetAxis.Y), out _));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Axis_choice_is_part_of_each_preview_draft_and_retires_old_copy_authority()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Chat_GLB_TargetSize_Axis", view);
        Assert.Contains("targetAxis.SelectionChanged += (_, _) => Invalidate();", view);
        Assert.Contains("target = parsed with { Axis = (LocalGlbTargetAxis)targetAxis.SelectedIndex };", view);
        Assert.Contains("currentTarget == target", view);
        Assert.Contains("targetMm.Text, targetAxis.SelectedIndex", view);
        Assert.Contains("targetAxis.SelectedIndex = settings.TargetAxisIndex;", view);
        Assert.Contains("targetAxis.SelectedIndex = 0;", view);
        Assert.Contains("!session.CanSaveGlbCopy(owner) || matchesReview?.Invoke() != true", view);
    }

    [Fact]
    public void Offsets_do_not_change_target_extent_and_end_up_in_the_same_reviewed_coordinates()
    {
        byte[] source = CableLabelBlank(false);
        Transform(source, new(57), out LocalGlbPlacement baseline, 90);
        Transform(source, new(57), out LocalGlbPlacement moved, 90, offset: new(11, -7, 9));
        AssertClose(11, (moved.AfterMin.X - baseline.AfterMin.X) * 1000);
        AssertClose(-7, (moved.AfterMin.Y - baseline.AfterMin.Y) * 1000);
        AssertClose(9, (moved.AfterMin.Z - baseline.AfterMin.Z) * 1000);
        AssertClose(57, (moved.AfterMax.Y - moved.AfterMin.Y) * 1000);
    }

    [Theory]
    [InlineData(false, 0, 100, 100, 100)]
    [InlineData(true, 90, 150, 100, 50)]
    public void Lateral_centering_keeps_vertical_bounds_after_rotation_and_before_explicit_displacement(
        bool unusedVertex, int roll, int x, int y, int z)
    {
        byte[] source = CableLabelBlank(unusedVertex), snapshot = source.ToArray();
        var scale = new LocalGlbScalePercent(x, y, z);
        var original = LocalGlbPreview.ReadMesh(source);
        var q = Quaternion.CreateFromYawPitchRoll(0, 0, roll * (MathF.PI / 180));
        var rotated = original.TriangleIndices.Select(index => Vector3.Transform(
            original.Positions[index] * scale.Factors, q)).ToArray();
        byte[] copy = LocalGlbOrientation.TransformCopy(source, 0, 0, scale, roll, default, false,
            new LocalGlbOffset(11, -7, 9), out LocalGlbPlacement placement, centerXZ: true);
        var reviewed = LocalGlbPreview.ReadMesh(copy);

        AssertClose(11, ((double)placement.AfterMin.X + placement.AfterMax.X) * 500);
        AssertClose(9, ((double)placement.AfterMin.Z + placement.AfterMax.Z) * 500);
        AssertClose(rotated.Min(v => v.Y) * 1000 - 7, placement.AfterMin.Y * 1000);
        AssertClose(rotated.Max(v => v.Y) * 1000 - 7, placement.AfterMax.Y * 1000);
        AssertClose((rotated.Max(v => v.X) - rotated.Min(v => v.X)) * 1000,
            (placement.AfterMax.X - placement.AfterMin.X) * 1000);
        AssertClose((rotated.Max(v => v.Z) - rotated.Min(v => v.Z)) * 1000,
            (placement.AfterMax.Z - placement.AfterMin.Z) * 1000);
        Assert.Equal(original.TriangleIndices, reviewed.TriangleIndices);
        Assert.Equal(Binary(source), Binary(copy));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Center_only_keeps_a_nonzero_y_and_grounding_still_has_its_previous_meaning()
    {
        byte[] source = CableLabelBlank(false);
        var scale = LocalGlbScalePercent.Uniform(100);
        byte[] copy = LocalGlbOrientation.TransformCopy(source, 0, 0, scale, 0, default, false,
            default, out var centered, centerXZ: true);
        AssertClose(0, ((double)centered.AfterMin.X + centered.AfterMax.X) * 500);
        AssertClose(0, ((double)centered.AfterMin.Z + centered.AfterMax.Z) * 500);
        AssertClose(-30, centered.AfterMin.Y * 1000);
        AssertClose(-10, centered.AfterMax.Y * 1000);
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(copy, 0, 0, scale, 0,
            default, false, default, out _, centerXZ: true));

        LocalGlbOrientation.TransformCopy(source, 0, 0, scale, 0, default, true,
            default, out var grounded);
        AssertClose(0, grounded.AfterMin.Y * 1000);
        AssertClose(0, ((double)grounded.AfterMin.X + grounded.AfterMax.X) * 500);
        AssertClose(0, ((double)grounded.AfterMin.Z + grounded.AfterMax.Z) * 500);
        LocalGlbOrientation.TransformCopy(source, 0, 0, scale, 0, default, true,
            default, out var groundOnly, keepGroundXZ: true);
        AssertClose(0, groundOnly.AfterMin.Y * 1000);
        AssertClose(100, groundOnly.AfterMin.X * 1000);
        AssertClose(200, groundOnly.AfterMin.Z * 1000);
    }

    [Fact]
    public void Centering_does_not_override_a_conflicting_ground_or_pivot_and_observes_cancellation()
    {
        byte[] source = CableLabelBlank(false), snapshot = source.ToArray();
        var scale = LocalGlbScalePercent.Uniform(100);
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0, scale, 0,
            default, true, default, out _, centerXZ: true));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0, scale, 0,
            default, false, default, out _, useBoundsPivot: true, centerXZ: true));
        Assert.ThrowsAny<OperationCanceledException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0, scale, 0,
            new CancellationToken(canceled: true), false, default, out _, centerXZ: true));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Lateral_centering_keeps_exact_proportional_size_review()
    {
        byte[] source = CableLabelBlank(true);
        LocalGlbOrientation.TransformCopy(source, 0, 0, LocalGlbScalePercent.Uniform(100), 0, default, false,
            default, out var centered, targetSize: new(57), centerXZ: true);
        AssertClose(57, (centered.AfterMax.X - centered.AfterMin.X) * 1000);
        AssertClose(0, ((double)centered.AfterMin.X + centered.AfterMax.X) * 500);
        AssertClose(0, ((double)centered.AfterMin.Z + centered.AfterMax.Z) * 500);
        AssertClose(-42.75, centered.AfterMin.Y * 1000);
    }

    [Fact]
    public void Lateral_center_choice_retires_any_prepared_preview_before_using_the_same_explicit_copy_flow()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        Assert.Contains("Chat_GLB_CenterXZ", view);
        Assert.Contains("centerXZ.Checked += (_, _) => Invalidate();", view);
        Assert.Contains("centerXZ.Unchecked += (_, _) => Invalidate();", view);
        Assert.Contains("ground.IsChecked != true && !UsesBoundsPivot()", view);
        Assert.Contains("bool centerXZRequested = CentersXZ();", view);
        Assert.Contains("CentersXZ() != centerXZRequested", view);
        Assert.Contains("targetSize: target, centerXZ: centerXZRequested", view);
        Assert.Contains("if (!InputsStillMatch())", view);
        Assert.Contains("!session.CanSaveGlbCopy(owner) || matchesReview?.Invoke() != true", view);
        Assert.Contains("SaveTransformedGlbCopyAsync(owner, reviewed, ReviewStillOwned, ct)", view);
    }

    [Theory]
    [InlineData(30, 0, 0, 1f)]
    [InlineData(-30, 37, 46, 1.15f)]
    public void Placement_comparison_preserves_translation_at_one_shared_scale(
        int offsetMm, int yaw, int pitch, float zoom)
    {
        byte[] source = CableLabelBlank(false), sourceSnapshot = source.ToArray();
        byte[] copy = LocalGlbOrientation.TransformCopy(source, 0, 0, LocalGlbScalePercent.Uniform(100), 0,
            default, false, new LocalGlbOffset(offsetMm, 0, 0), out LocalGlbPlacement placement);
        byte[] copySnapshot = copy.ToArray();
        var original = LocalGlbPreview.Read(source);
        var revised = LocalGlbPreview.Read(copy);
        const int width = 180, height = 152;
        Vector2 pan = new(7, -5);

        var centeredBefore = WireBounds(Frame(original, revised, false), width);
        var centeredAfter = WireBounds(Frame(revised, original, false), width);
        Assert.InRange(Vector2.Distance(centeredBefore.Center, centeredAfter.Center), 0, 1.5f);

        var before = WireBounds(Frame(original, revised, true), width);
        var after = WireBounds(Frame(revised, original, true), width);
        const float radians = MathF.PI / 180;
        Matrix4x4 rotation = Matrix4x4.CreateRotationZ(yaw * radians) * Matrix4x4.CreateRotationX(pitch * radians);
        Vector3 delta = Vector3.Transform(new Vector3(offsetMm / 1000f, 0, 0), rotation);
        Vector3 jointExtent = Vector3.Max(placement.BeforeMax, placement.AfterMax)
            - Vector3.Min(placement.BeforeMin, placement.AfterMin);
        float scale = Math.Min(width, height) * 0.67f / jointExtent.Length() * zoom;
        var expected = new Vector2(delta.X, -delta.Y) * scale;
        Assert.InRange(Vector2.Distance(expected, after.Center - before.Center), 0, 2f);
        Assert.InRange(Math.Abs(after.Width - before.Width), 0, 1);
        Assert.InRange(Math.Abs(after.Height - before.Height), 0, 1);
        Assert.True(before.MinX > 0 && after.MinX > 0 && before.MaxX < width - 1 && after.MaxX < width - 1);
        Assert.Equal(sourceSnapshot, source);
        Assert.Equal(copySnapshot, copy);

        byte[] Frame(PrintableStlViewport active, PrintableStlViewport other, bool keepModelPositions)
        {
            var bytes = new byte[width * height * 4];
            active.RenderComparisonInto(other, bytes, width, height, yaw, pitch, zoom, pan, keepModelPositions);
            return bytes;
        }
    }

    [Fact]
    public void Shared_position_is_an_optional_comparison_in_both_toggle_directions()
    {
        const string relative = "src/PaRuX.App/Services/LocalGlbPreviewPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int comparison = view.IndexOf("if (comparisonOriginal != null)", StringComparison.Ordinal);
        int control = view.IndexOf("automationPrefix + \"_KeepModelPositions\"", StringComparison.Ordinal);
        Assert.True(comparison >= 0 && control > comparison);
        Assert.False(LocalGlbPreviewCamera.Default.KeepModelPositions);
        var supplied = LocalGlbPreviewCamera.Default with { KeepModelPositions = true };
        Assert.True(supplied.KeepModelPositions);
        Assert.Contains("Camera start = initialCamera ?? Camera.Default;", view);
        Assert.Contains("bool keepModelPositions = start.KeepModelPositions;", view);
        Assert.Contains("IsChecked = keepModelPositions,", view);
        Assert.Contains("keepPositions.Checked += (_, _) => { keepModelPositions = true; Invalidate(); };", view);
        Assert.Contains("keepPositions.Unchecked += (_, _) => { keepModelPositions = false; Invalidate(); };", view);
        Assert.Contains("comparisonOriginal.RenderComparisonInto(scene, frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan, keepModelPositions, axis);", view);
        Assert.Contains("scene.RenderComparisonInto(comparisonOriginal, frame, width, height, cameraYaw, cameraPitch, cameraZoom, pan, keepModelPositions, axis);", view);
    }

    private static (int MinX, int MaxX, int Width, int Height, Vector2 Center) WireBounds(byte[] frame, int width)
    {
        int minX = width, minY = frame.Length / (width * 4), maxX = -1, maxY = -1;
        for (int i = 0; i < frame.Length; i += 4)
        {
            if (frame[i] == 0x1c && frame[i + 1] == 0x15 && frame[i + 2] == 0x10) continue;
            int pixel = i / 4, x = pixel % width, y = pixel / width;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
        Assert.True(maxX >= minX && maxY >= minY);
        return (minX, maxX, maxX - minX, maxY - minY, new((maxX + minX) * 0.5f, (maxY + minY) * 0.5f));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]  // Below the existing 25% transform floor.
    [InlineData(161)] // Above the existing 400% transform ceiling.
    [InlineData(1_000_001)]
    public void Unsupported_size_requests_leave_the_source_unchanged(int target)
    {
        byte[] source = CableLabelBlank(false), snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => Transform(source, new(target), out _));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Exact_size_still_refuses_independent_percentages_or_a_conflicting_ground_pivot()
    {
        byte[] source = CableLabelBlank(false);
        Assert.Throws<InvalidDataException>(() => Transform(source, new(57), out _, percent: new(110, 120, 130)));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(57), out _, ground: true, useBoundsPivot: true));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 90)]
    [InlineData(true, 90)]
    public void Ground_placement_is_independent_of_unused_points_outside_the_visible_mesh(bool keepXZ, int roll)
    {
        byte[] source = CableLabelBlank(true), snapshot = source.ToArray();
        byte[] ordinary = CableLabelBlank(false);
        var offset = new LocalGlbOffset(3, 5, -2);
        byte[] grounded = LocalGlbOrientation.TransformCopy(source, 0, 0, LocalGlbScalePercent.Uniform(100), roll,
            default, true, offset, out var actual, keepGroundXZ: keepXZ);
        LocalGlbOrientation.TransformCopy(ordinary, 0, 0, LocalGlbScalePercent.Uniform(100), roll,
            default, true, offset, out var withoutOutlier, keepGroundXZ: keepXZ);
        Assert.Equal(withoutOutlier, actual);
        AssertClose(5, actual.AfterMin.Y * 1000);
        if (!keepXZ)
        {
            AssertClose(3, ((double)actual.AfterMin.X + actual.AfterMax.X) * 500);
            AssertClose(-2, ((double)actual.AfterMin.Z + actual.AfterMax.Z) * 500);
        }
        Assert.Equal(Binary(source), Binary(grounded));
        Assert.Equal(snapshot, source);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 90)]
    public void One_exact_size_and_ground_copy_verifies_both_on_the_reopened_visible_surface(bool keepXZ, int roll)
    {
        byte[] source = CableLabelBlank(true), snapshot = source.ToArray();
        var offset = new LocalGlbOffset(3, -5, 6);
        byte[] revised = LocalGlbOrientation.TransformCopy(source, 0, 0, LocalGlbScalePercent.Uniform(100), roll,
            default, true, offset, out LocalGlbPlacement placement, keepGroundXZ: keepXZ, targetSize: new(57));
        var displayed = LocalGlbPreview.ModelBoundsMetres(LocalGlbPreview.Read(revised)) * 1000;
        AssertClose(57, Math.Max(displayed.X, Math.Max(displayed.Y, displayed.Z)));
        AssertClose(-5, placement.AfterMin.Y * 1000);
        if (keepXZ)
        {
            Transform(source, new(57), out var ungrounded, roll, offset: offset);
            AssertClose(ungrounded.AfterMin.X * 1000, placement.AfterMin.X * 1000);
            AssertClose(ungrounded.AfterMax.Z * 1000, placement.AfterMax.Z * 1000);
        }
        else
        {
            AssertClose(3, ((double)placement.AfterMin.X + placement.AfterMax.X) * 500);
            AssertClose(6, ((double)placement.AfterMin.Z + placement.AfterMax.Z) * 500);
        }
        Assert.Equal(Binary(source), Binary(revised));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Target_and_ground_controls_feed_one_review_without_enabling_separate_axes()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string gate = view.Split("bool TryTarget(out LocalGlbTargetSize? target)", StringSplitOptions.None)[1]
            .Split("LocalGlbScalePercent ReadScale()", StringSplitOptions.None)[0];
        Assert.Contains("if (separateAxes.IsChecked == true", gate);
        Assert.DoesNotContain("ground.IsChecked", gate);
        Assert.Contains("r, editToken, groundRequested,", view);
        Assert.Contains("targetSize: target, centerXZ: centerXZRequested", view);
    }

    [Fact]
    public void A_target_below_the_precision_of_off_origin_float_coordinates_is_refused()
    {
        byte[] source = CableLabelBlank(false, farFromOrigin: true), snapshot = source.ToArray();
        Assert.Throws<InvalidDataException>(() => Transform(source, new(57), out _));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Cancellation_and_effective_noop_do_not_return_a_copy()
    {
        byte[] source = CableLabelBlank(false), snapshot = source.ToArray();
        Assert.ThrowsAny<OperationCanceledException>(() => Transform(source, new(57), out _,
            ct: new CancellationToken(canceled: true)));
        Assert.Throws<InvalidDataException>(() => Transform(source, new(40), out _));
        Assert.Equal(snapshot, source);
    }

    [Theory]
    [InlineData("1", 1, 0)]
    [InlineData("57", 57, 0)]
    [InlineData("1000000", 1_000_000, 0)]
    [InlineData("1000000.0", 1_000_000, 0)]
    [InlineData("5.7", 5, 7)]
    [InlineData("57,4", 57, 4)]
    [InlineData("0", 0, 0)]
    [InlineData("0.4", 0, 0)]
    [InlineData("-57", 0, 0)]
    [InlineData("057", 0, 0)]
    [InlineData("5.70", 0, 0)]
    [InlineData("5,", 0, 0)]
    [InlineData("57mm", 0, 0)]
    [InlineData(" 57", 0, 0)]
    [InlineData("５７", 0, 0)]
    [InlineData("1000000.1", 0, 0)]
    [InlineData("1000001", 0, 0)]
    public void Exact_size_supports_at_most_one_decimal_and_no_implicit_rounding(string text, int expected, int tenths)
    {
        Assert.Equal(expected != 0, LocalGlbTargetSize.TryParse(text, out var parsed));
        Assert.Equal(expected, parsed.Millimetres);
        Assert.Equal(tenths, parsed.FractionTenths);
        if (expected != 0)
        {
            Assert.Equal(expected + tenths / 10m, parsed.TargetMillimetres);
            Assert.Equal(tenths == 0 ? 0.00025d : 0.00005d, parsed.VerificationToleranceMetres);
        }
    }

    [Theory]
    [InlineData("57.4", 0, 0)]
    [InlineData("57,4", 2, 90)]
    public void Fractional_target_is_verified_on_the_encoded_visible_axis(string text, int axisValue, int roll)
    {
        byte[] source = CableLabelBlank(false), untouched = source.ToArray();
        Assert.True(LocalGlbTargetSize.TryParse(text, out var size));
        var axis = (LocalGlbTargetAxis)axisValue;
        var target = size with { Axis = axis };
        byte[] result = Transform(source, target, out var placement, roll: roll);
        var extent = placement.AfterMax - placement.AfterMin;
        double verified = axis == LocalGlbTargetAxis.Y
            ? (double)placement.AfterMax.Y - placement.AfterMin.Y
            : Math.Max((double)extent.X, Math.Max((double)extent.Y, extent.Z));
        Assert.InRange(verified * 1000, 57.35, 57.45);
        Assert.Equal(Binary(source), Binary(result));
        Assert.Equal(untouched, source);
    }

    [Fact]
    public void Fractional_target_precision_does_not_invent_an_off_origin_fit()
    {
        byte[] source = CableLabelBlank(false, farFromOrigin: true), snapshot = source.ToArray();
        Assert.True(LocalGlbTargetSize.TryParse("57.4", out var size));
        Assert.Throws<InvalidDataException>(() => Transform(source, size, out _));
        Assert.Equal(snapshot, source);
    }

    [Theory]
    [InlineData("82.5; 37; 24", true)]
    [InlineData(" 82,5 ; 37 ; 24 ", true)]
    [InlineData("1000000; 1; 1.5", true)]
    [InlineData("82.50;37;24", false)]
    [InlineData("82.5;37", false)]
    [InlineData("82.5;37;24;5", false)]
    [InlineData("82.5;37;0", false)]
    [InlineData("1000000.1;37;24", false)]
    [InlineData("82.5;\n37;24", false)]
    [InlineData("82.5;3e1;24", false)]
    public void Exact_xyz_accepts_only_bounded_fixed_point_axes(string text, bool expected)
    {
        Assert.Equal(expected, LocalGlbAxisSizes.TryParse(text, out var result));
        if (expected)
        {
            Assert.True(result.IsSupported);
            Assert.Equal(LocalGlbTargetAxis.X, result.X.Axis);
            Assert.Equal(LocalGlbTargetAxis.Y, result.Y.Axis);
            Assert.Equal(LocalGlbTargetAxis.Z, result.Z.Axis);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Exact_xyz_uses_only_the_indexed_geometry_and_keeps_the_original_immutable(bool unusedPoint, bool ground)
    {
        byte[] source = CableLabelBlank(unusedPoint), original = source.ToArray();
        Assert.True(LocalGlbAxisSizes.TryParse("82.5;37;24", out var fitted));
        byte[] copy = ExactAxes(source, fitted, out var placement, ground: ground, offset: new(3, 1, -2));
        var redecoded = LocalGlbPreview.ModelBoundsMetres(LocalGlbPreview.Read(copy));
        AssertClose(82.5, (double)redecoded.X * 1000);
        AssertClose(37, (double)redecoded.Y * 1000);
        AssertClose(24, (double)redecoded.Z * 1000);
        AssertClose(40, ((double)placement.BeforeMax.X - placement.BeforeMin.X) * 1000);
        AssertClose(82.5, ((double)placement.AfterMax.X - placement.AfterMin.X) * 1000);
        Assert.Equal(Binary(original), Binary(copy));
        Assert.Equal(original, source);
        if (ground) AssertClose(1, (double)placement.AfterMin.Y * 1000);
    }

    [Fact]
    public void Exact_xyz_refuses_degenerate_out_of_range_and_lost_float_precision_without_clamping()
    {
        Assert.True(LocalGlbAxisSizes.TryParse("82.5;37;24", out var fitted));
        byte[] flat = CableLabelBlank(false);
        int start = 28 + (int)BinaryPrimitives.ReadUInt32LittleEndian(flat.AsSpan(12));
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteSingleLittleEndian(flat.AsSpan(start + i * 12 + 8), 0.2f);
        Assert.Throws<InvalidDataException>(() => ExactAxes(flat, fitted, out _));
        Assert.Throws<InvalidDataException>(() => ExactAxes(CableLabelBlank(false, farFromOrigin: true), fitted, out _));
        Assert.True(LocalGlbAxisSizes.TryParse("82.5;37;41", out var outside));
        Assert.Throws<InvalidDataException>(() => ExactAxes(CableLabelBlank(false), outside, out _));
    }

    [Fact]
    public void Exact_xyz_rejects_rotation_conflicting_sizing_identity_and_retired_review()
    {
        byte[] source = CableLabelBlank(false);
        Assert.True(LocalGlbAxisSizes.TryParse("82.5;37;24", out var fitted));
        Assert.Throws<InvalidDataException>(() => ExactAxes(source, fitted, out _, roll: 1));
        Assert.Throws<InvalidDataException>(() => ExactAxes(source, fitted, out _, scale: new(110, 100, 100)));
        Assert.Throws<InvalidDataException>(() => ExactAxes(source, fitted, out _, proportional: new(37)));
        Assert.True(LocalGlbAxisSizes.TryParse("40;20;10", out var unchanged));
        Assert.Throws<InvalidDataException>(() => ExactAxes(source, unchanged, out _));
        Assert.Throws<OperationCanceledException>(() => ExactAxes(source, fitted, out _, token: new(true)));
    }

    [Fact]
    public void Exact_xyz_controls_revoke_review_and_refuse_contradictions_until_rechecked()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Chat_GLB_ExactAxisSizes_Millimetres", view);
        Assert.Contains("exactAxisMm.TextChanged += (_, _) => Invalidate();", view);
        Assert.Contains("currentExactSizes == exactSizes", view);
        Assert.Contains("exactAxisSizes: exactSizes", view);
        Assert.Contains("exactAxisMm.Text = settings.ExactAxisSizes;", view);
        Assert.Contains("exactAxisMm.Text = string.Empty;", view);
        Assert.Contains("Requested X × Y × Z:", view);
        Assert.Contains("Verified from the preview copy’s geometry:", view);
        Assert.Contains("yaw.Value != 0 || pitch.Value != 0 || roll.Value != 0", view);
        Assert.Contains("!session.CanSaveGlbCopy(owner) || matchesReview?.Invoke() != true", view);
    }

    private static byte[] ExactAxes(byte[] bytes, LocalGlbAxisSizes target, out LocalGlbPlacement placement,
        bool ground = false, LocalGlbOffset offset = default, int roll = 0, LocalGlbScalePercent? scale = null,
        LocalGlbTargetSize? proportional = null, CancellationToken token = default) =>
        LocalGlbOrientation.TransformCopy(bytes, 0, 0, scale ?? LocalGlbScalePercent.Uniform(100), roll, token,
            ground, offset, out placement, targetSize: proportional, exactAxisSizes: target);

    private static byte[] Transform(byte[] input, LocalGlbTargetSize target, out LocalGlbPlacement placement,
        int roll = 0, bool useBoundsPivot = false, LocalGlbOffset offset = default, bool ground = false,
        LocalGlbScalePercent? percent = null, CancellationToken ct = default) =>
        LocalGlbOrientation.TransformCopy(input, 0, 0, percent ?? LocalGlbScalePercent.Uniform(100), roll, ct,
            ground, offset, out placement, useBoundsPivot: useBoundsPivot, targetSize: target);

    private static void AssertClose(double expected, double actual) => Assert.InRange(actual, expected - 0.02, expected + 0.02);

    private static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];

    private static byte[] CableLabelBlank(bool unreferencedOutlier, bool farFromOrigin = false)
    {
        // A 40 × 20 × 10 mm rectangular label blank, displaced from the GLB world origin.
        Vector3 corner = new(farFromOrigin ? 130_000 : 0.1f, -0.03f, 0.2f);
        Vector3[] box =
        [
            new(0, 0, 0), new(.04f, 0, 0), new(.04f, .02f, 0), new(0, .02f, 0),
            new(0, 0, .01f), new(.04f, 0, .01f), new(.04f, .02f, .01f), new(0, .02f, .01f)
        ];
        Vector3[] points = box.Select(v => v + corner).ToArray();
        if (unreferencedOutlier) points = [.. points, new(200, -100, 300)];
        ushort[] triangles = [
            0, 3, 2, 0, 2, 1, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4,
            1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];
        int vertexBytes = points.Length * 12;
        int length = vertexBytes + triangles.Length * 2;
        byte[] json = Encoding.UTF8.GetBytes($$"""
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],
            "nodes":[{"mesh":0}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1}]}],
            "buffers":[{"byteLength":{{length}}}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":{{vertexBytes}}},
            {"buffer":0,"byteOffset":{{vertexBytes}},"byteLength":{{triangles.Length * 2}}}],
            "accessors":[{"bufferView":0,"componentType":5126,"count":{{points.Length}},"type":"VEC3"},
            {"bufferView":1,"componentType":5123,"count":{{triangles.Length}},"type":"SCALAR"}]}
            """);
        int paddedLength = (json.Length + 3) & ~3;
        byte[] output = new byte[20 + paddedLength + 8 + length];
        Word(0, 0x46546C67);
        Word(4, 2);
        Word(8, (uint)output.Length);
        Word(12, (uint)paddedLength);
        Word(16, 0x4E4F534A);
        output.AsSpan(20, paddedLength).Fill(0x20);
        json.CopyTo(output.AsSpan(20));
        int bin = 20 + paddedLength;
        Word(bin, (uint)length);
        Word(bin + 4, 0x004E4942);
        int start = bin + 8;
        for (int i = 0; i < points.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(start + i * 12), points[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(start + i * 12 + 4), points[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(start + i * 12 + 8), points[i].Z);
        }
        for (int i = 0; i < triangles.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(start + vertexBytes + i * 2), triangles[i]);
        return output;

        void Word(int offset, uint word) => BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(offset), word);
    }
}
