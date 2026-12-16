using System.Buffers.Binary;
using System.Numerics;
using PaRuX.Services;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbVisiblePartInspectionTests
{
    private const string Scene = """ "scene":1,"scenes":[{"nodes":[2]},{"nodes":[1,0]}], """;
    private const string Nodes = """ "nodes":[{"mesh":0},{"mesh":0,"translation":[10,0,0]},{"mesh":1}], """;
    private const string Meshes = """
        "materials":[{"pbrMetallicRoughness":{"baseColorFactor":[1,0,0,1]}},{"pbrMetallicRoughness":{"baseColorFactor":[1,0,0,1]}}],
        "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0},
        {"mode":1,"attributes":{"POSITION":0},"indices":1,"material":0},
        {"attributes":{"POSITION":0},"indices":1,"material":1}]},
        {"primitives":[{"attributes":{"POSITION":0},"indices":1}]}],
        """;

    [Fact]
    public void Projects_exact_node_and_primitive_indices_independent_of_repeated_colors()
    {
        byte[] bytes = MakeGlb(Scene, Nodes, Meshes), unchanged = bytes.ToArray();
        GlbMeshData inspected = GlbMeshConverter.ParseGlb(bytes, true, inspectParts: true);
        Assert.Equal(new GlbPreviewPart[] { new(1,0,0,0,1), new(1,0,2,1,1),
            new(0,0,0,0,1), new(0,0,2,1,1) }, inspected.PreviewParts);
        Assert.Equal(4, inspected.TriangleCount);
        Assert.Single(inspected.PreviewColorRuns.Select(x => x.Rgb).Distinct());
        Assert.Equal(unchanged, bytes);
        Assert.Equal(GlbMeshConverter.ParseGlb(bytes).TriangleIndices, inspected.TriangleIndices);
        Assert.Empty(GlbMeshConverter.ParseGlb(bytes).PreviewParts);
    }

    [Fact]
    public void Inspecting_other_scene_does_not_inherit_previous_materials()
    {
        var bytes = MakeGlb(Scene.Replace("scene\":1", "scene\":0"), Nodes, Meshes);
        var inspected = GlbMeshConverter.ParseGlb(bytes, false, inspectParts: true);
        Assert.Equal(new GlbPreviewPart(2,1,0,null,1), Assert.Single(inspected.PreviewParts));
    }

    [Theory]
    [InlineData("9")]
    [InlineData("\"1\"")]
    [InlineData("null")]
    public void Invalid_reference_hides_inventory_rather_than_claiming_default_material(string value)
    {
        var bytes = MakeGlb(Scene, Nodes, Meshes.Replace("\"material\":1", "\"material\":" + value));
        var inspected = GlbMeshConverter.ParseGlb(bytes, true, inspectParts: true);
        Assert.Equal(4, inspected.TriangleCount);
        Assert.Empty(inspected.PreviewParts);
    }

    [Fact]
    public void Over_limit_inventory_is_not_reported_as_complete()
    {
        string nodes = """ "nodes":[ """ + string.Join(",", Enumerable.Repeat("""{"mesh":0}""",65)) + "],";
        var inspected = GlbMeshConverter.ParseGlb(MakeGlb("", nodes, Meshes), true, inspectParts:true);
        Assert.Equal(130, inspected.TriangleCount);
        Assert.Empty(inspected.PreviewParts);
    }

    [Fact]
    public void Read_only_part_dimensions_use_transformed_referenced_triangles_in_scene_axes()
    {
        const string nodes = """
            "nodes":[{"mesh":0,"translation":[-4,9,20],"scale":[2,3,4]},
            {"mesh":0,"translation":[7,-3,13],"scale":[1,2,3]},{"mesh":1}],
            """;
        byte[] source = MakeGlb(Scene, nodes, Meshes), original = source.ToArray();
        var (_, parts) = LocalGlbPreview.ReadWithParts(source, default);
        Assert.Equal(4, parts.Length);
        Assert.Equal(new GlbPreviewPart(1, 0, 0, 0, 1), parts[0].Descriptor);
        Assert.Equal(new GlbPreviewPart(1, 0, 2, 1, 1), parts[1].Descriptor);
        Assert.Equal(new Vector3(7, -3, 13), parts[0].MinMetres);
        Assert.Equal(new Vector3(8, 1, 22), parts[0].MaxMetres);
        Assert.Equal((1000d, 4000d, 9000d), parts[0].SizeMillimetres);
        Assert.Equal(parts[0].SizeMillimetres, parts[1].SizeMillimetres);
        Assert.Equal(new Vector3(-4, 9, 20), parts[2].MinMetres);
        Assert.Equal(new Vector3(-2, 15, 32), parts[2].MaxMetres);
        Assert.Equal((2000d, 6000d, 12000d), parts[2].SizeMillimetres);
        Assert.Equal(original, source);
    }

    [Fact]
    public void Inspection_does_not_estimate_a_part_when_inventory_cannot_be_proven()
    {
        byte[] source = MakeGlb(Scene, Nodes, Meshes.Replace("\"material\":1", "\"material\":9"));
        var (view, parts) = LocalGlbPreview.ReadWithParts(source, default);
        Assert.NotNull(view);
        Assert.Empty(parts);
    }

    [Fact]
    public void Cancelled_review_does_not_parse_the_source()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => LocalGlbPreview.ReadWithParts(Array.Empty<byte>(), cts.Token));
    }

    [Fact]
    public void Chat_displays_read_only_measurements_for_the_exact_selected_original_part()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("partChoice.SelectionChanged +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = source[start..source.IndexOf("content.Children.Add(partChoice);", start, StringComparison.Ordinal)];
        Assert.Contains("if (!StillHere()) return;", handler);
        Assert.Contains("partInfo.Text = string.Empty;", handler);
        Assert.Contains("var inspected = parts[partChoice.SelectedIndex];", handler);
        Assert.Contains("inspected.SizeMillimetres", handler);
        Assert.Contains("inspected.MinMetres", handler);
        Assert.Contains("inspected.MaxMetres", handler);
        Assert.DoesNotContain("SaveTransformedGlbCopyAsync", handler);
        Assert.DoesNotContain("IsPrimaryButtonEnabled", handler);
        int colorStart = source.IndexOf("GlbPreviewPart? SelectedColorPart()", StringComparison.Ordinal);
        Assert.True(colorStart > start);
        string colorSelection = source[colorStart..source.IndexOf("void UpdateColorControls()", colorStart, StringComparison.Ordinal)];
        Assert.Contains("parts[partChoice.SelectedIndex].Descriptor", colorSelection);
        Assert.Contains("part.NodeIndex.HasValue && part.MaterialIndex.HasValue ? part : null", colorSelection);
        Assert.DoesNotContain("uses == 1", colorSelection);
        Assert.Contains("LocalGlbMaterialCopy.Review(", source);
        Assert.DoesNotContain("SaveTransformedGlbCopyAsync", colorSelection);
    }

    [Fact]
    public void Isolating_exact_instance_discards_other_instances_and_unused_vertices_without_changing_original()
    {
        byte[] source = MakeGlb(Scene, Nodes, Meshes), original = source.ToArray();
        var (whole, parts) = LocalGlbPreview.ReadWithParts(source, default);
        var selected = LocalGlbPreview.ReadIsolatedPart(source, 1, parts[1].Descriptor, default);
        Assert.Equal(4, whole.TriangleCount);
        Assert.Equal(1, selected.TriangleCount);
        Assert.Equal(new Vector3(1, 2, 3), LocalGlbPreview.ModelBoundsMetres(selected));
        Assert.False(selected.HasPreviewColors); // Geometry-only, with no misleading shared material.
        Assert.Equal(original, source);
        Assert.Equal(4, LocalGlbPreview.Read(source).TriangleCount);
    }

    [Fact]
    public void Isolation_rejects_stale_ordinals_descriptor_and_incomplete_inventory()
    {
        byte[] source = MakeGlb(Scene, Nodes, Meshes);
        var (_, parts) = LocalGlbPreview.ReadWithParts(source, default);
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.ReadIsolatedPart(source, -1, parts[0].Descriptor, default));
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.ReadIsolatedPart(source, 0, parts[2].Descriptor, default));
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.ReadIsolatedPart(
            MakeGlb(Scene, Nodes, Meshes.Replace("\"material\":1", "\"material\":9")), 0, parts[0].Descriptor, default));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => LocalGlbPreview.ReadIsolatedPart(source, 0, parts[0].Descriptor, cts.Token));
    }

    [Fact]
    public void Isolation_is_reversible_and_never_participates_in_the_reviewed_copy()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("if (partChoice is { } selector)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string isolated = view[start..view.IndexOf("if (editAvailable)", start, StringComparison.Ordinal)];
        Assert.Contains("selector.SelectionChanged += (_, _) => HideIsolated()", isolated);
        Assert.Contains("closePart.Click += (_, _) => HideIsolated()", isolated);
        Assert.Contains("requested == selectionVersion && selector.SelectedIndex == index", isolated);
        Assert.Contains("if (!OwnsPart()) return;", isolated);
        Assert.Contains("ownsPreview: OwnsPart", isolated);
        Assert.DoesNotContain("activePreview =", isolated);
        Assert.DoesNotContain("revised =", isolated);
        Assert.DoesNotContain("SaveTransformedGlbCopyAsync", isolated);
    }

    private static byte[] MakeGlb(string scenes, string nodes, string meshes)
    {
        byte[] json = Encoding.UTF8.GetBytes($$"""
            {"asset":{"version":"2.0"},{{scenes}}{{nodes}}
            {{meshes}}
            "buffers":[{"byteLength":56}],"bufferViews":[{"buffer":0,"byteLength":48},
            {"buffer":0,"byteOffset":48,"byteLength":6}],
            "accessors":[{"bufferView":0,"componentType":5126,"count":4,"type":"VEC3"},
            {"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}]}
            """);
        int jsonLength = (json.Length + 3) & ~3;
        byte[] result = new byte[28 + jsonLength + 56];
        void Word(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at), value);
        Word(0, GlbMeshConverter.GlbMagic);
        Word(4, 2);
        Word(8, (uint)result.Length);
        Word(12, (uint)jsonLength);
        Word(16, GlbMeshConverter.ChunkTypeJson);
        result.AsSpan(20, jsonLength).Fill(0x20);
        json.CopyTo(result.AsSpan(20));
        int bin = 20 + jsonLength;
        Word(bin, 56);
        Word(bin + 4, GlbMeshConverter.ChunkTypeBin);
        int start = bin + 8;
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 12), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 28), 2f);
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 32), 3f);
        // This extreme, unused vertex must not contribute to any part size.
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 36), 5000f);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 50), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 52), 2);
        return result;
    }
}
