using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MarkdownFenceCitationTests
{
    [Theory]
    [InlineData('`', ".md", "\n")]
    [InlineData('~', ".markdown", "\r\n")]
    [InlineData('`', ".mdx", "\r")]
    [InlineData('~', ".mkd", "\n")]
    public void Short_fence_never_reclassifies_example_headings_or_following_citations(char mark, string extension, string newline)
    {
        string fence = new(mark, 4);
        string shortFence = new(mark, 3);
        string longerFence = new(mark, 5);
        var document = Read(extension, string.Join(newline,
            "# Notebook", "ordinary notebook paragraph", fence + "text",
            "OUTLINE-101", shortFence, "# Not a document heading", "OUTLINE-202",
            "    " + longerFence, "OUTLINE-303", longerFence + " suffix", "OUTLINE-404",
            "   " + longerFence + "\t ", "OUTLINE-505", "## Conclusion", "OUTLINE-606"));
        Assert.Equal("Notebook", Heading(document, "ordinary notebook paragraph"));
        foreach (string marker in new[] { "OUTLINE-101", "OUTLINE-202", "OUTLINE-303", "OUTLINE-404", "# Not a document heading" })
            Assert.Equal("Notebook > code (text)", Heading(document, marker));
        Assert.Equal("Notebook", Heading(document, "OUTLINE-505"));
        Assert.Equal("Notebook > Conclusion", Heading(document, "OUTLINE-606"));
    }

    [Fact]
    public void Continuation_fragments_do_not_masquerade_as_fences_or_headings()
    {
        string longPrefix = new('x', 256);
        var document = Read(".md", "# Notebook\n" + longPrefix + "# Fragment title\n"
            + "still the original section\n````text\n"
            + longPrefix + "````\n# Fragment example heading\nEXAMPLE-39\n````\nACTUAL-24");
        Assert.Equal("Notebook", Heading(document, "# Fragment title"));
        Assert.Equal("Notebook", Heading(document, "still the original section"));
        Assert.Equal("Notebook > code (text)", Heading(document, "# Fragment example heading"));
        Assert.Equal("Notebook > code (text)", Heading(document, "EXAMPLE-39"));
        Assert.Equal("Notebook", Heading(document, "ACTUAL-24"));
    }

    [Fact]
    public void Incomplete_closing_fragment_with_later_text_cannot_end_a_fence()
    {
        var document = Read(".md", "# Notebook\n```text\n```" + new string(' ', 253)
            + "not a closing delimiter\n# Example heading\nEXAMPLE-48\n```\nACTUAL-25");
        Assert.Equal("Notebook > code (text)", Heading(document, "EXAMPLE-48"));
        Assert.Equal("Notebook", Heading(document, "ACTUAL-25"));
    }

    [Fact]
    public void Nearby_front_matter_and_ordinary_three_character_fences_keep_their_sections()
    {
        var document = Read(".md", "---\ntitle: Notebook\n---\n# Intro\nSome prose\n```text\nnotes\n```\nBack to intro");
        Assert.Equal("front matter", Heading(document, "title: Notebook"));
        Assert.Equal("Intro", Heading(document, "Some prose"));
        Assert.Equal("Intro > code (text)", Heading(document, "notes"));
        Assert.Equal("Intro", Heading(document, "Back to intro"));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Unclosed_front_matter_probe_replays_real_headings_and_code_fences(string newline)
    {
        var document = Read(".md", string.Join(newline, "---", "# Notebook", "PROSE-71",
            "```markdown", "## Example only", "CODE-71", "```", "PROSE-72", "## Appendix", "PROSE-73"));
        Assert.Equal("Notebook", Heading(document, "PROSE-71"));
        Assert.Equal("Notebook > code (markdown)", Heading(document, "CODE-71"));
        Assert.Equal("Notebook", Heading(document, "PROSE-72"));
        Assert.Equal("Notebook > Appendix", Heading(document, "PROSE-73"));
    }

    [Fact]
    public void Bounded_front_matter_probe_replays_the_prefix_and_then_keeps_reading()
    {
        var document = Read(".md", "---\n# Notebook\n" + new string('x', 256) + "# Fragment heading\n"
            + string.Concat(Enumerable.Repeat("\n", 500)) + "PROSE-81\n## Appendix\nPROSE-82");
        Assert.Equal("Notebook", Heading(document, "# Fragment heading"));
        Assert.Equal("Notebook", Heading(document, "PROSE-81"));
        Assert.Equal("Notebook > Appendix", Heading(document, "PROSE-82"));
    }

    [Fact]
    public void Oversized_tilde_info_keeps_later_example_headings_inside_code_until_the_real_close()
    {
        string info = new('x', 1536);
        var document = Read(".md", "# Notebook\n~~~" + info
            + "\n# Example only\nCODE-31\n~~~\nPROSE-31\n## Next\nNEXT-31");
        Assert.Equal("Notebook > code", Heading(document, "# Example only"));
        Assert.Equal("Notebook > code", Heading(document, "CODE-31"));
        Assert.Equal("Notebook", Heading(document, "PROSE-31"));
        Assert.Equal("Notebook > Next", Heading(document, "NEXT-31"));
    }

    [Theory]
    [InlineData(256)]
    [InlineData(600)]
    public void Opening_marker_width_stays_exact_across_the_fragment_cap(int width)
    {
        string opening = new('`', width);
        string shortClose = new('`', width - 1);
        string realClose = new('`', width + 1);
        var document = Read(".md", "# Notebook\r\n" + opening
            + "\r\nCODE-32\r\n" + shortClose + "\r\n# Example only\r\nCODE-33\r\n"
            + realClose + new string(' ', 300) + "\r\nPROSE-32");
        Assert.Equal("Notebook > code", Heading(document, "CODE-32"));
        Assert.Equal("Notebook > code", Heading(document, "CODE-33"));
        Assert.Equal("Notebook", Heading(document, "PROSE-32"));
    }

    [Fact]
    public void Backtick_in_late_oversized_info_invalidates_the_opener_without_inventing_a_section()
    {
        var document = Read(".md", "# Notebook\n```" + new string('x', 600)
            + "`not valid info\n## Real heading\nPROSE-33\n```text\nCODE-34\n```\nPROSE-34");
        Assert.Equal("Notebook", Heading(document, "`not valid info"));
        Assert.Equal("Notebook > Real heading", Heading(document, "PROSE-33"));
        Assert.Equal("Notebook > Real heading > code (text)", Heading(document, "CODE-34"));
        Assert.Equal("Notebook > Real heading", Heading(document, "PROSE-34"));
    }

    [Theory]
    [InlineData("# C#", "C#")]
    [InlineData("  ## Issue #42#", "Parent > Issue #42#")]
    [InlineData("  ## C#   ###", "Parent > C#")]
    [InlineData("  ##\tC#\t###\t", "Parent > C#")]
    [InlineData("## C \\#", "Parent > C \\#")]
    [InlineData("##No space", "Parent")]
    [InlineData("##\u00a0No horizontal separator", "Parent")]
    [InlineData("    ## Not a document heading", "Parent")]
    [InlineData("### ###", "Parent")]
    public void Atx_headings_keep_attached_hashes_but_ignore_valid_closing_runs(string physical, string expected)
    {
        var document = Read(".md", "# Parent\n" + physical + "\nEXACT-MARKER-129");
        Assert.Equal(expected, Heading(document, "EXACT-MARKER-129"));
    }

    [Fact]
    public void Actual_file_extraction_keeps_the_same_heading_for_a_nested_markdown_example()
    {
        string folder = Directory.CreateTempSubdirectory("parux-markdown-fence-").FullName;
        try
        {
            string path = Path.Combine(folder, "notebook.md");
            string original = "# Notebook\n````markdown\n```\n# Example\nEXAMPLE-11\n````\nPROSE-11";
            File.WriteAllText(path, original);
            var document = new MarkdownExtractor().Extract(path, ExtractionLimits.Default, default);
            Assert.Equal("Notebook > code (markdown)", Heading(document, "EXAMPLE-11"));
            Assert.Equal("Notebook", Heading(document, "PROSE-11"));
            Assert.Equal(original, File.ReadAllText(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Existing_line_reader_preserves_neutral_fragments_and_mixed_line_endings()
    {
        string longPrefix = new('x', 256);
        using var input = new StringReader(longPrefix + "tail\r\n\rsolo\nlast");
        var lines = new LineReader(input, 256);
        Assert.Equal(longPrefix, lines.ReadLine());
        Assert.Equal("tail", lines.ReadLine());
        Assert.Empty(lines.ReadLine()!);
        Assert.Equal("solo", lines.ReadLine());
        Assert.Equal("last", lines.ReadLine());
        Assert.Null(lines.ReadLine());
    }

    [Fact]
    public void Cancellation_and_character_limits_are_still_enforced()
    {
        var extractor = new MarkdownExtractor();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("# Intro\n" + new string('x', 1024)));
        var limited = new ExtractionSink(new ExtractionLimits(MaxCharacters: 40, SegmentCharacters: 256), default);
        extractor.Read(stream, "fixture.md", limited);
        Assert.True(limited.Build("fixture.md", extractor.Name).Truncated);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var sink = new ExtractionSink(new ExtractionLimits(), cancelled.Token);
        Assert.Throws<OperationCanceledException>(() => extractor.Read(stream, "fixture.md", sink));
    }

    private static ExtractedDocument Read(string extension, string body)
    {
        var extractor = new MarkdownExtractor();
        Assert.True(extractor.CanHandle("fixture" + extension));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var sink = new ExtractionSink(new ExtractionLimits(SegmentCharacters: 256), default);
        extractor.Read(stream, "fixture" + extension, sink);
        return sink.Build("fixture" + extension, extractor.Name);
    }

    private static string? Heading(ExtractedDocument document, string exactText) =>
        Assert.Single(document.Segments, segment => segment.Text.Contains(exactText, StringComparison.Ordinal)).Position.Heading;
}
