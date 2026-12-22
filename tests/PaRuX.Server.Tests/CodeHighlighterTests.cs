using System;
using System.Linq;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodeHighlighterTests
{
    private static (string Text, CodeTokenKind Kind)[] Lex(string language, string code)
    {
        var highlighter = new CodeHighlighter(language);
        Assert.Equal(0, highlighter.Update(code));
        Assert.Equal(code, string.Concat(highlighter.Tokens.Select(t => code.Substring(t.Start, t.Length))));
        return highlighter.Tokens.Select(t => (code.Substring(t.Start, t.Length), t.Kind)).ToArray();
    }

    [Theory]
    [InlineData("csharp", "return x;", "return", CodeTokenKind.Keyword)]
    [InlineData("cs", "var s = @\"a\"\"b\";", "@\"a\"\"b\"", CodeTokenKind.String)]
    [InlineData("python", "def go(): pass", "go", CodeTokenKind.Function)]
    [InlineData("py", "x = 1  # note", "# note", CodeTokenKind.Comment)]
    [InlineData("js", "const s = `a ${b}`;", "`a ${b}`", CodeTokenKind.String)]
    [InlineData("ts", "let n: number", "number", CodeTokenKind.Type)]
    [InlineData("json", "{\"a\": 1}", "\"a\"", CodeTokenKind.Property)]
    [InlineData("html", "<a href=\"x\">t</a>", "href", CodeTokenKind.Property)]
    [InlineData("xml", "<!-- c --><r/>", "<!-- c -->", CodeTokenKind.Comment)]
    [InlineData("css", "a { color: #fff; }", "color", CodeTokenKind.Property)]
    [InlineData("sql", "SELECT 'it''s'", "'it''s'", CodeTokenKind.String)]
    [InlineData("bash", "echo ${#x} # c", "${#x}", CodeTokenKind.Variable)]
    [InlineData("powershell", "Get-Item $env:TEMP", "Get-Item", CodeTokenKind.Function)]
    [InlineData("java", "@Override public", "@Override", CodeTokenKind.Meta)]
    [InlineData("cpp", "#include <vector>", "#include <vector>", CodeTokenKind.Meta)]
    [InlineData("go", "func main()", "func", CodeTokenKind.Keyword)]
    [InlineData("rust", "let c = 'x';", "'x'", CodeTokenKind.String)]
    [InlineData("yaml", "name: don't", "name", CodeTokenKind.Property)]
    [InlineData("diff", "+added", "+added", CodeTokenKind.Inserted)]
    public void Common_languages_classify_tokens(string language, string code, string token, CodeTokenKind kind) =>
        Assert.Contains((token, kind), Lex(language, code));

    [Fact]
    public void Multiline_comments_and_strings_carry_across_lines()
    {
        Assert.Contains(("still\n", CodeTokenKind.Comment), Lex("c", "/* open\nstill\nclosed */ int"));
        Assert.Contains(("if x:\n", CodeTokenKind.String), Lex("python", "s = \"\"\"\nif x:\n\"\"\""));
    }

    [Fact]
    public void Unknown_language_and_oversized_blocks_stay_plain()
    {
        Assert.Equal(-1, new CodeHighlighter("brainfuck").Update("+++"));
        Assert.Equal(-1, new CodeHighlighter("").Update("x"));
        Assert.Equal(-1, new CodeHighlighter("cs").Update(new string('a', CodeHighlighter.MaxChars + 1)));
        var dense = new CodeHighlighter("cs");
        Assert.Equal(-1, dense.Update(string.Concat(Enumerable.Repeat("a=1;", CodeHighlighter.MaxTokens))));
        Assert.Empty(dense.Tokens);
    }

    [Fact]
    public void Streaming_matches_a_full_lex_and_stays_linear()
    {
        var source = new StringBuilder();
        for (int i = 0; i < 200; i++)
            source.Append("/* c\n still */ var s").Append(i).Append(" = \"v\";\r\n");
        string code = source.ToString();

        var streamed = new CodeHighlighter("cs");
        var previous = Array.Empty<CodeToken>();
        for (int length = 3; ; length += 3)
        {
            if (length > code.Length) length = code.Length;
            int kept = streamed.Update(code.Substring(0, length));
            Assert.True(kept >= 0 && kept <= previous.Length);
            Assert.True(previous.Take(kept).SequenceEqual(streamed.Tokens.Take(kept)));
            previous = streamed.Tokens.ToArray();
            if (length == code.Length) break;
        }

        var full = new CodeHighlighter("cs");
        full.Update(code);
        Assert.Equal(full.Tokens, streamed.Tokens);
        Assert.True(streamed.TotalCharsLexed < code.Length * 12L, $"lexed {streamed.TotalCharsLexed} for {code.Length}");
    }

    [Fact]
    public void Palette_has_readable_contrast_on_both_code_surfaces()
    {
        // PaRuXSurfaceCodeBrush in Styles/Theme.xaml.
        foreach (CodeTokenKind kind in Enum.GetValues<CodeTokenKind>().Where(k => k != CodeTokenKind.Plain))
        {
            Assert.True(Contrast(CodePalette.Rgb(kind, dark: false)!.Value, 0xEDF0F3) >= 4.5, $"light {kind}");
            Assert.True(Contrast(CodePalette.Rgb(kind, dark: true)!.Value, 0x0B1015) >= 4.5, $"dark {kind}");
        }
    }

    private static double Contrast(int a, int b)
    {
        static double Channel(int v)
        {
            double c = v / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double Luminance(int rgb) =>
            0.2126 * Channel(rgb >> 16) + 0.7152 * Channel((rgb >> 8) & 255) + 0.0722 * Channel(rgb & 255);
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
