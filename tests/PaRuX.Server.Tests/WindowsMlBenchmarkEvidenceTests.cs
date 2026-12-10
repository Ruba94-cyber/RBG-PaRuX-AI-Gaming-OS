using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMlBenchmarkEvidenceTests
{
    private const string Delta = """{"apiVersion":4,"id":"run","type":"delta","content":"first","promptTokens":999,"generatedTokens":1}""";

    [Fact]
    public void Matched_terminal_count_is_used_instead_of_progress_counters()
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe(Delta, 10));
        var pass = Assert.IsType<WindowsMlGenAiEngineBenchmarkAdapter.BenchmarkPass>(evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":5}""", 30));

        Assert.Equal(40, pass.PromptTokens);
        Assert.Equal(4, pass.DecodeTokenCount);
        Assert.Equal(10, pass.TimeToFirstTokenMilliseconds);
        Assert.Equal(20, pass.DecodeMilliseconds);
        Assert.Equal(4000, pass.PromptTokensPerSecond);
        Assert.Equal(200, pass.DecodeTokensPerSecond);
    }

    [Fact]
    public void Buffered_tokens_before_first_visible_delta_do_not_inflate_decode()
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"delta","content":"first","generatedTokens":3}""", 10));
        var pass = Assert.IsType<WindowsMlGenAiEngineBenchmarkAdapter.BenchmarkPass>(evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":5}""", 30));
        Assert.Equal(2, pass.DecodeTokenCount);
        Assert.Equal(100, pass.DecodeTokensPerSecond);
    }

    [Fact]
    public void Multiple_generated_but_no_post_visible_delta_tokens_is_unqualified()
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"delta","content":"first","generatedTokens":3}""", 10));
        Assert.Throws<InvalidDataException>(() => evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":3}""", 30));
    }

    [Theory]
    [InlineData("""{"apiVersion":4,"id":"run","type":"delta","content":"first"}""")]
    [InlineData("""{"apiVersion":4,"id":"run","type":"delta","content":"first","generatedTokens":1,"GeneratedTokens":2}""")]
    [InlineData("""{"apiVersion":4,"id":"foreign","type":"delta","content":"first","generatedTokens":1}""")]
    [InlineData("""{"apiVersion":4,"type":"delta","content":"first","generatedTokens":1}""")]
    public void Missing_or_ambiguous_first_visible_position_cannot_qualify_a_rate(string first)
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Throws<InvalidDataException>(() => evidence.Observe(first, 10));
    }

    [Theory]
    [InlineData("""{"apiVersion":4,"id":"foreign","type":"done","promptTokens":40,"generatedTokens":5}""")]
    [InlineData("""{"apiVersion":4,"type":"done","promptTokens":40,"generatedTokens":5}""")]
    [InlineData("""{"apiVersion":4,"id":"run","type":"done"}""")]
    [InlineData("""{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":"5"}""")]
    [InlineData("""{"apiVersion":4,"id":"foreign","ID":"run","type":"done","promptTokens":40,"generatedTokens":5}""")]
    [InlineData("""{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":9}""")]
    [InlineData("""{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":1}""")]
    [InlineData("""{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":0}""")]
    public void Progress_counters_cannot_rescue_unqualified_terminal_report(string terminal)
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe(Delta, 10));
        Assert.Throws<InvalidDataException>(() => evidence.Observe(terminal, 30));
    }

    [Fact]
    public void Token_and_timer_evidence_cannot_be_inherited_without_nonempty_delta()
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe("""{"apiVersion":4,"id":"run","type":"delta","content":""}""", 10));
        Assert.Throws<InvalidDataException>(() => evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":5}""", 30));
    }

    [Fact]
    public void Zero_elapsed_first_visible_output_cannot_be_inflated_to_artificial_rate()
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe(Delta, 0));
        Assert.Throws<InvalidDataException>(() => evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":5}""", 30));
    }

    [Fact]
    public void Zero_elapsed_decode_cannot_be_inflated_to_artificial_rate()
    {
        var evidence = new WindowsMlGenAiEngineBenchmarkAdapter.PassEvidence("run", 8);
        Assert.Null(evidence.Observe(Delta, 10));
        Assert.Throws<InvalidDataException>(() => evidence.Observe(
            """{"apiVersion":4,"id":"run","type":"done","promptTokens":40,"generatedTokens":5}""", 10));
    }
}
