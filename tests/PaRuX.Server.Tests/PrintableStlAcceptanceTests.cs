using System.Buffers.Binary;
using System.Numerics;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStlAcceptanceTests
{
    [Fact]
    public void Closed_outward_tetrahedron_is_admitted()
    {
        Assert.Null(PrintableStlAcceptance.CheckClosedSolid(Tetrahedron()));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("zero-size")]
    [InlineData("open")]
    [InlineData("non-finite")]
    [InlineData("same-edge-direction")]
    [InlineData("coplanar")]
    [InlineData("duplicate")]
    [InlineData("wrapped-count")]
    [InlineData("truncated")]
    public void Invalid_emitted_surface_cannot_pass_native_acceptance(string problem)
    {
        byte[] bytes = Tetrahedron();
        switch (problem)
        {
            case "empty": bytes = bytes[..84]; BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), 0); break;
            case "zero-size": bytes = []; break;
            case "open":
                Array.Copy(bytes, 134, bytes, 184, 50); // A front face replaces the far face; three edges remain open.
                for (int i = 0; i < 3; i++)
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(196 + 12 * i + 8), 0.5f);
                break;
            case "non-finite": BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(96), float.NaN); break;
            case "same-edge-direction":
                byte[] vertex = bytes[96..108];
                Array.Copy(bytes, 108, bytes, 96, 12);
                Array.Copy(vertex, 0, bytes, 108, 12);
                break;
            case "coplanar":
                for (int face = 0; face < 4; face++)
                    for (int vertexIndex = 0; vertexIndex < 3; vertexIndex++)
                        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(104 + 50 * face + 12 * vertexIndex), 0);
                break;
            case "duplicate": Array.Copy(bytes, 84, bytes, 234, 50); break;
            case "wrapped-count": BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), 0x80000004); break;
            case "truncated": bytes = bytes[..^1]; break;
        }
        Assert.NotNull(PrintableStlAcceptance.CheckClosedSolid(bytes));
    }

    [Fact]
    public void Native_probe_retains_only_the_validated_sample_without_overwriting_evidence()
    {
        const string relative = "tests/PaRuX.UITests/Tests/RealPrintableModelUiTests.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string probe = File.ReadAllText(Path.Combine(root.FullName, relative));
        int admission = probe.IndexOf("Assert.InRange(length, 84L, PrintableStlAcceptance.MaximumBytes);", StringComparison.Ordinal);
        int read = probe.IndexOf("stream.ReadExactly(bytes);", StringComparison.Ordinal);
        int validate = probe.IndexOf("PrintableStlAcceptance.CheckClosedSolid(bytes);", StringComparison.Ordinal);
        int createNew = probe.IndexOf("FileMode.CreateNew,", StringComparison.Ordinal);
        int retain = probe.IndexOf("evidence.Write(bytes);", StringComparison.Ordinal);
        Assert.True(admission >= 0 && read > admission && validate > read && createNew > validate && retain > createNew);
        Assert.DoesNotContain("File.Copy(stl,", probe);
        Assert.DoesNotContain("File.WriteAllBytes", probe);
    }

    [Fact]
    public void Native_reference_probe_requires_the_exact_chat_result_before_retaining_a_separate_revision()
    {
        const string relative = "tests/PaRuX.UITests/Tests/RealPrintableModelUiTests.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Normal_chat_refits_the_exact_reference_cable_clip_without_overwriting_it", source);
        Assert.Contains("Normal_chat_bores_the_exact_reference_phone_stand_without_overwriting_it", source);
        int start = source.IndexOf("private static void CheckReferenceFollowUp", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string native = source[start..];
        Assert.Contains("using var product = new RealCodingProduct", native);
        Assert.Contains("Assert.Empty(CurrentFiles())", native);
        Assert.Contains("""STL file: " + path""", native);
        Assert.Contains("""File STL: " + path""", native);
        int reviewed = native.IndexOf("CheckReferenceRevision(originalBytes, revisedBytes, cableClip)", StringComparison.Ordinal);
        int unchanged = native.IndexOf("Assert.Equal(originalBytes, ReadExact(original))", StringComparison.Ordinal);
        int retained = native.IndexOf("""Retain("original.stl", originalBytes)""", StringComparison.Ordinal);
        Assert.True(unchanged >= 0 && reviewed > unchanged && retained > reviewed);
        Assert.Contains("""Retain("revision.stl", revisedBytes)""", native);
        Assert.Contains("FileMode.CreateNew,", native);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Real_reference_recipe_outputs_pass_the_native_probe_comparator(bool cableClip)
    {
        (byte[] before, byte[] after) = await ReferenceRevision(cableClip);
        Assert.Null(PrintableStlAcceptance.CheckReferenceRevision(before, after, cableClip));
    }

    [Theory]
    [InlineData("unrelated-solid")]
    [InlineData("translated-from-bed")]
    [InlineData("unchanged")]
    [InlineData("wrong-hole-location")]
    [InlineData("wrong-hole-diameter")]
    [InlineData("truncated")]
    public async Task Closed_solid_alone_does_not_certify_the_requested_reference_revision(string scenario)
    {
        (byte[] before, byte[] after) = await ReferenceRevision(false,
            scenario switch
            {
                "wrong-hole-location" => "Add a 5 mm through hole at X=12 Y=-25 mm",
                "wrong-hole-diameter" => "Add a 6 mm through hole at X=0 Y=-25 mm",
                _ => null
            });
        if (scenario == "unrelated-solid") after = Tetrahedron();
        if (scenario == "translated-from-bed")
            for (int face = 0; face < (after.Length - 84) / 50; face++)
                for (int vertex = 0; vertex < 3; vertex++)
                {
                    Span<byte> z = after.AsSpan(104 + face * 50 + vertex * 12, 4);
                    BinaryPrimitives.WriteSingleLittleEndian(z, BinaryPrimitives.ReadSingleLittleEndian(z) + 1);
                }
        if (scenario == "unchanged") after = before;
        if (scenario == "truncated") after = after[..^1];
        Assert.Equal(scenario == "truncated", PrintableStlAcceptance.CheckClosedSolid(after) is not null);
        Assert.NotNull(PrintableStlAcceptance.CheckReferenceRevision(before, after, cableClip: false));
    }

    private static async Task<(byte[] Before, byte[] After)> ReferenceRevision(bool cableClip, string? instruction = null)
    {
        var service = new PrintableDesignService((_, _) =>
            throw new InvalidOperationException("The exact local reference and revision must not call a model."));
        var reference = await service.DesignAsync(cableClip ? "Create a cable clip for a 5 mm cable" :
            "Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", default);
        Assert.Equal("reference_template", reference.GenerationKind);
        byte[] before = Convert.FromBase64String(reference.StlBase64);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(before));
        var revision = await service.ReviseBoundAsync(instruction ?? (cableClip ? "Fit this clip to a 8 mm cable" :
            "Add a 5 mm through hole at X=0 Y=-25 mm"), reference.RecipeJson!, digest, default);
        Assert.True(string.IsNullOrEmpty(revision.ErrorCode), revision.Error);
        return (before, Convert.FromBase64String(revision.StlBase64));
    }

    private static byte[] Tetrahedron()
    {
        Vector3 o = Vector3.Zero, x = Vector3.UnitX, y = Vector3.UnitY, z = Vector3.UnitZ;
        Vector3[] points = [o, y, x, o, x, z, o, z, y, x, y, z];
        byte[] bytes = new byte[284];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), 4);
        for (int i = 0; i < points.Length; i++)
        {
            int offset = 96 + 50 * (i / 3) + 12 * (i % 3);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset), points[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 4), points[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 8), points[i].Z);
        }
        return bytes;
    }
}
