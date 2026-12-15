using System.Buffers.Binary;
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
