using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetrievalResponseSlotTests
{
    [Theory]
    [InlineData("""{"data":[{"index":0,"embedding":[1,0]},{"index":1,"embedding":[0,1]},{"index":0,"embedding":[0,1]}]}""")]
    [InlineData("""{"data":[{"index":0},{"index":0,"embedding":[1,0]},{"index":1,"embedding":[0,1]}]}""")]
    [InlineData("""{"data":[{"index":1,"index":0,"embedding":[1,0]},{"index":1,"embedding":[0,1]}]}""")]
    public void Ambiguous_embedding_ordinals_refuse_the_whole_batch(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() =>
            LlamaCppEmbeddingProvider.DecodeBatch(document.RootElement, 2, 2, default));
    }

    [Theory]
    [InlineData("""{"results":[{"index":1,"score":0.1},{"index":0,"score":0.2},{"index":1,"score":0.9}]}""")]
    [InlineData("""[{"index":1},{"index":0,"score":0.2},{"index":1,"score":0.9}]""")]
    [InlineData("""[{"index":0,"index":1,"relevance_score":0.1},{"index":0,"score":0.2}]""")]
    public void Ambiguous_reranker_ordinals_refuse_the_whole_batch(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() =>
            LlamaCppRerankerProvider.DecodeBatch(document.RootElement, 2, default));
    }

    [Fact]
    public void Unique_out_of_order_embeddings_preserve_request_order_and_normalization()
    {
        using var document = JsonDocument.Parse("""{"data":[{"index":1,"embedding":[0,4]},{"index":0,"embedding":[3,0]}]}""");
        var result = LlamaCppEmbeddingProvider.DecodeBatch(document.RootElement, 2, 2, default);
        Assert.Equal(new float[] { 1, 0 }, result[0]);
        Assert.Equal(new float[] { 0, 1 }, result[1]);
    }

    [Theory]
    [InlineData("""{"results":[{"index":1,"relevance_score":0.75},{"index":0,"score":0.25}]}""")]
    [InlineData("""[{"index":1,"score":0.75},{"index":0,"relevance_score":0.25}]""")]
    public void Unique_out_of_order_scores_keep_both_supported_envelopes(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(new float?[] { .25f, .75f },
            LlamaCppRerankerProvider.DecodeBatch(document.RootElement, 2, default));
    }

    [Fact]
    public void A_missing_score_remains_unknown_and_a_missing_embedding_still_refuses()
    {
        using var scores = JsonDocument.Parse("""[{"index":1,"score":0.75}]""");
        Assert.Equal(new float?[] { null, .75f }, LlamaCppRerankerProvider.DecodeBatch(scores.RootElement, 2, default));
        using var embeddings = JsonDocument.Parse("""{"data":[{"index":1,"embedding":[0,1]}]}""");
        Assert.Throws<InvalidDataException>(() =>
            LlamaCppEmbeddingProvider.DecodeBatch(embeddings.RootElement, 2, 2, default));
    }

    [Fact]
    public void Canceled_decoders_return_no_data()
    {
        using var document = JsonDocument.Parse("""{"data":[{"index":0,"embedding":[1,0]}],"results":[{"index":0,"score":1}]}""");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            LlamaCppEmbeddingProvider.DecodeBatch(document.RootElement, 1, 2, canceled.Token));
        Assert.Throws<OperationCanceledException>(() =>
            LlamaCppRerankerProvider.DecodeBatch(document.RootElement, 1, canceled.Token));
    }
}
