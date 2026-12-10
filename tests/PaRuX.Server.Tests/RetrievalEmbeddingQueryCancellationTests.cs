using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetrievalEmbeddingQueryCancellationTests
{
    private static readonly RetrievalEmbeddingIdentity Identity =
        new("llama-cpp-embedding", "fixture", "fixture", 2, "Find candidates");

    [Fact]
    public async Task Already_cancelled_query_does_not_invoke_the_resolved_provider()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false,
            (_, _) => throw new InvalidOperationException("Cancelled input must not invoke inference."));
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RetrievalEmbeddingQueryFormatter.EmbedQueryAsync(provider, "query", cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Provider_that_finishes_after_cancellation_cannot_supply_a_query_vector()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<IReadOnlyList<float[]?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false, (queries, token) =>
        {
            Assert.Equal("Instruct: Find candidates\nQuery: fixture", Assert.Single(queries));
            Assert.Equal(cancellation.Token, token);
            started.SetResult();
            return response.Task;
        });
        Task<float[]?> pending = RetrievalEmbeddingQueryFormatter.EmbedQueryAsync(provider, "fixture", cancellation.Token);
        await started.Task;
        cancellation.Cancel();
        response.SetResult(new float[]?[] { new[] { 1f, 0f } });
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Active_query_preserves_the_provider_vector()
    {
        float[] vector = [1f, 0f];
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false,
            (_, _) => Task.FromResult<IReadOnlyList<float[]?>>(new float[]?[] { vector }));
        Assert.Same(vector, await RetrievalEmbeddingQueryFormatter.EmbedQueryAsync(provider, "fixture", default));
    }
}
