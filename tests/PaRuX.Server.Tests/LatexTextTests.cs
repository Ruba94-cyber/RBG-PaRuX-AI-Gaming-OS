using System.Linq;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LatexTextTests
{
    [Theory]
    [InlineData("E = mc^2", "E = mc²")]
    [InlineData("x_1+x_{n+1}", "x₁ + xₙ₊₁")]
    [InlineData("\\alpha \\le \\beta", "α ≤ β")]
    [InlineData("-x", "−x")]
    [InlineData("\\frac{1}{2}", "1/2")]
    [InlineData("\\frac{a+b}{2c}", "(a + b)/(2c)")]
    [InlineData("\\frac{1}{2}x", "(1/2)x")]
    [InlineData("\\sqrt{x+1}", "√(x + 1)")]
    [InlineData("\\sqrt[3]{8}", "∛8")]
    [InlineData("\\sum_{n=1}^{\\infty} n", "∑ₙ₌₁^∞ n")]
    [InlineData("\\int_0^1 x\\,dx", "∫₀¹ x dx")]
    [InlineData("e^{i\\pi}", "e^(iπ)")]
    [InlineData("\\sin x", "sin x")]
    [InlineData("90^\\circ", "90°")]
    [InlineData("x \\in \\mathbb{R}", "x ∈ ℝ")]
    [InlineData("\\left( a \\right)", "(a)")]
    [InlineData("\\text{if } x>0", "if x > 0")]
    [InlineData("\\begin{pmatrix} 1 & 2 \\\\ 3 & 4 \\end{pmatrix}", "(1, 2; 3, 4)")]
    public void Converts_the_common_subset(string latex, string expected)
    {
        Assert.True(LatexText.TryConvert(latex, display: false, out string text));
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Display_matrices_are_laid_out_beside_the_surrounding_text()
    {
        Assert.True(LatexText.TryConvert("A = \\begin{bmatrix} 1 & 20 \\\\ 3 & 4 \\end{bmatrix}", display: true, out string text));
        Assert.Equal("A = ⎡1  20⎤\n    ⎣3  4 ⎦", text);
    }

    [Theory]
    [InlineData("\\unknowncommand{x}")]
    [InlineData("\\frac{1}")]
    [InlineData("{x")]
    [InlineData("x}")]
    [InlineData("a & b")]
    [InlineData("x^1^2")]
    [InlineData("\\begin{tikzpicture}\\end{tikzpicture}")]
    public void Unsupported_input_is_refused_so_the_source_is_shown(string latex) =>
        Assert.False(LatexText.TryConvert(latex, display: true, out _));

    [Fact]
    public void Deep_nesting_is_refused_without_overflow() =>
        Assert.False(LatexText.TryConvert(string.Concat(Enumerable.Repeat("\\sqrt", 700)) + "x", display: false, out _));

    [Theory]
    [InlineData("$x^2$", "x^2")]
    [InlineData("$$a+b$$", "a+b")]
    [InlineData("\\(a_1\\)", "a_1")]
    [InlineData("\\[y\\]", "y")]
    public void Recognises_the_four_delimiters(string source, string latex)
    {
        Assert.True(MathSpan.TryRead(source, 0, out int end, out string body));
        Assert.Equal(source.Length, end);
        Assert.Equal(latex, body);
    }

    [Theory]
    [InlineData("$5 and $10")]
    [InlineData("$5-$10")]
    [InlineData("5$ or 10$")]
    [InlineData("US$5 or US$6")]
    [InlineData("$HOME and $PATH")]
    [InlineData("$HOME/$USER")]
    [InlineData("run $a `echo $b`")]
    [InlineData("\\$x$")]
    [InlineData("$ x $")]
    public void Prices_and_variables_are_not_math(string text)
    {
        for (int i = 0; i < text.Length; i++)
            Assert.False(text[i] == '$' && MathSpan.TryRead(text, i, out _, out _), $"math at {i} in {text}");
    }

    [Theory]
    [InlineData("\\[1\\]")]
    [InlineData("\\[1, 2\\]")]
    [InlineData("\\[3-5\\]")]
    [InlineData("\\(1\\)")]
    public void Numeric_references_are_not_math(string text)
    {
        Assert.False(MathSpan.TryRead(text, 0, out _, out _));
        Assert.Equal(MarkdownBlockKind.Paragraph, Assert.Single(MarkdownBlockSplitter.Split(text)).Kind);
    }

    [Fact]
    public void Display_blocks_are_recognised_and_code_fences_are_left_alone()
    {
        var blocks = MarkdownBlockSplitter.Split("text\n$$\na\n- b\n$$\n\n```sh\n$$\n```\n$$x$$ is inline");
        Assert.Equal(new[] { MarkdownBlockKind.Paragraph, MarkdownBlockKind.Math, MarkdownBlockKind.Code, MarkdownBlockKind.Paragraph },
            blocks.Select(b => b.Kind).ToArray());
        Assert.Equal("a\n- b", blocks[1].Latex);

        var open = MarkdownBlockSplitter.Split("\\[\nx +\n\nnext");
        Assert.False(open[0].Closed);
        Assert.Equal(MarkdownBlockKind.Paragraph, open[1].Kind);
    }

    [Fact]
    public void Incremental_split_matches_full_split_with_math()
    {
        const string sample = "intro\n$$x$$ and more\n\n- a\n$$\ny\n$$\n\\[z\\]\ntail\n\n$$\nunclosed\n\nend";
        var incremental = new MarkdownIncrementalSplitter();
        var assembled = Enumerable.Empty<string>().ToList();
        for (int length = 1; length <= sample.Length; length++)
        {
            string text = sample.Substring(0, length);
            var update = incremental.Apply(text);
            assembled = assembled.Take(update.KeptStableBlocks).Concat(update.Blocks.Select(Describe)).ToList();
            Assert.Equal(MarkdownBlockSplitter.Split(text).Select(Describe).ToList(), assembled);
        }

        static string Describe(MarkdownBlock b) => $"{b.Kind}@{b.StartOffset}:{b.Closed}:{string.Join("\n", b.Lines)}";
    }
}
