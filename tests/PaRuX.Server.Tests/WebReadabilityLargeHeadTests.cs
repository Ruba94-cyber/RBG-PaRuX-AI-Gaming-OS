using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WebReadabilityLargeHeadTests
{
    private const string Article =
        "<article><p>Consumer printers shown this year add automatic tool changing, faster motion systems and enclosed " +
        "chambers, and several vendors, including two newcomers, announced shipping dates for spring.</p></article>";

    [Fact]
    public void A_huge_inline_script_in_the_head_does_not_push_the_article_past_the_limit()
    {
        string noise = "<script>var a=\"</p>\";" + new string('x', WebReadability.MaxInputChars) + "</script>"
            + "<style>" + new string('y', 50_000) + "</style><!--" + new string('z', 50_000) + "-->";
        string html = "<!DOCTYPE html><html><head><title>Printers</title>" + noise + "</head><body>" + Article + "</body></html>";

        ReadableArticle result = WebReadability.Extract(html);

        Assert.Equal("Printers", result.Title);
        Assert.Contains("automatic tool changing", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("DOCTYPE", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("xxxx", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_article_wrapped_in_a_widget_named_block_is_still_read()
    {
        string html = "<html><head><title>T</title></head><body><a>Skip to main content</a>"
            + "<div class=\"widget-area-group flex\"><div class=\"widget-area\">" + Article + "</div></div></body></html>";

        Assert.Contains("automatic tool changing", WebReadability.Extract(html).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_promotion_outside_the_article_does_not_replace_a_short_story()
    {
        string promo = "<div><p>Go beyond the headlines with our premium plan, deep analysis, tools and more, today.</p></div>";
        string html = "<html><head><title>T</title></head><body>" + promo
            + "<article><div class=\"widget-area\"><p>This year printers, lasers and tools, all fit in.</p></div></article></body></html>";

        ReadableArticle result = WebReadability.Extract(html);

        Assert.Equal("T", result.Title);
        Assert.Contains("printers, lasers", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><head><script>never closed")]
    [InlineData("<!DOCTYPE html><html><head></head><body></body></html>")]
    public void A_page_with_nothing_readable_gives_no_text_instead_of_markup(string html)
    {
        Assert.Equal(string.Empty, WebReadability.Extract(html).Text);
    }
}
