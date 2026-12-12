using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePerformanceEventFramingTests
{
    private const string Alias = "parux-performance-test";
    private const string Stop = "qwen3-4b-q4km-b10549-stop.sse";
    private const string Length = "qwen3.5-4b-q4km-b10549-length.sse";

    [Theory]
    [InlineData(Stop, 49, "stop")]
    [InlineData(Length, 96, "length")]
    public void Established_captures_support_explicit_message_and_reset(string file, int tokenCount, string reason)
    {
        string captured = Capture(file);
        foreach (string prefix in new[] { "", "event: message\n", "event: ignored\nevent\n",
            "event: ignored\n\n" })
        {
            var result = Parse(prefix + captured);
            Assert.Equal(tokenCount, result.GeneratedTokens);
            Assert.Equal(reason, result.FinishReason);
        }
    }

    [Theory]
    [InlineData("event: accounting\n")]
    [InlineData("event: error\nevent: accounting\n")]
    public void Custom_telemetry_cannot_supply_required_timing(string eventType)
    {
        string captured = Capture(Stop).Replace("data: {\"choices\":[],", eventType + "data: {\"choices\":[],");
        var ex = Assert.Throws<InvalidDataException>(() => Parse(captured));
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(ex));
    }

    [Theory]
    [InlineData("event: health\ndata: [DONE]\n")]
    [InlineData("data: [DONE]\nevent: health\n")]
    [InlineData("data: [DONE]\nevent: health\n\n")]
    public void Custom_end_marker_cannot_certify_completion(string end)
    {
        string captured = Capture(Stop).Replace("data: [DONE]", end.TrimEnd('\n'));
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Theory]
    [InlineData("event: error\ndata: private response\n\n")]
    [InlineData("data: private response\nevent: error\n\n")]
    [InlineData("event: error\ndata\n\n")]
    [InlineData("data: {\"error\":{\"message\":\"private response\"}}\n\n")]
    [InlineData("data: {\"error\":false}\n\n")]
    public void Dispatched_failure_invalidates_otherwise_complete_capture_without_echo(string error)
    {
        string captured = error + Capture(Stop);
        var ex = Assert.Throws<InvalidDataException>(() => Parse(captured));
        Assert.Equal("stream_provider_error", PerformanceStreamException.CodeOf(ex));
        Assert.DoesNotContain("private response", ex.Message);
    }

    [Fact]
    public void Explicit_failure_after_terminal_usage_is_not_a_completed_sample()
    {
        string captured = Capture(Stop).Replace("data: [DONE]", "data: {\"error\":true}\n\ndata: [DONE]");
        Assert.Equal("stream_provider_error", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Explicit_null_error_and_nonmessage_payload_do_not_discard_real_evidence()
    {
        string captured = "event: health\ndata: not JSON\n\ndata: {\"error\":null}\n\n"
            + Capture(Stop).Replace("data: [DONE]", "event: health\ndata: [DONE]\n\ndata: [DONE]");
        Assert.Equal(49, Parse(captured).GeneratedTokens);
    }

    [Fact]
    public void Physically_unterminated_compatible_marker_is_not_an_end()
    {
        var parser = new CandidatePerformanceStreamParser(Alias);
        int elapsed = 0;
        foreach (string line in Capture(Stop).TrimEnd('\r', '\n').Split('\n')[..^1])
            parser.AcceptLine(line.TrimEnd('\r'), ++elapsed);
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => parser.AcceptLine("data: [DONE]", ++elapsed, false))));
    }

    [Theory]
    [InlineData(Stop)]
    [InlineData(Length)]
    public void Terminal_usage_from_a_different_completion_cannot_certify_the_capture(string file)
    {
        string captured = Capture(file);
        int start = captured.LastIndexOf("\"id\":", StringComparison.Ordinal);
        int end = captured.IndexOf(',', start);
        string crossed = captured[..start] + "\"id\":\"private-foreign-completion\"" + captured[end..];
        var ex = Assert.Throws<InvalidDataException>(() => Parse(crossed));
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(ex));
        Assert.DoesNotContain("private-foreign-completion", ex.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("\"\"")]
    [InlineData("\"same with spaces\"")]
    public void A_present_malformed_completion_identity_is_not_an_omission(string value)
    {
        string captured = "data: {\"id\":" + value + "}\n\n" + Capture(Stop);
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Case_alias_cannot_hide_a_contradictory_completion_identity()
    {
        string captured = Capture(Stop).Replace("data: {\"choices\":[],",
            "data: {\"ID\":\"foreign\",\"choices\":[],", StringComparison.Ordinal);
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Legacy_stream_without_any_completion_ids_keeps_existing_evidence()
    {
        string noIdentity = System.Text.RegularExpressions.Regex.Replace(Capture(Stop),
            "\"id\":\"[^\"]+\",", "");
        Assert.Equal(49, Parse(noIdentity).GeneratedTokens);
    }

    private static string Capture(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "performance-stream", file));

    private static TextPerformanceCompletion Parse(string text)
    {
        var parser = new CandidatePerformanceStreamParser(Alias);
        int elapsed = 0;
        foreach (string line in text.Split('\n'))
            parser.AcceptLine(line.TrimEnd('\r'), ++elapsed);
        return parser.Complete(elapsed + 1);
    }
}
