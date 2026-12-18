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
