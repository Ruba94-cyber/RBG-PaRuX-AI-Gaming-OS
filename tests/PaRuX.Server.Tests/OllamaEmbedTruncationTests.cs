using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.ML.Tokenizers;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaEmbedTruncationTests
{
    [Theory]
    [InlineData(null, true, true)]
    [InlineData("true", true, true)]
    [InlineData("false", true, false)]
    [InlineData("null", true, true)]
    [InlineData("\"false\"", false, false)]
    [InlineData("0", false, false)]
    [InlineData("false, \"truncate\":true", false, false)]
    public void Modern_route_accepts_only_boolean_truncation(string? flag, bool admitted, bool truncates)
    {
        string payload = "{\"model\":\"parux-embedding\",\"input\":\"hello\""
            + (flag is null ? "" : ",\"truncate\":" + flag) + "}";
        IResult? refused = OllamaCompatibilityEndpoints.ReadEmbeddingRequest(payload, legacy: false,
            out JsonNode? input, out bool truncate);
        Assert.Equal(admitted, refused is null);
        if (admitted)
        {
            Assert.Equal(truncates, truncate);
            Assert.Equal("hello", input!.GetValue<string>());
        }
        else Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refused).StatusCode);
    }

    [Fact]
    public void Legacy_route_does_not_support_explicit_truncation()
    {
        IResult? refused = OllamaCompatibilityEndpoints.ReadEmbeddingRequest(
            """{"model":"parux-embedding","prompt":"hello","truncate":true}""",
            legacy: true, out _, out _);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refused).StatusCode);
    }

    [Theory]
    [InlineData(254, false)]
    [InlineData(255, true)]
    public void Strict_batch_uses_the_managed_tokens_with_special_ids_and_never_returns_a_partial_batch(
        int words, bool rejected)
    {
        string fixture = Path.GetTempFileName();
        try
        {
            File.WriteAllText(fixture, "[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nquery\n");
            BertTokenizer tokenizer = BertTokenizer.Create(fixture);
            string shortText = "query";
            string nearLimit = string.Join(" ", Enumerable.Repeat("query", words));
            List<int> observedCounts = new();
            IReadOnlyList<int>[]? batch = EmbeddingService.PrepareStrictBatchTokens(
                new[] { shortText, nearLimit }, text =>
                {
                    var ids = tokenizer.EncodeToIds(text, addSpecialTokens: true);
                    observedCounts.Add(ids.Count);
                    return ids;
                }, CancellationToken.None, out int tooLongIndex);
            Assert.Equal(new[] { 3, words + 2 }, observedCounts);
            if (rejected)
            {
                Assert.Equal(1, tooLongIndex);
                Assert.Null(batch);
            }
            else
            {
                Assert.Equal(-1, tooLongIndex);
                Assert.Equal(256, batch![1].Count);
            }
        }
        finally { File.Delete(fixture); }
    }

    [Fact]
    public void Cancellation_during_strict_preflight_prevents_preparing_the_next_item()
    {
        using var cancel = new CancellationTokenSource();
        int calls = 0;
        Assert.Throws<OperationCanceledException>(() => EmbeddingService.PrepareStrictBatchTokens(
            new[] { "first", "second" }, _ => { calls++; cancel.Cancel(); return new[] { 1, 2 }; },
            cancel.Token, out _));
        Assert.Equal(1, calls);
    }
}
