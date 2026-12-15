using System.Buffers.Binary;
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

    [Theory]
    [InlineData(""" "nodes":[{"mesh":0},{"mesh":0}], """, "")]
    [InlineData(Nodes, """ ,{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]} """)]
    public void Hidden_material_reuse_is_refused_even_if_inspector_displays_one_visible_owner(string nodes, string mesh)
    {
        var model = Model.Replace(""" "material":0}]}], """.Trim(), """ "material":0}]} """.Trim() + mesh + "],");
        byte[] source = MakeGlb(Scene, nodes, model);
        var row = Assert.Single(LocalGlbPreview.ReadMesh(source, true, true).PreviewParts);
        Assert.Throws<InvalidDataException>(() => LocalGlbMaterialCopy.Review(source, row, new(1,0,0), default));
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
