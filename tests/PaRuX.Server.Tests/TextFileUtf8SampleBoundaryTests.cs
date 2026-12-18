using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextFileUtf8SampleBoundaryTests
{
    private const int SniffSize = 65536;

    [Theory]
    [InlineData("é", 4)]
    [InlineData("€", 5)]
    [InlineData("🌿", 6)]
    [InlineData("🌿", 3)]
    public void A_full_or_cut_scalar_at_sample_boundary_preserves_utf8(string scalar, int tail)
    {
        string content = new string('a', SniffSize - tail) + scalar + "café";
        using var root = new TextFixture();
        File.WriteAllText(root.Path, content, new UTF8Encoding(false, true));
        Assert.True(new FileInfo(root.Path).Length > SniffSize);
        var extracted = new TextFileExtractor().Extract(root.Path,
            ExtractionLimits.Default with { SegmentCharacters = SniffSize + 8 }, default);
        Assert.Equal(DocumentTier.Text, extracted.Tier);
        Assert.Equal(content, Assert.Single(extracted.Segments).Text);
        Assert.Null(extracted.Note);
        Assert.False(extracted.Truncated);
    }

    [Fact]
    public void Invalid_visible_suffix_is_not_mistaken_for_a_partial_scalar()
    {
        byte[] raw = new byte[SniffSize + 2];
        Array.Fill(raw, (byte)'a');
        raw[SniffSize - 3] = 0xff;
        using var root = new TextFixture();
        File.WriteAllBytes(root.Path, raw);
        var extracted = new TextFileExtractor().Extract(root.Path,
            ExtractionLimits.Default with { SegmentCharacters = SniffSize + 8 }, default);
        Assert.Equal(DocumentTier.Text, extracted.Tier);
        Assert.Equal('ÿ', Assert.Single(extracted.Segments).Text[SniffSize - 3]);
        Assert.Contains("Windows-1252", extracted.Note);
    }

    [Fact]
    public void Incomplete_scalar_without_more_bytes_still_uses_legacy_fallback()
    {
        byte[] bytes = [(byte)'a', 0xe2, 0x82];
        Assert.Equal(1252, TextFileExtractor.Detect(bytes, false, out int bom)!.CodePage);
        Assert.Equal(0, bom);
        Assert.Equal(65001, TextFileExtractor.Detect(bytes, true, out _)!.CodePage);
        Assert.Null(TextFileExtractor.Detect([(byte)'a', 0, (byte)'b'], true, out _));
    }

    private sealed class TextFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-text-boundary-");
        public string Path => System.IO.Path.Combine(_root.FullName, "sample.txt");
        public void Dispose() => _root.Delete(recursive: true);
    }
}
