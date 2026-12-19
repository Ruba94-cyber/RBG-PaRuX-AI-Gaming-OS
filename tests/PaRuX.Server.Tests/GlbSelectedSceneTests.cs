using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbSelectedSceneTests
{
    private const string TwoNodes = """ "nodes":[{"mesh":0},{"mesh":0,"translation":[10,0,0],"scale":[2,1,1]}], """;

    [Theory]
    [InlineData(""" "scene":0,"scenes":[{"nodes":[]},{"nodes":[1]}], """, TwoNodes)]
    [InlineData(""" "scene":0,"scenes":[{},{"nodes":[1]}], """, TwoNodes)]
    [InlineData(""" "scene":0,"scenes":[{"nodes":[0]},{"nodes":[1]}], """, """ "nodes":[{},{"mesh":0}], """)]
    [InlineData(""" "scene":99,"scenes":[{"nodes":[0]},{"nodes":[1]}], """, TwoNodes)]
    [InlineData(""" "scene":"1","scenes":[{"nodes":[0]},{"nodes":[1]}], """, TwoNodes)]
    [InlineData(""" "scene":0,"scenes":[{"nodes":[9]},{"nodes":[1]}], """, TwoNodes)]
    [InlineData(""" "scene":0,"scenes":[{"nodes":[0,9]},{"nodes":[1]}], """, TwoNodes)]
    [InlineData(""" "scene":0,"scenes":[{"nodes":[0]}], """, "")]
    [InlineData(""" "scene":1, """, TwoNodes)]
    public void Empty_or_invalid_selected_scene_cannot_preview_other_meshes(string scene, string nodes)
    {
        byte[] source = MakeGlb(scene, nodes), unchanged = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData(""" "scene":1,"scenes":[{"nodes":[0]},{"nodes":[1]}], """, 10, 2, 1)]
    [InlineData(""" "scenes":[{"nodes":[0]},{"nodes":[1]}], """, 0, 1, 1)]
    [InlineData("", 0, 12, 2)]
    public void Visible_bounds_follow_the_exact_active_scene_and_keep_legacy_defaults(
        string sceneSelection, int minX, int sizeX, int triangles)
    {
        byte[] source = MakeGlb(sceneSelection, TwoNodes), unchanged = source.ToArray();
        GlbMeshData mesh = LocalGlbPreview.ReadMesh(source);
        var viewport = LocalGlbPreview.Read(source);
        Assert.Equal((float)minX, mesh.Positions.Min(vertex => vertex.X));
        Assert.Equal((float)sizeX, LocalGlbPreview.ModelBoundsMetres(viewport).X);
        Assert.Equal(triangles, viewport.TriangleCount);
        Assert.Equal((uint)triangles, BinaryPrimitives.ReadUInt32LittleEndian(GlbMeshConverter.ExportStlBinary(mesh).AsSpan(80)));
        byte[] frame = new byte[128 * 128 * 4];
        viewport.RenderInto(frame, 128, 128, 35, 55, 1);
        Assert.Contains(frame.Where((_, i) => i % 4 != 3), channel => channel > 32);
        Assert.Equal(unchanged, source);
    }

    [Fact]
    public void Scene_less_mesh_only_legacy_document_still_has_geometry()
    {
        byte[] source = MakeGlb("", "");
        Assert.Equal(3, LocalGlbPreview.ReadMesh(source).VertexCount);
        Assert.Equal(1, LocalGlbPreview.Read(source).TriangleCount);
    }

    [Theory]
    [InlineData("""{"mesh":0,"children":[9]}""")]
    [InlineData("""{"mesh":0,"children":[0]}""")]
    [InlineData("""{"mesh":0,"children":[1,1]},{"mesh":0}""")]
    [InlineData("""{"mesh":0,"children":["1"]},{"mesh":0}""")]
    [InlineData("""{"mesh":0,"children":null}""")]
    [InlineData("""{"mesh":0,"children":[1]},{"mesh":9}""")]
    [InlineData("""{"mesh":0,"children":[1]},{"mesh":"0"}""")]
    [InlineData("""{"mesh":0,"children":[1]},{"children":[2,3]},{"children":[3]},{"mesh":0}""")]
    public void Invalid_selected_descendants_cannot_produce_a_partial_preview_or_conversion(string nodes)
    {
        byte[] source = MakeGlb(""" "scene":0,"scenes":[{"nodes":[0]}], """, $""" "nodes":[{nodes}], """);
        byte[] unchanged = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData("""{"mesh":0},{"mesh":2147483648}""")]
    [InlineData("""{"mesh":0,"children":[2147483648]}""")]
    public void Scene_less_out_of_range_numeric_references_preserve_the_existing_failure(string nodes)
    {
        byte[] source = MakeGlb("", $""" "nodes":[{nodes}], """);
        Assert.Throws<FormatException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<FormatException>(() => GlbMeshConverter.ParseGlb(source));
    }

    [Fact]
    public void Reaching_the_selected_hierarchy_depth_limit_does_not_hide_a_deeper_branch()
    {
        string nodes = string.Join(",", Enumerable.Range(0, 65)
            .Select(i => $$"""{"mesh":0,"children":[{{i + 1}}]}""")) + ",{}";
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0]}], """, $""" "nodes":[{nodes}], """);
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
    }

    [Fact]
    public void Invalid_inactive_subtree_does_not_change_the_selected_preview()
    {
        byte[] source = MakeGlb(""" "scene":1,"scenes":[{"nodes":[0]},{"nodes":[1]}], """,
            """ "nodes":[{"mesh":0,"children":[0]},{"mesh":0}], """);
        Assert.Equal(1, LocalGlbPreview.Read(source).TriangleCount);
        Assert.Equal(1, GlbMeshConverter.ParseGlb(source).TriangleCount);
    }

    [Theory]
    [InlineData(""" "matrix":[1,2], """)]
    [InlineData(""" "translation":[10,0], """)]
    [InlineData(""" "scale":null, """)]
    [InlineData(""" "rotation":[0,0,1e30,1e30], """)]
    [InlineData(""" "rotation":[0,0,0,0], """)]
    [InlineData(""" "translation":[0,"10",0], """)]
    [InlineData(""" "scale":[1,1e80,1], """)]
    [InlineData(""" "matrix":[1,0,0,1,0,1,0,0,0,0,1,0,0,0,0,1], """)]
    [InlineData(""" "matrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"translation":[1,0,0], """)]
    public void Selected_scene_rejects_malformed_transforms_instead_of_guessing_bounds(string transform)
    {
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0]}], """,
            $$""" "nodes":[{ {{transform}} "mesh":0}], """);
        byte[] unchanged = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData(""" "matrix":[2,0,0,0,0,1,0,0,0,0,1,0,10,0,0,1], """)]
    [InlineData(""" "translation":[10,0,0],"rotation":[0,0,0,1],"scale":[2,1,1], """)]
    public void Selected_scene_keeps_valid_matrix_and_trs_dimensions(string transform)
    {
        byte[] source = MakeGlb(""" "scene":0,"scenes":[{"nodes":[0]},{"nodes":[1]}], """,
            $$""" "nodes":[{ {{transform}} "mesh":0},{"mesh":0,"translation":null}], """);
        Assert.Equal(2f, LocalGlbPreview.ModelBoundsMetres(LocalGlbPreview.Read(source)).X);
        Assert.Equal(10f, GlbMeshConverter.ParseGlb(source).Positions.Min(v => v.X));
    }

    [Theory]
    [InlineData(""" "skin":0, """, "")]
    [InlineData(""" "weights":[1], """, "")]
    [InlineData(""" "extensions":{"EXT_mesh_gpu_instancing":{"attributes":{"TRANSLATION":0}}}, """, "")]
    [InlineData("", """ ,"targets":[{"POSITION":0}] """)]
    public void Selected_scene_does_not_present_unapplied_geometry_as_exact(string node, string primitive)
    {
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0]}], """,
            $$""" "nodes":[{ {{node}} "mesh":0}], """, primitive);
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
    }

    [Theory]
    [InlineData("""{"primitives":[{"attributes":{"POSITION":0},"indices":null}]}""")]
    [InlineData("""{"primitives":[{"attributes":{"POSITION":0},"indices":"1"}]}""")]
    [InlineData("""{"primitives":[{"attributes":{"POSITION":0},"indices":2147483648}]}""")]
    [InlineData("""{"primitives":[{"attributes":{"POSITION":0,"NORMAL":null}}]}""")]
    [InlineData("""{"primitives":[{"attributes":{"POSITION":0},"mode":null}]}""")]
    [InlineData("""{"primitives":[{"attributes":{"POSITION":0},"mode":7}]}""")]
    [InlineData("""{"primitives":null}""")]
    [InlineData("""{"primitives":[]}""")]
    [InlineData("""{}""")]
    public void Malformed_selected_primitive_cannot_guess_or_omit_geometry(string secondMesh)
    {
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0,1]}], """,
            """ "nodes":[{"mesh":0},{"mesh":1}], """, extraMesh: "," + secondMesh);
        byte[] unchanged = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
        Assert.Equal(unchanged, source);
    }

    [Fact]
    public void Omitted_fields_keep_valid_default_triangles_but_inactive_invalid_mesh_is_ignored()
    {
        byte[] source = MakeGlb(""" "scene":0,"scenes":[{"nodes":[0,1]},{"nodes":[2]}], """,
            """ "nodes":[{"mesh":0},{"mesh":1},{"mesh":2}], """,
            extraMesh: """,{"primitives":[{"attributes":{"POSITION":0}}]},{}""");
        Assert.Equal(2, LocalGlbPreview.Read(source).TriangleCount);
        Assert.Equal(2, GlbMeshConverter.ParseGlb(source).TriangleCount);
    }

    [Fact]
    public void Scene_less_explicit_null_index_preserves_legacy_sequential_geometry()
    {
        byte[] source = MakeGlb("", """ "nodes":[{"mesh":1}], """,
            extraMesh: """,{"primitives":[{"attributes":{"POSITION":0},"indices":null}]}""");
        Assert.Equal(1, LocalGlbPreview.Read(source).TriangleCount);
        Assert.Equal(1, GlbMeshConverter.ParseGlb(source).TriangleCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Selected_sparse_accessors_do_not_certify_the_unmodified_base_geometry(bool sparsePosition)
    {
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0}], """,
            sparsePosition: sparsePosition, sparseIndex: !sparsePosition);
        byte[] unchanged = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData(4, 2)]
    [InlineData(4, 4)]
    [InlineData(5, 2)]
    [InlineData(6, 2)]
    public void A_selected_incomplete_primitive_cannot_be_truncated_or_omitted(int mode, int indices)
    {
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0,1]}], """, """ "nodes":[{"mesh":0},{"mesh":1}], """,
            ",\"mode\":" + mode, extraMesh: """,{"primitives":[{"attributes":{"POSITION":0}}]}""", indexCount: indices);
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
    }

    [Fact]
    public void Converter_ignores_an_unselected_sparse_index_for_the_selected_plain_primitive()
    {
        byte[] source = MakeGlb(""" "scene":0,"scenes":[{"nodes":[1]},{"nodes":[0]}], """,
            """ "nodes":[{"mesh":0},{"mesh":1}], """,
            extraMesh: """,{"primitives":[{"attributes":{"POSITION":0}}]}""", sparseIndex: true);
        Assert.Equal(1, GlbMeshConverter.ParseGlb(source).TriangleCount);
    }

    [Theory]
    [InlineData(""", "byteOffset":"0" """, "")]
    [InlineData("", """, "byteOffset":null """)]
    [InlineData("", """, "byteStride":false """)]
    [InlineData("", """, "byteStride":0 """)]
    public void Selected_geometry_does_not_default_malformed_explicit_layout(string accessor, string view)
    {
        byte[] source = MakeGlb(""" "scenes":[{"nodes":[0]}], """, """ "nodes":[{"mesh":0}], """,
            positionLayout: accessor, positionView: view);
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "true")]
    [InlineData(true, "\"false\"")]
    [InlineData(false, "null")]
    public void Selected_geometry_refuses_invalid_accessor_normalization(bool position, string value)
    {
        string flag = ",\"normalized\":" + value;
        byte[] source = MakeGlb(""" "scene":0,"scenes":[{"nodes":[0]}], """, TwoNodes,
            positionLayout: position ? flag : "", indexLayout: position ? "" : flag);
        byte[] unchanged = source.ToArray();
        Assert.Throws<InvalidDataException>(() => LocalGlbPreview.Read(source));
        Assert.Throws<InvalidDataException>(() => GlbMeshConverter.ParseGlb(source));
        Assert.Equal(unchanged, source);
    }

    [Fact]
    public void Selected_geometry_accepts_explicit_false_accessor_normalization()
    {
        const string flag = ""","normalized":false""";
        byte[] source = MakeGlb(""" "scene":0,"scenes":[{"nodes":[0]}], """, TwoNodes,
            positionLayout: flag, indexLayout: flag);
        Assert.Equal(1, LocalGlbPreview.Read(source).TriangleCount);
        Assert.Equal(1, GlbMeshConverter.ParseGlb(source).TriangleCount);
    }

    private static byte[] MakeGlb(string scenes, string nodes, string primitive = "", string extraMesh = "",
        int indexCount = 3, bool sparsePosition = false, bool sparseIndex = false, string positionLayout = "", string positionView = "",
        string indexLayout = "")
    {
        const string sparse = ""","sparse":{"count":1,"indices":{"bufferView":2,"componentType":5123},"values":{"bufferView":3}}""";
        int binaryLength = sparseIndex || sparsePosition ? 60 : 44;
        string extraViews = binaryLength == 60
            ? """,{"buffer":0,"byteOffset":44,"byteLength":2},{"buffer":0,"byteOffset":48,"byteLength":12}"""
            : "";
        byte[] json = Encoding.UTF8.GetBytes($$"""
            {"asset":{"version":"2.0"},{{scenes}}{{nodes}}
            "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1{{primitive}}}]}{{extraMesh}}],
            "buffers":[{"byteLength":{{binaryLength}}}],"bufferViews":[{"buffer":0,"byteLength":36{{positionView}}},
            {"buffer":0,"byteOffset":36,"byteLength":{{indexCount * 2}}}{{extraViews}}],
            "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"{{positionLayout}}{{(sparsePosition ? sparse : "")}}},
            {"bufferView":1,"componentType":5123,"count":{{indexCount}},"type":"SCALAR"{{indexLayout}}{{(sparseIndex ? sparse : "")}}}]}
            """);
        int jsonLength = (json.Length + 3) & ~3;
        byte[] result = new byte[28 + jsonLength + binaryLength];
        void Word(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at), value);
        Word(0, GlbMeshConverter.GlbMagic);
        Word(4, 2);
        Word(8, (uint)result.Length);
        Word(12, (uint)jsonLength);
        Word(16, GlbMeshConverter.ChunkTypeJson);
        result.AsSpan(20, jsonLength).Fill(0x20);
        json.CopyTo(result.AsSpan(20));
        int bin = 20 + jsonLength;
        Word(bin, (uint)binaryLength);
        Word(bin + 4, GlbMeshConverter.ChunkTypeBin);
        int start = bin + 8;
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 12), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 28), 1f);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 38), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 40), 2);
        if (binaryLength == 60)
        {
            // Patch vertex (or index) 1. Its replacement position is (2, 0, 0);
            // for the scalar fixture the first unsigned short lowers index 1 to 0.
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start + 44), 1);
            BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(start + 48), 2f);
        }
        return result;
    }
}
