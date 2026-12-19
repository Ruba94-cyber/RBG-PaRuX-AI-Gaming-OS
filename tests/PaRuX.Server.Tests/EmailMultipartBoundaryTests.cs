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

    private static string Read(string body)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "From: fixture\r\nContent-Type: multipart/mixed; boundary=part\r\n\r\n" + body));
        var extractor = new EmailExtractor();
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        extractor.Read(stream, "fixture.eml", sink);
        return sink.Build("fixture.eml", extractor.Name).FullText;
    }
}
