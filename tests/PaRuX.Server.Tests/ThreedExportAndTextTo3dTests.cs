using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using Xunit;

using PaRuX.Services;

namespace PaRuX.Server.Tests;

public sealed class ThreedExportAndTextTo3dTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _threedDir;

    public ThreedExportAndTextTo3dTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "parux-3d-tests-" + Guid.NewGuid().ToString("N"));
        _threedDir = Path.Combine(_tempRoot, "generated", "3d");
        Directory.CreateDirectory(_threedDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void Offline_viewport_uses_actual_glb_geometry_without_modifying_input()
    {
        byte[] source = BuildCubeGlb();
        byte[] original = source.ToArray();
        PrintableStlViewport preview = LocalGlbPreview.Read(source);
        var first = new byte[96 * 72 * 4];
        var rotated = new byte[first.Length];
        preview.RenderInto(first, 96, 72, 0, 0, 1);
        preview.RenderInto(rotated, 96, 72, 28, 35, 1);
        Assert.Equal(12, preview.TriangleCount);
        Assert.False(first.SequenceEqual(rotated));
        Assert.Equal(original, source);
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData("", ",\"alphaMode\":\"BLEND\"", false)]
    [InlineData("", ",\"extensions\":{}", false)]
    [InlineData(",\"baseColorTexture\":{\"index\":0}", "", false)]
    public void Offline_wireframe_tints_only_supported_opaque_factor_materials(string extraPbr, string extra, bool tinted)
    {
        byte[] source = BuildCubeGlb();
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        string json = Encoding.UTF8.GetString(source, 20, n).TrimEnd()
            .Replace("\"primitives\":[{", "\"primitives\":[{\"material\":0,", StringComparison.Ordinal);
        json = json[..^1] + ",\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,0,0,1]" + extraPbr + "}" + extra + "}]}";
        byte[] metadata = Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) & ~3));
        byte[] colored = new byte[source.Length - n + metadata.Length];
        source.AsSpan(0, 20).CopyTo(colored);
        BinaryPrimitives.WriteUInt32LittleEndian(colored.AsSpan(8), (uint)colored.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(colored.AsSpan(12), (uint)metadata.Length);
        metadata.CopyTo(colored.AsSpan(20));
        source.AsSpan(20 + n).CopyTo(colored.AsSpan(20 + metadata.Length));

        byte[] unchanged = colored.ToArray();
        PrintableStlViewport preview = LocalGlbPreview.Read(colored);
        Assert.Equal(tinted, preview.HasPreviewColors);
        var frame = new byte[96 * 72 * 4];
        preview.RenderInto(frame, 96, 72, 0, 0, 1);
        Assert.Equal(tinted, Enumerable.Range(0, frame.Length / 4).Any(pixel => frame[4 * pixel + 2] > frame[4 * pixel] + 20));
        Assert.Empty(GlbMeshConverter.ParseGlb(colored).PreviewColorRuns);
        var wireRuns = LocalGlbPreview.ReadMesh(colored, readPreviewColors: true).PreviewColorRuns;
        if (tinted) Assert.Equal(new GlbWireColorRun(0, 12, 0xff0000), Assert.Single(wireRuns));
        else Assert.Empty(wireRuns);
        Assert.Equal(GlbMeshConverter.ExportStlBinary(GlbMeshConverter.ParseGlb(source)),
            GlbMeshConverter.ExportStlBinary(GlbMeshConverter.ParseGlb(colored)));
        Assert.Equal(unchanged, colored);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(35, 55)]
    public void Glb_comparison_preserves_relative_size_and_camera_when_switching_versions(float yaw, float pitch)
    {
        const int width = 240, height = 180;
        byte[] source = BuildCubeGlb(), exact = source.ToArray();
        byte[] proposed = LocalGlbOrientation.TransformCopy(source, 0, 0, 150);
        var original = LocalGlbPreview.Read(source);
        var revised = LocalGlbPreview.Read(proposed);
        byte[] before = new byte[width * height * 4], after = new byte[before.Length], again = new byte[before.Length];
        var pan = new Vector2(17, -9);
        original.RenderComparisonInto(revised, before, width, height, yaw, pitch, 1, pan);
        revised.RenderComparisonInto(original, after, width, height, yaw, pitch, 1, pan);
        original.RenderComparisonInto(revised, again, width, height, yaw, pitch, 1, pan);
        var oldBounds = HorizontalBounds(before);
        var newBounds = HorizontalBounds(after);
        Assert.InRange((newBounds.Right - newBounds.Left) / (float)(oldBounds.Right - oldBounds.Left), 1.44f, 1.56f);
        Assert.InRange(Math.Abs((oldBounds.Left + oldBounds.Right) - (newBounds.Left + newBounds.Right)), 0, 2);
        Assert.Equal(before, again);
        Assert.Equal(exact, source);

        static (int Left, int Right) HorizontalBounds(byte[] image)
        {
            int left = width, right = -1;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (image[(y * width + x) * 4] == 28) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
            Assert.True(right > left);
            return (left, right);
        }
    }

    [Theory]
    [InlineData("|\"uri\":\"https://invalid.example/model.bin\"", false)]
    [InlineData("|\"uri\":\"geometry.bin\"", false)]
    [InlineData("|\"uri\":\"data:application/octet-stream;base64,AAAA\"", false)]
    [InlineData("|\"images\":[{\"uri\":\"texture.png\"}]", true)]
    public void Offline_viewport_refuses_external_or_uri_buffers_before_parsing(string injection, bool root)
    {
        byte[] source = BuildCubeGlb();
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        string json = System.Text.Encoding.UTF8.GetString(source, 20, n).TrimEnd();
        if (root) json = json[..^1] + injection.Replace('|', ',') + "}";
        else json = json.Replace("\"buffers\":[{", "\"buffers\":[{" + injection[1..] + ",", StringComparison.Ordinal);
        byte[] newJson = System.Text.Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) & ~3));
        byte[] revised = new byte[source.Length - n + newJson.Length];
        source.AsSpan(0, 20).CopyTo(revised);
        BinaryPrimitives.WriteUInt32LittleEndian(revised.AsSpan(8), (uint)revised.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(revised.AsSpan(12), (uint)newJson.Length);
        newJson.CopyTo(revised.AsSpan(20));
        source.AsSpan(20 + n).CopyTo(revised.AsSpan(20 + newJson.Length));
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(revised));
    }

    [Theory]
    [InlineData("\"scene\":0")]
    [InlineData("\"mode\":4")]
    public void Viewport_and_export_refuse_duplicate_metadata_even_with_the_same_value(string member)
    {
        byte[] source = BuildCubeGlb();
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        string json = Encoding.UTF8.GetString(source, 20, n).TrimEnd();
        string duplicate = json.Replace(member, member + "," + member, StringComparison.Ordinal);
        Assert.NotEqual(json, duplicate);
        byte[] metadata = Encoding.UTF8.GetBytes(duplicate.PadRight((duplicate.Length + 3) & ~3));
        byte[] reordered = new byte[source.Length - n + metadata.Length];
        source.AsSpan(0, 20).CopyTo(reordered);
        BinaryPrimitives.WriteUInt32LittleEndian(reordered.AsSpan(8), (uint)reordered.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(reordered.AsSpan(12), (uint)metadata.Length);
        metadata.CopyTo(reordered.AsSpan(20));
        source.AsSpan(20 + n).CopyTo(reordered.AsSpan(20 + metadata.Length));

        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(reordered));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(reordered));
    }

    [Theory]
    [InlineData(GlbMeshConverter.ChunkTypeJson, false)]
    [InlineData(GlbMeshConverter.ChunkTypeBin, false)]
    [InlineData(0x46585445u, true)]
    public void Export_refuses_duplicate_known_chunks_but_still_ignores_unknown_extensions(uint type, bool accept)
    {
        byte[] source = BuildCubeGlb();
        byte[] extended = new byte[source.Length + 12];
        source.CopyTo(extended, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(8), (uint)extended.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(source.Length), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(source.Length + 4), type);
        if (accept) Assert.Equal(GlbMeshConverter.ParseGlb(source).TriangleIndices,
            GlbMeshConverter.ParseGlb(extended).TriangleIndices);
        else Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(extended));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Export_refuses_out_of_order_bin_or_an_unaligned_extension(bool beforeBin)
    {
        byte[] source = BuildCubeGlb();
        int insertion = beforeBin
            ? 20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12))
            : source.Length;
        int extensionLength = beforeBin ? 4 : 3;
        byte[] revised = new byte[source.Length + 8 + extensionLength];
        source.AsSpan(0, insertion).CopyTo(revised);
        BinaryPrimitives.WriteUInt32LittleEndian(revised.AsSpan(8), (uint)revised.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(revised.AsSpan(insertion), (uint)extensionLength);
        BinaryPrimitives.WriteUInt32LittleEndian(revised.AsSpan(insertion + 4), 0x46585445u);
        source.AsSpan(insertion).CopyTo(revised.AsSpan(insertion + 8 + extensionLength));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(revised));
    }

    [Fact]
    public void Offline_viewport_refuses_wrong_envelope_and_oversized_input()
    {
        byte[] source = BuildCubeGlb();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source.Concat(new byte[4]).ToArray()));
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(new byte[LocalGlbPreview.MaximumBytes + 1]));
    }

    [Fact]
    public void Local_glb_orientation_changes_world_vertices_but_preserves_original_binary_and_indices()
    {
        byte[] source = BuildCubeGlb();
        byte[] original = source.ToArray();
        byte[] copy = LocalGlbOrientation.RotateCopy(source, 90, 0);
        GlbMeshData before = GlbMeshConverter.ParseGlb(source), after = GlbMeshConverter.ParseGlb(copy);
        Assert.Equal(original, source);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.NotEqual(before.Positions[1], after.Positions[1]);
        Assert.InRange(Vector3.Distance(after.Positions[1], new Vector3(0, 0, -1)), 0f, 0.00001f);
        Assert.Equal(Binary(source), Binary(copy));
        byte[] followUp = LocalGlbOrientation.RotateCopy(copy, 90, 0);
        Assert.InRange(Vector3.Distance(GlbMeshConverter.ParseGlb(followUp).Positions[1], new Vector3(-1, 0, 0)), 0f, 0.00001f);
        Assert.Equal(Binary(source), Binary(followUp));

        static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];
    }

    [Fact]
    public void Roll_has_the_same_local_preview_and_stale_review_gate_as_other_model_edits()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "Views", "ChatView.Glb.cs"));
        Assert.Contains("Chat_GLB_Orientation_Roll", view, StringComparison.Ordinal);
        Assert.Contains("roll.ValueChanged += (_, _) => Invalidate();", view, StringComparison.Ordinal);
        Assert.Contains("(int)roll.Value != r", view, StringComparison.Ordinal);
        Assert.Contains("TransformCopy(source, y, p, percent, r, editToken, groundRequested,", view, StringComparison.Ordinal);
        Assert.Contains("Chat_GLB_ModelOffset_", view, StringComparison.Ordinal);
        Assert.Contains("axis.TextChanged += (_, _) => Invalidate();", view, StringComparison.Ordinal);
        Assert.Contains("currentOffset != offset", view, StringComparison.Ordinal);
        Assert.Contains("matchesReview?.Invoke() != true", view, StringComparison.Ordinal);
        Assert.Contains("Use Keep model positions and switch versions to see the move. The coordinates above report both models", view, StringComparison.Ordinal);
        Assert.Contains("session.CanEditChatMedia(owner, sourceCard, selectedPath)", view, StringComparison.Ordinal);
        // ea9b86824 holds a read-only-shared handle on the verified original through the save.
        Assert.Contains("ComputeGlbDigest(ReadLocalGlb(lease, ct), ct).AsSpan().SequenceEqual(originalDigest)", view, StringComparison.Ordinal);
        Assert.Contains("new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)", view, StringComparison.Ordinal);
        Assert.Contains("IncrementalHash.CreateHash(HashAlgorithmName.SHA256)", view, StringComparison.Ordinal);
        Assert.Contains("!ct.IsCancellationRequested && ReferenceEquals(XamlRoot, root)", view, StringComparison.Ordinal);
        Assert.Contains("session.ConversationChanged += Invalidate;", view, StringComparison.Ordinal);
        Assert.Contains("session.ConversationChanged -= Invalidate;", view, StringComparison.Ordinal);
        Assert.Contains("Unloaded += OnUnloaded;", view, StringComparison.Ordinal);
        Assert.Contains("Unloaded -= OnUnloaded;", view, StringComparison.Ordinal);
        Assert.True(view.IndexOf("session.ConversationChanged += Invalidate;", StringComparison.Ordinal)
            < view.IndexOf("await picker.PickSingleFileAsync();", StringComparison.Ordinal));
        Assert.Contains("if (selected == null || !StillHere()) return;", view, StringComparison.Ordinal);
        Assert.Contains("if (StillHere()) ShowGlbError();", view, StringComparison.Ordinal);
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(ct)", view, StringComparison.Ordinal);
        Assert.Contains("if (originalLease == null)", view, StringComparison.Ordinal);
        Assert.Contains("bool ReviewStillOwned() => StillHere() && matchesReview?.Invoke() == true && ReferenceEquals(revised, reviewed);", view, StringComparison.Ordinal);
        Assert.Contains("SaveTransformedGlbCopyAsync(owner, reviewed, ReviewStillOwned, ct)", view, StringComparison.Ordinal);
        Assert.Contains("ground.Checked += (_, _) => GroundModeChanged();", view, StringComparison.Ordinal);
        Assert.Contains("keepGroundXZ.Checked += (_, _) => Invalidate();", view, StringComparison.Ordinal);
        Assert.Contains("KeepGroundXZ() != keepXZRequested", view, StringComparison.Ordinal);
        Assert.Contains("keepGroundXZ: keepXZRequested", view, StringComparison.Ordinal);
        Assert.Contains("(ground.IsChecked == true) != groundRequested", view, StringComparison.Ordinal);
        Assert.Contains("editLifetime.Cancel();", view, StringComparison.Ordinal);
        Assert.Contains("Verified bounds (X × Y × Z)", view, StringComparison.Ordinal);
        Assert.Contains("Chat_GLB_IndependentScale", view, StringComparison.Ordinal);
        Assert.Contains("ReadScale() != percent", view, StringComparison.Ordinal);
        Assert.Contains("!ReadScale().IsIdentity", view, StringComparison.Ordinal);
        Assert.Contains("LocalGlbPreview.ModelBoundsMetres(scene)", view, StringComparison.Ordinal);
        string save = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.Glb.cs"));
        Assert.Contains("!ct.IsCancellationRequested && CanSaveGlbCopy(owner) && (sourceStillOwned?.Invoke() ?? true)", save, StringComparison.Ordinal);
        Assert.Contains("stream.WriteAsync(verifiedBytes.AsMemory(), ct)", save, StringComparison.Ordinal);
        Assert.Contains("if (owned && !retained)", save, StringComparison.Ordinal);
        Assert.Contains("if (!StillOwned()) return false;", save, StringComparison.Ordinal);
        Assert.Contains("StillOwned);", save, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 100, -0.5f, 0f, -0.5f)]
    [InlineData(-90, 200, -1f, 2f, -1f)]
    public void Grounding_centers_the_rotated_scaled_model_at_its_lowest_y_without_changing_geometry(
        int roll, int scale, float x, float y, float z)
    {
        byte[] source = BuildCubeGlb(), original = source.ToArray();
        byte[] output = LocalGlbOrientation.TransformCopy(source, 0, 0, scale, roll, groundModel: true);
        GlbMeshData before = LocalGlbPreview.ReadMesh(source), after = LocalGlbPreview.ReadMesh(output);
        Assert.Equal(original, source);
        Assert.Equal(Binary(source), Binary(output));
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.InRange(Vector3.Distance(after.Positions[0], new Vector3(x, y, z)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(after.Positions.Min(p => p.Y)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(after.Positions.Min(p => p.X) + after.Positions.Max(p => p.X)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(after.Positions.Min(p => p.Z) + after.Positions.Max(p => p.Z)), 0f, 0.00001f);

        static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];
    }

    [Theory]
    [InlineData("-0.001", "+2,75", "1000", -1, 2750, 1000000)]
    [InlineData("-1000,000", "0", "1.25", -1000000, 0, 1250)]
    [InlineData("-0", "0.00", "0,000", 0, 0, 0)]
    public void Offset_fields_have_culture_independent_signed_millimetre_precision(
        string x, string y, string z, int expectedX, int expectedY, int expectedZ)
    {
        Assert.True(LocalGlbOffset.TryParse(x, y, z, out var offset));
        Assert.Equal(new LocalGlbOffset(expectedX, expectedY, expectedZ), offset);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1,234.5")]
    [InlineData("1.2345")]
    [InlineData("1e2")]
    [InlineData("1000.001")]
    [InlineData("-1001")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("١")]
    [InlineData(".5")]
    [InlineData("1,")]
    [InlineData("-")]
    [InlineData("1234567890")]
    public void Ambiguous_or_out_of_range_offset_fields_refuse_the_whole_edit(string invalid)
    {
        Assert.False(LocalGlbOffset.TryParse("0", invalid, "0.125", out var offset));
        Assert.Equal(default, offset);
    }

    [Theory]
    [InlineData(false, 0, 100)]
    [InlineData(false, -90, 150)]
    [InlineData(true, -90, 150)]
    public void Model_translation_happens_last_and_reports_real_world_coordinates(bool ground, int roll, int scale)
    {
        byte[] source = BuildCubeGlb(), original = source.ToArray();
        var offset = new LocalGlbOffset(-1234, 2000, 375);
        var factors = LocalGlbScalePercent.Uniform(scale);
        var baseline = scale == 100 && roll == 0 && !ground
            ? LocalGlbPreview.ReadMesh(source)
            : LocalGlbPreview.ReadMesh(LocalGlbOrientation.TransformCopy(source, 0, 0, factors, roll, groundModel: ground));
        byte[] output = LocalGlbOrientation.TransformCopy(source, 0, 0, factors, roll, default, ground, offset, out var bounds);
        var actual = LocalGlbPreview.ReadMesh(output);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(original), System.Security.Cryptography.SHA256.HashData(source));
        Assert.Equal(Binary(source), Binary(output));
        Assert.Equal(baseline.TriangleIndices, actual.TriangleIndices);
        for (int i = 0; i < actual.Positions.Length; i++)
            Assert.InRange(Vector3.Distance(baseline.Positions[i] + offset.Metres, actual.Positions[i]), 0, 0.00001f);
        Assert.Equal(Vector3.Zero, bounds.BeforeMin);
        Assert.Equal(Vector3.One, bounds.BeforeMax);
        Assert.Equal(new Vector3(actual.Positions.Min(p => p.X), actual.Positions.Min(p => p.Y), actual.Positions.Min(p => p.Z)),
            bounds.AfterMin);
        Assert.Equal(new Vector3(actual.Positions.Max(p => p.X), actual.Positions.Max(p => p.Y), actual.Positions.Max(p => p.Z)),
            bounds.AfterMax);
        if (ground) Assert.InRange(Math.Abs(bounds.AfterMin.Y - 2f), 0, 0.00001f);

        static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];
    }

    [Fact]
    public void Translation_refuses_no_op_impossible_precision_and_cancellation()
    {
        byte[] source = BuildCubeGlb();
        var identity = LocalGlbScalePercent.Uniform(100);
        Assert.Throws<InvalidDataException>(() =>
            LocalGlbOrientation.TransformCopy(source, 0, 0, identity, 0, default, false, default, out _));
        Assert.Throws<InvalidDataException>(() =>
            LocalGlbOrientation.TransformCopy(source, 0, 0, identity, 0, default, false, new(1_000_001, 0, 0), out _));

        byte[] farFromOrigin = BuildMinimalGlb(
            [new(1_000_000, 0, 0), new(1_000_001, 0, 0), new(1_000_000, 1, 1)], [0, 1, 2]);
        byte[] exact = farFromOrigin.ToArray();
        Assert.Throws<InvalidDataException>(() =>
            LocalGlbOrientation.TransformCopy(farFromOrigin, 0, 0, identity, 0, default, false, new(1, 0, 0), out _));
        Assert.Equal(exact, farFromOrigin);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            LocalGlbOrientation.TransformCopy(source, 0, 0, identity, 0, cancelled.Token, false, new(1, 0, 0), out _));
    }

    [Fact]
    public void Cancelled_glb_edit_leaves_the_source_and_does_not_produce_a_copy()
    {
        byte[] source = BuildCubeGlb(), original = source.ToArray();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            LocalGlbOrientation.TransformCopy(source, 0, 0, 150, 90, cancelled.Token));
        Assert.Equal(original, source);
    }

    [Theory]
    [InlineData(90, 100, 1f)]
    [InlineData(-90, 150, -1.5f)]
    public void Roll_changes_world_coordinates_without_rewriting_mesh_bytes(int roll, int scale, float expectedY)
    {
        byte[] source = BuildCubeGlb(), original = source.ToArray();
        byte[] output = LocalGlbOrientation.TransformCopy(source, 0, 0, scale, roll);
        Assert.Equal(original, source);
        GlbMeshData before = LocalGlbPreview.ReadMesh(source), after = LocalGlbPreview.ReadMesh(output);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.InRange(Vector3.Distance(after.Positions[1], new Vector3(0, expectedY, 0)), 0f, 0.00001f);
        Assert.Equal(Binary(source), Binary(output));

        static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];
    }

    [Fact]
    public void Orientation_refuses_unselected_angles_and_models_without_an_explicit_scene()
    {
        byte[] source = BuildCubeGlb();
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.RotateCopy(source, 0, 0));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.RotateCopy(source, 181, 0));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.RotateCopy(source, 0, 181));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0, 100, -181));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(source, 0, 0, 100, 181));
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.RotateCopy(WithoutOrientationScene(), 90, 0));
    }

    [Theory]
    [InlineData(0, 25, 0.25f, 0f)]
    [InlineData(0, 150, 1.5f, 0f)]
    [InlineData(90, 200, 0f, -2f)]
    [InlineData(0, 400, 4f, 0f)]
    public void Model_scale_changes_world_dimensions_but_not_source_or_mesh_buffers(int yaw, int percent, float x, float z)
    {
        byte[] source = BuildCubeGlb(), original = source.ToArray();
        byte[] output = LocalGlbOrientation.TransformCopy(source, yaw, 0, percent);
        Assert.Equal(original, source);
        Assert.Equal(Binary(source), Binary(output));
        GlbMeshData mesh = LocalGlbPreview.ReadMesh(output);
        Assert.InRange(Vector3.Distance(mesh.Positions[1], new(x, 0, z)), 0f, 0.00001f);
        var bounds = LocalGlbPreview.Read(output).SizeMm;
        Assert.InRange(Vector3.Distance(bounds, new Vector3(percent / 100f)), 0f, 0.00001f);
        Assert.Equal(LocalGlbPreview.ReadMesh(source).TriangleIndices, mesh.TriangleIndices);

        static byte[] Binary(byte[] glb) => glb[(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12)))..];
    }

    [Fact]
    public void Independent_axes_change_before_rotation_without_touching_source_geometry()
    {
        byte[] source = BuildCubeGlb(), original = source.ToArray();
        var scale = new LocalGlbScalePercent(200, 50, 125);
        byte[] output = LocalGlbOrientation.TransformCopy(source, 90, 0, scale);
        var before = LocalGlbPreview.ReadMesh(source);
        var after = LocalGlbPreview.ReadMesh(output);
        Assert.Equal(original, source);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.InRange(Vector3.Distance(after.Positions[1], new(0, 0, -2)), 0f, 0.00001f);
        var preview = LocalGlbPreview.Read(output);
        Assert.InRange(Vector3.Distance(preview.SizeMm, new(1.25f, 2, 0.5f)), 0f, 0.00001f);
        Assert.InRange(Vector3.Distance(LocalGlbPreview.ModelBoundsMetres(preview), new(1.25f, 0.5f, 2)), 0f, 0.00001f);
        int Offset(byte[] glb) => 20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        Assert.Equal(source[Offset(source)..], output[Offset(output)..]);

        var grounded = LocalGlbPreview.ReadMesh(
            LocalGlbOrientation.TransformCopy(source, 0, 0, scale, groundModel: true));
        Assert.InRange(Math.Abs(grounded.Positions.Min(p => p.Y)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(grounded.Positions.Min(p => p.X) + grounded.Positions.Max(p => p.X)), 0f, 0.00001f);
        Assert.InRange(Math.Abs(grounded.Positions.Min(p => p.Z) + grounded.Positions.Max(p => p.Z)), 0f, 0.00001f);
    }

    [Theory]
    [InlineData(24, 100, 100)]
    [InlineData(100, 401, 100)]
    [InlineData(100, 100, 0)]
    public void An_out_of_bounds_axis_refuses_the_entire_transform(int x, int y, int z) =>
        Assert.Throws<InvalidDataException>(() =>
            LocalGlbOrientation.TransformCopy(BuildCubeGlb(), 0, 0, new LocalGlbScalePercent(x, y, z)));

    [Theory]
    [InlineData(-100)]
    [InlineData(0)]
    [InlineData(24)]
    [InlineData(100)]
    [InlineData(401)]
    public void Out_of_range_or_identity_scale_does_not_create_a_copy(int percent) =>
        Assert.Throws<InvalidDataException>(() => LocalGlbOrientation.TransformCopy(BuildCubeGlb(), 0, 0, percent));

    private static byte[] WithoutOrientationScene()
    {
        byte[] source = BuildCubeGlb();
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(source.AsSpan(20, len))!.AsObject();
        Assert.True(metadata.Remove("scenes"));
        string json = metadata.ToJsonString();
        byte[] newJson = System.Text.Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) & ~3));
        var output = new byte[source.Length - len + newJson.Length];
        source.AsSpan(0, 20).CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), (uint)output.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12), (uint)newJson.Length);
        newJson.CopyTo(output.AsSpan(20));
        source.AsSpan(20 + len).CopyTo(output.AsSpan(20 + newJson.Length));
        return output;
    }

    // ---- Minimal valid GLB builder for deterministic unit tests ----

    [Fact]
    public async Task Built_in_worker_glb_requires_exact_self_contained_framing()
    {
        string path = Path.Combine(_threedDir, "worker.glb");
        byte[] glb = BuildCubeGlb();
        await File.WriteAllBytesAsync(path, glb);
        Assert.Equal(glb, await ThreedGeneratedGlb.ReadAsync(path, CancellationToken.None));

        await File.WriteAllBytesAsync(path, glb.Concat(new byte[] { 0 }).ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => ThreedGeneratedGlb.ReadAsync(path, CancellationToken.None));

        await File.WriteAllBytesAsync(path, glb[..^4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ThreedGeneratedGlb.ReadAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task Built_in_worker_glb_rejects_external_resources_and_oversized_results()
    {
        string path = Path.Combine(_threedDir, "worker-resource.glb");
        byte[] original = BuildCubeGlb();
        int jsonLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(12));
        string json = Encoding.UTF8.GetString(original.AsSpan(20, jsonLength)).TrimEnd();
        int binHeader = 20 + jsonLength;
        byte[] external = ReplaceJson(json.Insert(json.LastIndexOf('}'), ",\"images\":[{\"uri\":\"outside.png\"}]"));
        await File.WriteAllBytesAsync(path, external);
        await Assert.ThrowsAsync<InvalidDataException>(() => ThreedGeneratedGlb.ReadAsync(path, CancellationToken.None));

        using (var large = new FileStream(path, FileMode.Create, FileAccess.Write))
            large.SetLength(ThreedGenerateResponse.MaximumLocalGlbBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => ThreedGeneratedGlb.ReadAsync(path, CancellationToken.None));

        byte[] ReplaceJson(string value)
        {
            int paddedLength = (Encoding.UTF8.GetByteCount(value) + 3) & ~3;
            byte[] updated = new byte[20 + paddedLength + original.Length - binHeader];
            original.AsSpan(0, 20).CopyTo(updated);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(updated.AsSpan(8), updated.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(updated.AsSpan(12), paddedLength);
            updated.AsSpan(20, paddedLength).Fill((byte)' ');
            Encoding.UTF8.GetBytes(value).CopyTo(updated, 20);
            original.AsSpan(binHeader).CopyTo(updated.AsSpan(20 + paddedLength));
            return updated;
        }
    }

    private static byte[] BuildCubeGlb(bool includeNormals = true, bool useUint32Indices = false)
    {
        Vector3[] positions =
        {
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(0, 0, 1), new(1, 0, 1), new(1, 1, 1), new(0, 1, 1)
        };
        int[] indices =
        {
            0, 2, 1, 0, 3, 2, // back
            4, 5, 6, 4, 6, 7, // front
            0, 1, 5, 0, 5, 4, // bottom
            2, 3, 7, 2, 7, 6, // top
            0, 4, 7, 0, 7, 3, // left
            1, 2, 6, 1, 6, 5  // right
        };
        Vector3[]? normals = includeNormals
            ? positions.Select(p => Vector3.Normalize(p - new Vector3(0.5f, 0.5f, 0.5f))).ToArray()
            : null;
        return BuildMinimalGlb(positions, indices, normals, useUint32Indices);
    }

    private static byte[] BuildMinimalGlb(
        Vector3[] positions,
        int[] indices,
        Vector3[]? normals = null,
        bool useUint32Indices = false, int triangleMode = 4, object[]? nodes = null)
    {
        using var binMs = new MemoryStream();
        Span<byte> scratch = stackalloc byte[12];
        int posOffset = 0;
        foreach (Vector3 p in positions)
        {
            BinaryPrimitives.WriteSingleLittleEndian(scratch[0..4], p.X);
            BinaryPrimitives.WriteSingleLittleEndian(scratch[4..8], p.Y);
            BinaryPrimitives.WriteSingleLittleEndian(scratch[8..12], p.Z);
            binMs.Write(scratch);
        }
        int posLength = (int)binMs.Position - posOffset;

        int normOffset = -1;
        int normLength = 0;
        if (normals != null)
        {
            normOffset = (int)binMs.Position;
            foreach (Vector3 n in normals)
            {
                BinaryPrimitives.WriteSingleLittleEndian(scratch[0..4], n.X);
                BinaryPrimitives.WriteSingleLittleEndian(scratch[4..8], n.Y);
                BinaryPrimitives.WriteSingleLittleEndian(scratch[8..12], n.Z);
                binMs.Write(scratch);
            }
            normLength = (int)binMs.Position - normOffset;
        }

        int idxOffset = (int)binMs.Position;
        foreach (int idx in indices)
        {
            if (useUint32Indices)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(scratch, (uint)idx);
                binMs.Write(scratch[..4]);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(scratch, (ushort)idx);
                binMs.Write(scratch[..2]);
            }
        }
        int idxLength = (int)binMs.Position - idxOffset;
        while (binMs.Position % 4 != 0) binMs.WriteByte(0);
        byte[] binChunk = binMs.ToArray();

        var bufferViews = new List<object>
        {
            new { buffer = 0, byteOffset = posOffset, byteLength = posLength }
        };
        var accessors = new List<object>
        {
            new { bufferView = 0, componentType = 5126, count = positions.Length, type = "VEC3" }
        };
        var attributes = new Dictionary<string, int> { ["POSITION"] = 0 };

        if (normals != null)
        {
            int bvIdx = bufferViews.Count;
            int accIdx = accessors.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = normOffset, byteLength = normLength });
            accessors.Add(new { bufferView = bvIdx, componentType = 5126, count = normals.Length, type = "VEC3" });
            attributes["NORMAL"] = accIdx;
        }

        int idxBvIdx = bufferViews.Count;
        int idxAccIdx = accessors.Count;
        bufferViews.Add(new { buffer = 0, byteOffset = idxOffset, byteLength = idxLength });
        accessors.Add(new
        {
            bufferView = idxBvIdx,
            componentType = useUint32Indices ? 5125 : 5123,
            count = indices.Length,
            type = "SCALAR"
        });

        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = nodes ?? [new { mesh = 0 }],
            meshes = new[]
            {
                new
                {
                    primitives = new[]
                    {
                        new { attributes, indices = idxAccIdx, mode = triangleMode }
                    }
                }
            },
            buffers = new[] { new { byteLength = binChunk.Length } },
            bufferViews,
            accessors
        };

        byte[] rawJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gltf));
        int paddedJsonLen = (rawJson.Length + 3) & ~3;
        byte[] jsonChunk = new byte[paddedJsonLen];
        Buffer.BlockCopy(rawJson, 0, jsonChunk, 0, rawJson.Length);
        for (int i = rawJson.Length; i < paddedJsonLen; i++) jsonChunk[i] = 0x20; // space padding per glTF 2.0 spec

        int totalLength = 12 + 8 + jsonChunk.Length + 8 + binChunk.Length;
        byte[] glb = new byte[totalLength];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), GlbMeshConverter.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), GlbMeshConverter.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLength);

        int o = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(o, 4), (uint)jsonChunk.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(o + 4, 4), GlbMeshConverter.ChunkTypeJson);
        Buffer.BlockCopy(jsonChunk, 0, glb, o + 8, jsonChunk.Length);
        o += 8 + jsonChunk.Length;

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(o, 4), (uint)binChunk.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(o + 4, 4), GlbMeshConverter.ChunkTypeBin);
        Buffer.BlockCopy(binChunk, 0, glb, o + 8, binChunk.Length);

        return glb;
    }

    // ---- 1. GLB -> OBJ / STL / USDZ round-trip tests ----

    [Theory]
    [InlineData(4, true)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    [InlineData(6, false)]
    public void Flattening_mirrored_instances_preserves_outward_normals_in_mesh_and_stl(int mode, bool explicitNormals)
    {
        // One parent mirrors X. Its first child remains mirrored, while
        // the second child mirrors again and is therefore not reversed.
        object[] nodes =
        [
            new { scale = new[] { -2, 1, 1 }, children = new[] { 1, 2 } },
            new { mesh = 0 },
            new { mesh = 0, scale = new[] { -1, 1, 1 }, translation = new[] { 0, 0, 2 } }
        ];
        Vector3[] positions = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, new(1, 1, 0)];
        int[] indices = mode switch { 4 => [0, 1, 2, 2, 1, 3], 5 => [0, 1, 2, 3], _ => [0, 1, 3, 2] };
        byte[] fixture = BuildMinimalGlb(positions, indices,
            explicitNormals ? Enumerable.Repeat(Vector3.UnitZ, 4).ToArray() : null, triangleMode: mode, nodes: nodes);
        GlbMeshData mesh = GlbMeshConverter.ParseGlb(fixture);
        Assert.Equal(4, mesh.TriangleCount);
        Assert.Equal(-2f, mesh.Positions[1].X);
        Assert.Equal(2f, mesh.Positions[5].X);
        Assert.All(mesh.Normals, normal => Assert.Equal(Vector3.UnitZ, normal));
        for (int triangle = 0; triangle < mesh.TriangleCount; triangle++)
        {
            int index = triangle * 3;
            Vector3 a = mesh.Positions[mesh.TriangleIndices[index]];
            Vector3 b = mesh.Positions[mesh.TriangleIndices[index + 1]];
            Vector3 c = mesh.Positions[mesh.TriangleIndices[index + 2]];
            Assert.True(Vector3.Cross(b - a, c - a).Z > 0);
        }

        byte[] stl = GlbMeshConverter.ExportStlBinary(mesh);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(stl.AsSpan(80, 4)));
        for (int triangle = 0; triangle < mesh.TriangleCount; triangle++)
            Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(84 + triangle * 50 + 8, 4)));
    }

    [Fact]
    public void Glb_to_Obj_exports_vertices_normals_and_faces_deterministically()
    {
        byte[] glb = BuildCubeGlb(includeNormals: true);
        GlbMeshData mesh = GlbMeshConverter.ParseGlb(glb);
        Assert.Equal(8, mesh.VertexCount);
        Assert.Equal(12, mesh.TriangleCount);

        byte[] obj1 = GlbMeshConverter.ExportObj(mesh);
        byte[] obj2 = GlbMeshConverter.ExportObj(mesh);
        Assert.Equal(obj1, obj2);

        string text = Encoding.UTF8.GetString(obj1);
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("o model", lines);
        Assert.Equal(8, lines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
        Assert.Equal(8, lines.Count(l => l.StartsWith("vn ", StringComparison.Ordinal)));
        Assert.Equal(12, lines.Count(l => l.StartsWith("f ", StringComparison.Ordinal)));
        Assert.Contains("f 1//1 3//3 2//2", lines);
    }

    [Fact]
    public void Glb_to_Binary_Stl_has_valid_header_triangle_count_and_computed_normals()
    {
        byte[] glb = BuildCubeGlb(includeNormals: false, useUint32Indices: true);
        GlbMeshData mesh = GlbMeshConverter.ParseGlb(glb);
        byte[] stl = GlbMeshConverter.ExportStlBinary(mesh);

        // 80-byte header + 4-byte count + 12 triangles * 50 bytes
        Assert.Equal(80 + 4 + 12 * 50, stl.Length);
        string header = Encoding.ASCII.GetString(stl, 0, 80).TrimEnd('\0');
        Assert.Contains("PaRuX", header);

        uint triCount = BinaryPrimitives.ReadUInt32LittleEndian(stl.AsSpan(80, 4));
        Assert.Equal(12u, triCount);

        // Inspect every triangle record
        for (int t = 0; t < 12; t++)
        {
            int off = 84 + t * 50;
            var normal = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 8, 4)));
            var v0 = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 12, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 16, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 20, 4)));
            var v1 = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 24, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 28, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 32, 4)));
            var v2 = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 36, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 40, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(off + 44, 4)));
            ushort attr = BinaryPrimitives.ReadUInt16LittleEndian(stl.AsSpan(off + 48, 2));

            Assert.Equal((ushort)0, attr);
            Vector3 expectedNormal = Vector3.Normalize(Vector3.Cross(v1 - v0, v2 - v0));
            Assert.InRange(Vector3.Distance(normal, expectedNormal), 0f, 1e-5f);
        }
    }

    [Fact]
    public void Glb_to_Usdz_produces_uncompressed_64byte_aligned_zip_with_valid_model_usda()
    {
        byte[] glb = BuildCubeGlb(includeNormals: true);
        GlbMeshData mesh = GlbMeshConverter.ParseGlb(glb);
        byte[] usdz = GlbMeshConverter.ExportUsdz(mesh);

        // Verify local file header: signature, STORE compression (0), and 64-byte payload alignment
        Assert.Equal(0x04034B50u, BinaryPrimitives.ReadUInt32LittleEndian(usdz.AsSpan(0, 4)));
        ushort compressionMethod = BinaryPrimitives.ReadUInt16LittleEndian(usdz.AsSpan(8, 2));
        Assert.Equal((ushort)0, compressionMethod);

        ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(usdz.AsSpan(26, 2));
        ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(usdz.AsSpan(28, 2));
        int payloadOffset = 30 + nameLen + extraLen;
        Assert.Equal(0, payloadOffset % 64);

        // Open with standard ZipArchive and verify model.usda contents
        using var ms = new MemoryStream(usdz, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        ZipArchiveEntry entry = Assert.Single(zip.Entries);
        Assert.Equal("model.usda", entry.FullName);
        Assert.Equal(entry.Length, entry.CompressedLength);

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        string usda = reader.ReadToEnd();
        Assert.StartsWith("#usda 1.0", usda);
        Assert.Contains("defaultPrim = \"Model\"", usda);
        Assert.Contains("def Xform \"Model\"", usda);
        Assert.Contains("def Mesh \"Mesh\"", usda);
        Assert.Contains("int[] faceVertexCounts = [3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3]", usda);
        Assert.Contains("int[] faceVertexIndices = [0, 2, 1,", usda);
        Assert.Contains("point3f[] points = [(0, 0, 0),", usda);
        Assert.Contains("normal3f[] normals = [", usda);
        Assert.Contains("uniform token subdivisionScheme = \"none\"", usda);
    }

    // ---- 2. Malformed / truncated / unsafe GLB rejection tests ----

    [Fact]
    public void Malformed_or_truncated_glb_is_rejected()
    {
        // Too small
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(new byte[8]));

        // Bad magic
        byte[] badMagic = BuildCubeGlb();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(badMagic));

        // Unsupported version
        byte[] badVersion = BuildCubeGlb();
        BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(4, 4), 1);
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(badVersion));

        // Truncated file
        byte[] truncated = BuildCubeGlb()[..40];
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(truncated));

        // Out-of-range vertex index
        byte[] badIndex = BuildMinimalGlb(
            new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0) },
            new[] { 0, 1, 99 });
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(badIndex));

        // Non-finite vertex position
        byte[] nanVertex = BuildMinimalGlb(
            new[] { new Vector3(float.NaN, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0) },
            new[] { 0, 1, 2 });
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(nanVertex));
    }

    [Fact]
    public void External_buffer_uri_in_glb_is_rejected()
    {
        string json = "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"byteLength\":36,\"uri\":\"../secret.bin\"}],\"bufferViews\":[],\"accessors\":[],\"meshes\":[{\"primitives\":[]}]}";
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int paddedLen = (jsonBytes.Length + 3) & ~3;
        byte[] glb = new byte[12 + 8 + paddedLen];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), GlbMeshConverter.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), GlbMeshConverter.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)glb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)paddedLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), GlbMeshConverter.ChunkTypeJson);
        Buffer.BlockCopy(jsonBytes, 0, glb, 20, jsonBytes.Length);
        for (int i = jsonBytes.Length; i < paddedLen; i++) glb[20 + i] = 0x20;

        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(glb));
    }

    // ---- 3. ThreedExportService path-traversal & export tests ----

    [Fact]
    public async Task Export_service_exports_all_three_formats_and_blocks_path_traversal()
    {
        var service = new ThreedExportService(_threedDir);
        string glbPath = Path.Combine(_threedDir, "cube.glb");
        await File.WriteAllBytesAsync(glbPath, BuildCubeGlb());

        foreach (string fmt in new[] { "obj", "stl", "usdz" })
        {
            ThreedExportResponse resp = await service.ExportAsync(new ThreedExportRequest
            {
                SourcePath = glbPath,
                Format = fmt
            }, CancellationToken.None);

            Assert.Equal(fmt, resp.Format);
            Assert.Equal(8, resp.VertexCount);
            Assert.Equal(12, resp.TriangleCount);
            Assert.True(File.Exists(resp.OutputPath));
            Assert.StartsWith(_threedDir, resp.OutputPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("." + fmt, Path.GetExtension(resp.OutputPath));
            Assert.True(resp.SizeBytes > 0);
        }

        // Relative path traversal
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportAsync(new ThreedExportRequest
        {
            SourcePath = Path.Combine("..", "outside.glb"),
            Format = "obj"
        }, CancellationToken.None));

        // Absolute path outside generated/3d
        string outsideGlb = Path.Combine(_tempRoot, "outside.glb");
        await File.WriteAllBytesAsync(outsideGlb, BuildCubeGlb());
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportAsync(new ThreedExportRequest
        {
            SourcePath = outsideGlb,
            Format = "stl"
        }, CancellationToken.None));

        // Sibling prefix-spoof directory (generated/3d-evil/cube.glb)
        string spoofDir = Path.Combine(_tempRoot, "generated", "3d-evil");
        Directory.CreateDirectory(spoofDir);
        string spoofGlb = Path.Combine(spoofDir, "cube.glb");
        await File.WriteAllBytesAsync(spoofGlb, BuildCubeGlb());
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportAsync(new ThreedExportRequest
        {
            SourcePath = spoofGlb,
            Format = "usdz"
        }, CancellationToken.None));

        // Non-GLB extension
        string fakePng = Path.Combine(_threedDir, "not-a-model.png");
        await File.WriteAllBytesAsync(fakePng, new byte[] { 1, 2, 3, 4 });
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportAsync(new ThreedExportRequest
        {
            SourcePath = fakePng,
            Format = "obj"
        }, CancellationToken.None));

        // Unsupported format
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportAsync(new ThreedExportRequest
        {
            SourcePath = glbPath,
            Format = "fbx"
        }, CancellationToken.None));
    }

    // ---- 4. Text-to-3D two-stage pipeline tests with stubs/fakes ----

    [Fact]
    public async Task Text_to_3d_pipeline_runs_both_stages_reports_progress_and_saves_glb()
    {
        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47 };
        byte[] validGlb = BuildCubeGlb();
        string? capturedPrompt = null;
        string? capturedImageB64 = null;
        var stages = new List<string>();

        var pipeline = new ThreedTextTo3dPipeline(
            getThreedStatus: _ => Task.FromResult(new ThreedEngineStatus { Installed = true, CudaVerified = true, DepthCacheDetected = true }),
            generateImage: (req, _) =>
            {
                capturedPrompt = req.Prompt;
                return Task.FromResult(new MediaAsset
                {
                    FileName = "ref_01.png",
                    MediaType = "image/png",
                    Base64Data = Convert.ToBase64String(fakePng)
                });
            },
            generateMesh: (req, _) =>
            {
                capturedImageB64 = req.SourceImageBase64;
                return Task.FromResult(new ThreedGenerateResponse
                {
                    FileName = "model.glb",
                    MediaType = "model/gltf-binary",
                    Base64Data = Convert.ToBase64String(validGlb),
                    DurationSeconds = 1.25
                });
            },
            isGamingActive: () => false,
            outputDirectory: _threedDir);

        var progress = new SyncProgress<ThreedPipelineProgress>(p => stages.Add(p.Stage));
        ThreedTextTo3dResponse result = await pipeline.GenerateAsync(
            new ThreedTextTo3dRequest { Prompt = "a low-poly wooden treasure chest" },
            progress,
            CancellationToken.None);

        Assert.Equal("a low-poly wooden treasure chest", capturedPrompt);
        Assert.Equal(Convert.ToBase64String(fakePng), capturedImageB64);
        Assert.True(File.Exists(result.SavedPath));
        Assert.StartsWith(_threedDir, result.SavedPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(".glb", Path.GetExtension(result.SavedPath));
        Assert.Equal("ref_01.png", result.ReferenceImageFileName);
        Assert.Equal(new[] { "checking_3d_engine", "generating_reference_image", "generating_3d_mesh", "completed" }, stages);

        // Verify the saved GLB is immediately exportable to OBJ/STL/USDZ
        var exporter = new ThreedExportService(_threedDir);
        ThreedExportResponse usdz = await exporter.ExportAsync(
            new ThreedExportRequest { SourcePath = result.SavedPath, Format = "usdz" },
            CancellationToken.None);
        Assert.True(File.Exists(usdz.OutputPath));
        Assert.Equal(12, usdz.TriangleCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Text_to_3d_does_not_generate_a_reference_before_local_depth_cache_is_confirmed(bool? detected)
    {
        int imageCalls = 0, meshCalls = 0;
        var pipeline = new ThreedTextTo3dPipeline(
            getThreedStatus: _ => Task.FromResult(new ThreedEngineStatus { Installed = true, DepthCacheDetected = detected }),
            generateImage: (_, _) => { imageCalls++; throw new InvalidOperationException("Must not generate."); },
            generateMesh: (_, _) => { meshCalls++; throw new InvalidOperationException("Must not generate."); },
            isGamingActive: () => false,
            outputDirectory: _threedDir);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pipeline.GenerateAsync(new ThreedTextTo3dRequest { Prompt = "a ceramic mug" }, null, CancellationToken.None));
        Assert.Contains("cached depth model could not be confirmed", ex.Message);
        Assert.Equal(0, imageCalls);
        Assert.Equal(0, meshCalls);
    }

    [Fact]
    public async Task Text_to_3d_never_spends_image_generation_when_local_depth_bytes_are_unverified()
    {
        int checks = 0;
        var pipeline = new ThreedTextTo3dPipeline(
            getThreedStatus: _ => Task.FromResult(new ThreedEngineStatus { Installed = true, DepthCacheDetected = true }),
            generateImage: (_, _) => throw new Xunit.Sdk.XunitException("Image generation must not start."),
            generateMesh: (_, _) => throw new Xunit.Sdk.XunitException("Mesh generation must not start."),
            isGamingActive: () => false,
            outputDirectory: _threedDir,
            verifyDepthInputs: _ => { checks++; return Task.FromResult(false); });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.GenerateAsync(
            new ThreedTextTo3dRequest { Prompt = "a local fixture" }, null, CancellationToken.None));
        Assert.Contains("did not match the pinned inputs", error.Message);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task Text_to_3d_pipeline_fails_honestly_when_3d_engine_missing_or_gaming_active_or_cancelled()
    {
        bool imageCalled = false;
        var missing3d = new ThreedTextTo3dPipeline(
            getThreedStatus: _ => Task.FromResult(new ThreedEngineStatus { Installed = false, LastError = "CUDA wheel missing" }),
            generateImage: (_, _) => { imageCalled = true; throw new Exception("should not run"); },
            generateMesh: (_, _) => throw new Exception("should not run"),
            isGamingActive: () => false,
            outputDirectory: _threedDir);

        InvalidOperationException missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            missing3d.GenerateAsync(new ThreedTextTo3dRequest { Prompt = "a ceramic mug" }, null, CancellationToken.None));
        Assert.Contains("CUDA wheel missing", missingEx.Message);
        Assert.False(imageCalled);

        // Gaming hard-off refusal
        var gamingPipeline = new ThreedTextTo3dPipeline(
            getThreedStatus: _ => Task.FromResult(new ThreedEngineStatus { Installed = true, DepthCacheDetected = true }),
            generateImage: (_, _) => throw new Exception("should not run"),
            generateMesh: (_, _) => throw new Exception("should not run"),
            isGamingActive: () => true,
            outputDirectory: _threedDir);
        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() =>
            gamingPipeline.GenerateAsync(new ThreedTextTo3dRequest { Prompt = "a ceramic mug" }, null, CancellationToken.None));

        // Cancellation between Stage 1 and Stage 2
        using var cts = new CancellationTokenSource();
        bool stage2Called = false;
        var cancelPipeline = new ThreedTextTo3dPipeline(
            getThreedStatus: _ => Task.FromResult(new ThreedEngineStatus { Installed = true, DepthCacheDetected = true }),
            generateImage: (_, _) =>
            {
                cts.Cancel();
                return Task.FromResult(new MediaAsset { FileName = "ref.png", Base64Data = Convert.ToBase64String(new byte[] { 1, 2, 3 }) });
            },
            generateMesh: (_, _) => { stage2Called = true; throw new Exception("should not run"); },
            isGamingActive: () => false,
            outputDirectory: _threedDir);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelPipeline.GenerateAsync(new ThreedTextTo3dRequest { Prompt = "a ceramic mug" }, null, cts.Token));
        Assert.False(stage2Called);
    }

    [Fact]
    public async Task Core_http_routes_reject_invalid_export_and_empty_text_to_3d_prompt()
    {
        using var factory = new ApiSecurityTests.PaRuXFactory();
        using HttpClient client = factory.CreateClient();
        ServerState state = factory.Services.GetRequiredService<ServerState>();
        client.DefaultRequestHeaders.Add("X-PaRuX-Token", state.Token);

        HttpResponseMessage badExport = await client.PostAsJsonAsync("/api/v1/threed/export", new ThreedExportRequest
        {
            SourcePath = "../escape.glb",
            Format = "obj"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badExport.StatusCode);

        HttpResponseMessage badText3d = await client.PostAsJsonAsync("/api/v1/threed/text-to-3d", new ThreedTextTo3dRequest
        {
            Prompt = "   "
        });
        Assert.Equal(HttpStatusCode.BadRequest, badText3d.StatusCode);
    }

    [Fact]
    public void Create_workspace_exposes_text_to_3d_and_export_controls_with_automation_ids_and_localization()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "PaRuX.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        string view = File.ReadAllText(Path.Combine(dir!.FullName, "src", "PaRuX.App", "Views", "CreateWorkspaceView.cs"));

        foreach (string id in new[]
        {
            "Create_Threed_Mode_ComboBox",
            "Create_Threed_Mode_Image_Item",
            "Create_Threed_Mode_Text_Item",
            "Create_Threed_Prompt_Box",
            "Create_Threed_Run_Button",
            "Create_Threed_Export_Panel",
            "Create_Threed_Export_Obj_Button",
            "Create_Threed_Export_Stl_Button",
            "Create_Threed_Export_Usdz_Button"
        })
        {
            Assert.Contains(id, view, StringComparison.Ordinal);
        }

        Assert.Contains("Testo → 3D", view, StringComparison.Ordinal);
        Assert.Contains("Immagine → 3D", view, StringComparison.Ordinal);
        Assert.Contains("Esporta OBJ", view, StringComparison.Ordinal);
        Assert.Contains("Esporta STL", view, StringComparison.Ordinal);
        Assert.Contains("Esporta USDZ", view, StringComparison.Ordinal);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
