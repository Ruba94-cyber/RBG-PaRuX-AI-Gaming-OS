using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmailMultipartBoundaryTests
{
    [Fact]
    public void Only_exact_boundary_lines_split_visible_mail()
    {
        string text = Read("preamble\r\n--part-preface\r\nignored Preamble Sentinel\r\n"
            + "--part \t\r\nContent-Type: text/plain\r\n\r\nfirst line\r\n"
            + "--part-literal\r\nretained continuation\r\n"
            + "--part\r\nContent-Type: text/plain\r\n\r\nsecond section\r\n"
            + "--part-- \t\r\nContent-Type: text/plain\r\n\r\nignored Epilogue Sentinel");
        Assert.Contains("first line\n--part-literal\nretained continuation", text);
        Assert.Contains("second section", text);
        Assert.DoesNotContain("Preamble Sentinel", text);
        Assert.DoesNotContain("Epilogue Sentinel", text);
    }

    [Fact]
    public void Closing_boundary_with_legal_padding_does_not_index_epilogue()
    {
        string text = Read("--part\r\nContent-Type: text/plain\r\n\r\nvisible content\r\n"
            + "--part-- \t\r\nContent-Type: text/plain\r\n\r\nnon-message epilogue");
        Assert.Contains("visible content", text);
        Assert.DoesNotContain("non-message epilogue", text);
    }

    [Fact]
    public void Closing_boundary_at_eof_is_not_message_text()
    {
        string text = Read("--part\nContent-Type: text/plain\n\nvisible content\n--part--");
        Assert.Contains("visible content", text);
        Assert.DoesNotContain("--part--", text);
    }

    [Fact]
    public void Truncated_message_keeps_known_last_part()
    {
        Assert.Contains("visible tail", Read("--part\r\nContent-Type: text/plain\r\n\r\nvisible tail"));
    }

    [Fact]
    public void Mixed_plain_introduction_does_not_hide_distinct_html_or_capture_following_plain_under_its_heading()
    {
        var document = ReadDocument("--part\r\nContent-Type: text/plain\r\n\r\nintro sentinel\r\n"
            + "--part\r\nContent-Type: text/html; charset=UTF-8\r\n\r\n<h1>Logistics</h1><p>Delivery date: 23 June</p><script>hidden sentinel</script>\r\n"
            + "--part\r\nContent-Type: text/plain\r\n\r\ntrailing sentinel\r\n--part--");
        string text = document.FullText;
        int introduction = text.IndexOf("intro sentinel", StringComparison.Ordinal);
        int delivery = text.IndexOf("Delivery date: 23 June", StringComparison.Ordinal);
        int trailing = text.IndexOf("trailing sentinel", StringComparison.Ordinal);
        Assert.True(introduction >= 0 && delivery > introduction && trailing > delivery);
        Assert.DoesNotContain("hidden sentinel", text);
        Assert.Equal("body > Logistics", Assert.Single(document.Segments.Where(s => s.Text.Contains("Delivery date: 23 June"))).Position.Heading);
        Assert.Equal("body", Assert.Single(document.Segments.Where(s => s.Text.Contains("trailing sentinel"))).Position.Heading);
    }

    [Fact]
    public void Alternative_remains_plain_preferred_without_hiding_html_outside_its_group()
    {
        string text = Read("--part\r\nContent-Type: multipart/alternative; boundary=alt\r\n\r\n"
            + "--alt\r\nContent-Type: text/html\r\n\r\n<p>Duplicate alternative</p>\r\n"
            + "--alt\r\nContent-Type: text/plain\r\n\r\nPrimary alternative\r\n--alt--\r\n"
            + "--part\r\nContent-Type: text/html\r\n\r\n<p>Independent HTML</p>\r\n--part--");
        Assert.Contains("Primary alternative", text);
        Assert.Contains("Independent HTML", text);
        Assert.DoesNotContain("Duplicate alternative", text);
    }

    [Fact]
    public void Forwarded_headers_and_empty_plain_alternative_do_not_hide_html_body()
    {
        string text = Read("--part\r\nContent-Type: message/rfc822\r\n\r\nFrom: sender\r\nSubject: Forwarded label\r\n"
            + "Content-Type: multipart/alternative; boundary=inner\r\n\r\n"
            + "--inner\r\nContent-Type: text/plain\r\n\r\n  \r\n"
            + "--inner\r\nContent-Type: text/html\r\n\r\n<p>Forwarded actual details</p>\r\n--inner--\r\n--part--");
        Assert.Contains("Forwarded label", text);
        Assert.Contains("Forwarded actual details", text);
    }

    private static string Read(string body) => ReadDocument(body).FullText;

    private static ExtractedDocument ReadDocument(string body)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "From: fixture\r\nContent-Type: multipart/mixed; boundary=part\r\n\r\n" + body));
        var extractor = new EmailExtractor();
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        extractor.Read(stream, "fixture.eml", sink);
        return sink.Build("fixture.eml", extractor.Name);
    }
}
