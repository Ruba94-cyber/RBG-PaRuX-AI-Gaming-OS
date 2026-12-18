using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagManagedRetrievalCancellationTests
{
    private static readonly RetrievalEmbeddingIdentity Identity =
        new("llama-cpp-embedding", "fixture", "fixture", 2, "retrieval");

    private static readonly ResolvedRetrievalRerankerProvider NoReranker =
        new(new("fixture", "fixture", "fixture"), false, false,
            (_, _, _) => throw new InvalidOperationException("The unavailable reranker must not run."));

    [Theory]
    [InlineData("...")]
    [InlineData("searchable fixture")]
    public async Task Cancelled_adapter_fault_does_not_open_the_search_database(string query)
    {
        using var cancellation = new CancellationTokenSource();
        int reads = 0;
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false, (_, ct) =>
        {
            Assert.Equal(cancellation.Token, ct);
            cancellation.Cancel();
            return Task.FromException<IReadOnlyList<float[]?>>(new IOException("Synthetic late adapter fault."));
        });
        using var embedding = new EmbeddingService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var store = new RagStore(embedding, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))
        {
            CorporateStorageAdmissionForTests = _ =>
            {
                reads++;
                throw new InvalidOperationException("The cancelled search must not open the index.");
            }
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            store.RetrieveWithResolvedProvidersAsync(query, 4, provider, NoReranker, cancellation.Token));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Punctuation_only_keyword_fallback_needs_no_index()
    {
        var provider = new ResolvedRetrievalEmbeddingProvider(Identity, 0, true, false,
            (_, _) => Task.FromException<IReadOnlyList<float[]?>>(new IOException("Synthetic adapter fault.")));
        using var embedding = new EmbeddingService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var store = new RagStore(embedding, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))
        {
            CorporateStorageAdmissionForTests = _ =>
                throw new InvalidOperationException("A keyword fallback without words cannot return a hit.")
        };

        Assert.Empty(await store.RetrieveWithResolvedProvidersAsync("...", 4, provider, NoReranker, default));
    }
}
