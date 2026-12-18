using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagChunkUnicodeTests
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [Theory]
    [InlineData(899, 0, 899, 750)] // The first window would end with a lone high surrogate.
    [InlineData(749, 1, 900, 751)] // The next window would start with a lone low surrogate.
    public void Supplementary_scalars_survive_overlapping_chunk_boundaries(
        int pairStart, int splitWindow, int firstEnd, int secondStart)
    {
        const string scalar = "\U0001F642";
        string text = new string('a', pairStart) + scalar + new string('b', 1_100 - pairStart - scalar.Length);
        List<string> chunks = RagStore.Chunk(text);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(text[..firstEnd], chunks[0]);
        Assert.Equal(text[secondStart..], chunks[1]);
        Assert.Contains(scalar, chunks[1 - splitWindow]);
        Assert.All(chunks, chunk => Assert.Equal(chunk, StrictUtf8.GetString(StrictUtf8.GetBytes(chunk))));
    }

    [Fact]
    public void Scalar_spanning_the_first_cut_is_retained_even_when_it_ends_the_document()
    {
        const string scalar = "\U00010400";
        string text = new string('a', 899) + scalar;
        List<string> chunks = RagStore.Chunk(text);

        Assert.Equal(new[] { text[..899], text[750..] }, chunks);
        Assert.EndsWith(scalar, chunks[1]);
    }

    [Fact]
    public void Ordinary_windows_and_blank_text_are_unchanged()
    {
        string text = new string('a', 750) + new string('b', 750) + new string('c', 151);
        Assert.Equal(new[] { text[..900], text[750..1650], text[1500..] }, RagStore.Chunk(text));
        Assert.Empty(RagStore.Chunk(" \t\r\n"));
    }
}
