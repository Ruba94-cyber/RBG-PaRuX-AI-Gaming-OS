using System.Buffers.Binary;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InpaintSourceSnapshotTests
{
    [Fact]
    public void Equal_dimensions_and_size_do_not_authorize_different_pixels()
    {
        byte[] original = ImageHeader(1024, 768);
        var held = Assert.IsType<InpaintSourceSnapshot>(InpaintSourceSnapshot.Capture("source.png", 7, original));
        Assert.Equal((7L, 1024, 768), (held.Selection, held.Width, held.Height));
        Assert.True(InpaintSourceSnapshot.Matches(held, (byte[])original.Clone()));
        byte[] replacement = (byte[])original.Clone();
        replacement[^1] ^= 1;
        Assert.False(InpaintSourceSnapshot.Matches(held, replacement));
        Assert.False(InpaintSourceSnapshot.Matches(held, original[..^1]));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(8193, 10)]
    [InlineData(8192, 8192)]
    [InlineData(-1, 10)]
    public void Unusable_dimensions_are_refused_before_decode(int width, int height)
    {
        Assert.Null(InpaintSourceSnapshot.Capture("source.png", 1, ImageHeader(width, height)));
        Assert.Null(InpaintSourceSnapshot.Capture("source.png", 1, new byte[20]));
    }

    [Fact]
    public void Every_entry_uses_a_common_canvas_and_inpaint_dispatch_verifies_reviewed_bytes()
    {
        const string prefix = "src/PaRuX.App/Views/CreateWorkspaceView";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, prefix + ".cs"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string suffix) => File.ReadAllText(Path.Combine(root.FullName, prefix + suffix));
        var view = Read(".cs");
        int hash = view.IndexOf("InpaintSourceSnapshot.Matches(", StringComparison.Ordinal);
        int dispatch = view.IndexOf("continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit, type", StringComparison.Ordinal);
        Assert.True(hash >= 0 && hash < dispatch);
        Assert.Contains("await ChooseEditSourceAsync()", view);
        Assert.Contains("await UseHandedOffEditSourceAsync(filePath)", view);
        Assert.Contains("await UseHandedOffEditSourceAsync(path)", Read(".Result.cs"));
        string tabs = Read(".Tabs.cs").Replace("\r\n", "\n");
        Assert.Contains("if (_selectedMode == \"Edit\" && selected != \"Edit\")\n            {\n                ++_editVisit;\n                FinishInpaintStroke();", tabs);
        Assert.Contains("if (!Current()) return;", Read(".Inpaint.cs"));
    }

    private static byte[] ImageHeader(int width, int height)
    {
        byte[] bytes = Convert.FromHexString("89504E470D0A1A0A0000000D4948445200000000000000000000000000000000");
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }
}
