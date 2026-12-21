using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using System.Text;
using System.Threading;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbMaterialCopyTests
{
    private const string Scene = """ "scenes":[{"nodes":[0]}], """;
    private const string Nodes = """ "nodes":[{"mesh":0}], """;
    private const string Model = """
        "materials":[{"pbrMetallicRoughness":{"baseColorFactor":[0.125,0.25,0.5,1]}},
        {"pbrMetallicRoughness":{"baseColorFactor":[0.125,0.25,0.5,1]}}],
        "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]}],
        """;

    private const string TwoParts = """
        "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1}]},
                  {"primitives":[{"attributes":{"POSITION":0},"indices":1}]}],
        """;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    public void Quarter_turn_uses_the_selected_axis_and_origin_and_preserves_every_sibling(int choice, int selected)
    {
        const string scene = """ "scenes":[{"nodes":[0,1]}], """;
        const string nodes = """
            "nodes":[{"mesh":0,"translation":[3,1,2],"rotation":[0,0,0,1],"scale":[1,1,1]},
            {"mesh":1,"translation":[0,7,-4]}],
            """;
        byte[] source = MakeGlb(scene, nodes, TwoParts), original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        var turn = Assert.IsType<LocalGlbMaterialCopy.PartQuarterTurn>(LocalGlbMaterialCopy.PartQuarterTurn.FromChoice(choice));
        var rotated = LocalGlbMaterialCopy.ReviewPartQuarterTurn(source, before.PreviewParts[selected], turn, default);
        var after = LocalGlbPreview.ReadMesh(rotated.Bytes, true, true);
        Assert.Equal(2, rotated.View.TriangleCount);
        Assert.Equal(original, source);
        Assert.Equal(before.PreviewParts, after.PreviewParts);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        var pivot = selected == 0 ? new Vector3(3, 1, 2) : new Vector3(0, 7, -4);
        for (int i = 0; i < before.TriangleIndices.Length; i++)
        {
            int v = before.TriangleIndices[i];
            if (i / 3 != selected)
            {
                Assert.Equal(before.Positions[v], after.Positions[v]);
                Assert.Equal(before.Normals[v], after.Normals[v]);
                continue;
            }

            var expected = pivot + Expected(before.Positions[v] - pivot);
            Assert.InRange(Vector3.Distance(expected, after.Positions[v]), 0, .00001f);
            Assert.InRange(Vector3.Distance(Expected(before.Normals[v]), after.Normals[v]), 0, .00001f);
        }
        int oldSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        int newSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(rotated.Bytes.AsSpan(12));
        using var oldJson = JsonDocument.Parse(source.AsMemory(20, oldSize));
        using var newJson = JsonDocument.Parse(rotated.Bytes.AsMemory(20, newSize));
        var oldNodes = oldJson.RootElement.GetProperty("nodes");
        var newNodes = newJson.RootElement.GetProperty("nodes");
        Assert.Equal(oldNodes[1 - selected].GetRawText(), newNodes[1 - selected].GetRawText());
        Assert.Equal(oldNodes[selected].GetProperty("translation").GetRawText(),
            newNodes[selected].GetProperty("translation").GetRawText());
        Assert.Equal(source.AsSpan(20 + oldSize).ToArray(), rotated.Bytes.AsSpan(20 + newSize).ToArray());

        Vector3 Expected(Vector3 v) => choice switch
        {
            0 => new(v.X, -v.Z, v.Y),
            1 => new(v.X, v.Z, -v.Y),
            2 => new(v.Z, v.Y, -v.X),
            3 => new(-v.Z, v.Y, v.X),
            4 => new(-v.Y, v.X, v.Z),
            5 => new(v.Y, -v.X, v.Z),
            _ => throw new InvalidOperationException()
        };
    }

    [Theory]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"children":[1]},{"mesh":0}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0},{"mesh":0}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]},{"nodes":[0]}], """, """ "nodes":[{"mesh":0}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0,"scale":[1,-1,1]}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0,"scale":[1,2,1]}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0,"rotation":[0,0,1,0]}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]}], "animations":[], """, """ "nodes":[{"mesh":0}], """)]
    [InlineData(""" "scenes":[{"nodes":[0]}], "skins":[], """, """ "nodes":[{"mesh":0}], """)]
    public void Quarter_turn_refuses_parented_shared_or_unsupported_nodes(string scene, string nodes)
    {
        byte[] source = MakeGlb(scene, nodes, TwoParts), original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        Assert.Throws<InvalidDataException>(() =>
            LocalGlbMaterialCopy.ReviewPartQuarterTurn(source, before.PreviewParts[0], new(2, false), default));
        Assert.Equal(original, source);
    }

    [Fact]
    public void Quarter_turn_refuses_unselected_invalid_or_retired_requests()
    {
        byte[] source = MakeGlb(Scene, Nodes, Model);
        var shape = LocalGlbPreview.ReadMesh(source, true, true).PreviewParts[0];
        Assert.Null(LocalGlbMaterialCopy.PartQuarterTurn.FromChoice(-1));
        Assert.Null(LocalGlbMaterialCopy.PartQuarterTurn.FromChoice(6));
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.ReviewPartQuarterTurn(source, shape, new(3, false), default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            LocalGlbMaterialCopy.ReviewPartQuarterTurn(source, shape, new(1, false), canceled.Token));
    }

    [Fact]
    public void Quarter_turn_view_requires_the_exact_part_axis_and_same_separate_copy_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.Glb.cs"));
        int begin = view.IndexOf("partTurn.Click += async", StringComparison.Ordinal);
        int end = view.IndexOf("review.Click += async", Math.Max(0, begin), StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string action = view[begin..end];
        int prepare = action.IndexOf("LocalGlbMaterialCopy.ReviewPartQuarterTurn(source, selected, turn, editToken)", StringComparison.Ordinal);
        int gate = action.IndexOf("!InputsMatch() || !session.CanSaveGlbCopy(owner)", StringComparison.Ordinal);
        int admit = action.IndexOf("matchesReview = InputsMatch;", StringComparison.Ordinal);
        Assert.True(prepare >= 0 && gate > prepare && admit > gate);
        Assert.Contains("requested == reviewVersion && SelectedMovePart() == selected && SelectedPartTurn() == turn", action);
        Assert.Contains("partTurnChoice.SelectionChanged += (_, _) => { Invalidate(); UpdatePartQuarterTurn(); }", view);
        Assert.Contains("matchesReview?.Invoke() != true", view);
        Assert.Contains("TryLeaseReviewedGlb(path, originalDigest, ct)", view);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public void Independently_rooted_GLb_part_moves_only_its_ordered_geometry(bool existing, int index)
    {
        const string scene = """ "scenes":[{"nodes":[0,1]}], """;
        string nodes = existing ? """ "nodes":[{"mesh":0,"translation":[3,1,0]},{"mesh":1,"translation":[0,7,-4]}], """
            : """ "nodes":[{"mesh":0},{"mesh":1}], """;
        var source = MakeGlb(scene, nodes, TwoParts);
        var original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        var translated = LocalGlbMaterialCopy.ReviewPartMove(source, before.PreviewParts[index], new(125, -375, 54), default);
        var after = LocalGlbPreview.ReadMesh(translated.Bytes, true, true);
        Assert.Equal(2, translated.View.TriangleCount);
        Assert.Equal(original, source);
        Assert.Equal(before.PreviewParts, after.PreviewParts);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.Equal(before.Normals, after.Normals);
        for (int i = 0; i < before.TriangleIndices.Length; i++)
        {
            int v = before.TriangleIndices[i];
            var delta = after.Positions[v] - before.Positions[v];
            if (i / 3 != index) Assert.Equal(default(System.Numerics.Vector3), delta);
            else
            {
                Assert.Equal(.125, delta.X, 5);
                Assert.Equal(-.375, delta.Y, 5);
                Assert.Equal(.054, delta.Z, 5);
            }
        }
        int oldSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        int newSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(translated.Bytes.AsSpan(12));
        Assert.Equal(source.AsSpan(20 + oldSize).ToArray(), translated.Bytes.AsSpan(20 + newSize).ToArray());
    }

    [Theory]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"children":[1]},{"mesh":0}], """, 125)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0},{"mesh":0}], """, 125)]
    [InlineData(""" "scenes":[{"nodes":[0]},{"nodes":[0]}], """, """ "nodes":[{"mesh":0}], """, 125)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0,"translation":[100000,0,0]}], """, 1)]
    [InlineData(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0}], """, 0)]
    public void Part_move_refuses_unproven_custody_and_rounded_away_displacement(string scene, string nodes, int offset)
    {
        var source = MakeGlb(scene, nodes, TwoParts);
        var original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        Assert.Throws<InvalidDataException>(() =>
            LocalGlbMaterialCopy.ReviewPartMove(source, before.PreviewParts[0], new(offset, 0, 0), default));
        Assert.Equal(original, source);
    }

    [Fact]
    public void Part_move_review_owns_selection_and_offsets_until_the_existing_save()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", "Views", "ChatView.Glb.cs"));
        int begin = view.IndexOf("partMove.Click += async", StringComparison.Ordinal);
        int end = view.IndexOf("review.Click += async", Math.Max(0, begin), StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string action = view[begin..end];
        int prepare = action.IndexOf("LocalGlbMaterialCopy.ReviewPartMove(source, selected, offset, editToken)", StringComparison.Ordinal);
        int gate = action.IndexOf("!InputsMatch() || !session.CanSaveGlbCopy(owner)", StringComparison.Ordinal);
        int admit = action.IndexOf("matchesReview = InputsMatch;", StringComparison.Ordinal);
        Assert.True(prepare >= 0 && gate > prepare && admit > gate);
        Assert.Contains("requested == reviewVersion && SelectedMovePart() == selected", action);
        Assert.Contains("TryOffset(out var current) && current == offset", action);
        Assert.Contains("matchesReview?.Invoke() != true", view);
        Assert.Contains("partChoice.SelectionChanged += (_, _) => { Invalidate(); UpdatePartMove(); }", view);
    }

    [Fact]
    public void Exact_opaque_factor_round_trips_only_selected_member_and_preserves_bin_and_source()
    {
        byte[] source = MakeGlb(Scene, Nodes, Model), original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        var row = Assert.Single(before.PreviewParts);
        var (copy, view, old) = LocalGlbMaterialCopy.Review(source, row, new(0,1,0), default);
        Assert.Equal(new LocalGlbMaterialCopy.Color(.125,.25,.5), old);
        Assert.Equal(original, source);
        Assert.Equal(1,view.TriangleCount);
        var after = LocalGlbPreview.ReadMesh(copy, true, true);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.Equal(before.Positions, after.Positions);
        Assert.Equal(before.PreviewParts, after.PreviewParts);
        Assert.Equal(0x00FF00, Assert.Single(after.PreviewColorRuns).Rgb);
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(12));
        int oldLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        var text = Encoding.UTF8.GetString(copy, 20, length);
        Assert.Contains("baseColorFactor\":[0,1,0,1]", text);
        Assert.Contains("baseColorFactor\":[0.125,0.25,0.5,1]", text);
        Assert.Equal(source.AsSpan(20 + oldLength).ToArray(), copy.AsSpan(20 + length).ToArray());
    }

    [Fact]
    public void Same_mesh_instances_are_still_refused_even_when_one_is_inactive()
    {
        const string nodes = """ "nodes":[{"mesh":0},{"mesh":0}], """;
        byte[] source = MakeGlb(Scene, nodes, Model);
        var row = Assert.Single(LocalGlbPreview.ReadMesh(source, true, true).PreviewParts);
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.Review(source, row, new(1,0,0), default));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Recoloring_one_primitive_forks_only_its_shared_plain_material(bool bothVisible, bool meshFirst)
    {
        const string nodes = """ "nodes":[{"mesh":0},{"mesh":1,"translation":[3,0,0]}], """;
        const string meshes = """ "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]},{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]}], """;
        const string mats = """ "materials":[{"name":"shared","extras":{"tag":"keep"},"pbrMetallicRoughness":{"roughnessFactor":0.75,"baseColorFactor":[0.125,0.25,0.5,1]}},{"name":"unchanged"}], """;
        string scenes = bothVisible ? """ "scenes":[{"nodes":[0,1]}], """ : """ "scenes":[{"nodes":[0]},{"nodes":[1]}], """;
        byte[] source = MakeGlb(scenes, nodes, meshFirst ? meshes + mats : mats + meshes);
        byte[] original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        int selected = bothVisible ? 1 : 0;
        var (copy, view, old) = LocalGlbMaterialCopy.Review(source, before.PreviewParts[selected], new(0,0,1), default);
        var after = LocalGlbPreview.ReadMesh(copy, true, true);
        Assert.Equal(new LocalGlbMaterialCopy.Color(.125,.25,.5), old);
        Assert.Equal(original, source);
        Assert.Equal(before.Positions, after.Positions);
        Assert.Equal(before.Normals, after.Normals);
        Assert.Equal(before.TriangleIndices, after.TriangleIndices);
        Assert.Equal(before.TriangleCount, view.TriangleCount);
        Assert.Equal(0x0000ff, after.PreviewColorRuns[selected].Rgb);
        Assert.Equal(before.PreviewParts[selected] with { MaterialIndex = 2 }, after.PreviewParts[selected]);
        if (bothVisible)
        {
            Assert.Equal(before.PreviewParts[0], after.PreviewParts[0]);
            Assert.Equal(before.PreviewColorRuns[0], after.PreviewColorRuns[0]);
        }

        int oldSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(12));
        int newSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(12));
        Assert.Equal(source.AsSpan(20 + oldSize).ToArray(), copy.AsSpan(20 + newSize).ToArray());
        using var originalJson = System.Text.Json.JsonDocument.Parse(source.AsMemory(20, oldSize));
        using var updatedJson = System.Text.Json.JsonDocument.Parse(copy.AsMemory(20, newSize));
        var oldMats = originalJson.RootElement.GetProperty("materials");
        var newMats = updatedJson.RootElement.GetProperty("materials");
        Assert.Equal(oldMats[0].GetRawText(), newMats[0].GetRawText());
        Assert.Equal(oldMats[1].GetRawText(), newMats[1].GetRawText());
        Assert.Equal("keep", newMats[2].GetProperty("extras").GetProperty("tag").GetString());
        Assert.Equal(.75, newMats[2].GetProperty("pbrMetallicRoughness").GetProperty("roughnessFactor").GetDouble());
        var updatedMeshes = updatedJson.RootElement.GetProperty("meshes");
        Assert.Equal(0, updatedMeshes[1 - selected].GetProperty("primitives")[0].GetProperty("material").GetInt32());
    }

    [Theory]
    [InlineData(""" "baseColorTexture":{"index":0},"baseColorFactor" """)]
    [InlineData(""" "extras":{"baseColorFactor":[1,0,0,1]},"baseColorTexture":{"index":0},"baseColorFactor" """)]
    public void Textures_are_refused_and_never_treated_as_wire_material(string replacement)
    {
        byte[] source = MakeGlb(Scene, Nodes, Model.Replace("\"baseColorFactor\"", replacement));
        var part = Assert.Single(LocalGlbPreview.ReadMesh(source, true, true).PreviewParts);
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.Review(source, part, new(1,0,0), default));
    }

    [Fact]
    public void Changed_part_no_op_and_cancelled_requests_do_not_return_a_copy()
    {
        byte[] source = MakeGlb(Scene, Nodes, Model);
        var row = Assert.Single(LocalGlbPreview.ReadMesh(source, true, true).PreviewParts);
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.Review(source, row with { NodeIndex = 1 }, new(1,0,0), default));
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.Review(source, row, new(.125,.25,.5), default));
        Assert.Throws<OperationCanceledException>(() => LocalGlbMaterialCopy.Review(source, row, new(1,0,0), new(true)));
    }

    [Fact]
    public void Combined_transform_then_recolor_keeps_the_same_part_and_the_transformed_bin()
    {
        const string nodes = """ "nodes":[{"mesh":0},{"mesh":1,"translation":[3,0,0]}], """;
        const string scenes = """ "scenes":[{"nodes":[0,1]}], """;
        const string meshes = """
            "materials":[{"pbrMetallicRoughness":{"baseColorFactor":[0.125,0.25,0.5,1]}}],
            "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]},
            {"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]}],
            """;
        byte[] source = MakeGlb(scenes, nodes, meshes), original = source.ToArray();
        var before = LocalGlbPreview.ReadMesh(source, true, true);
        var selected = before.PreviewParts[1];
        var edit = new LocalGlbMaterialCopy.GeometryEdit(90, 0, 0, LocalGlbScalePercent.Uniform(200),
            false, default, false, false, null, false, null);
        byte[] geometryOnly = LocalGlbOrientation.TransformCopy(source, 90, 0, 200);
        var geometry = LocalGlbPreview.ReadMesh(geometryOnly, true, true);
        var (copy, view, old) = LocalGlbMaterialCopy.ReviewTransformed(source, selected, new(0, 0, 1), edit, default);
        var after = LocalGlbPreview.ReadMesh(copy, true, true);
        Assert.Equal(original, source);
        Assert.Equal(new LocalGlbMaterialCopy.Color(.125, .25, .5), old);
        Assert.Equal(2, view.TriangleCount);
        Assert.Equal(8d, LocalGlbPreview.ModelBoundsMetres(view).Z, 4);
        Assert.Equal(geometry.Positions, after.Positions);
        Assert.Equal(geometry.Normals, after.Normals);
        Assert.Equal(geometry.TriangleIndices, after.TriangleIndices);
        Assert.Equal(Bin(geometryOnly), Bin(copy));
        Assert.Equal(before.PreviewParts[0], after.PreviewParts[0]);
        Assert.Equal(before.PreviewColorRuns[0], after.PreviewColorRuns[0]);
        Assert.Equal(selected with { MaterialIndex = 1 }, after.PreviewParts[1]);
        Assert.Equal(0x0000ff, after.PreviewColorRuns[1].Rgb);

        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.ReviewTransformed(source,
            selected with { NodeIndex = 5 }, new(0, 0, 1), edit, default));
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.ReviewTransformed(source,
            selected, new(0, 0, 1), edit with { Yaw = 0, Scale = LocalGlbScalePercent.Uniform(100) }, default));
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.ReviewTransformed(
            new byte[LocalGlbOrientation.MaximumSourceBytes + 1], selected, new(0, 0, 1), edit, default));
        Assert.Throws<OperationCanceledException>(() => LocalGlbMaterialCopy.ReviewTransformed(
            source, selected, new(0, 0, 1), edit, new(true)));
        Assert.Equal(original, source);

        static byte[] Bin(byte[] bytes) =>
            bytes.AsSpan(20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12))).ToArray();
    }

    private static byte[] MakeGlb(string scenes, string nodes, string meshes)
    {
        byte[] json = Encoding.UTF8.GetBytes($$"""
            {"asset":{"version":"2.0"},{{scenes}}{{nodes}}
            {{meshes}}
            "buffers":[{"byteLength":44}],"bufferViews":[{"buffer":0,"byteLength":36},
            {"buffer":0,"byteOffset":36,"byteLength":6}],
            "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"},
            {"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}]}
            """);
        int jsonLength = (json.Length + 3) & ~3;
        byte[] result = new byte[28 + jsonLength + 44];
        void Word(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at), value);
        Word(0, GlbMeshConverter.GlbMagic);
        Word(4, 2);
        Word(8, (uint)result.Length);
        Word(12, (uint)jsonLength);
        Word(16, GlbMeshConverter.ChunkTypeJson);
        result.AsSpan(20, jsonLength).Fill(0x20);
        json.CopyTo(result.AsSpan(20));
        int bin = 20 + jsonLength;
        Word(bin, 44);
        Word(bin + 4, GlbMeshConverter.ChunkTypeBin);
        int start = bin + 8;
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 12), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 28), 1f);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 38), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 40), 2);
        return result;
    }
}
