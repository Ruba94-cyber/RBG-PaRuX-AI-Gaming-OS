using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagManagedRerankerCancellationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_query_does_not_dispatch_scoring_or_return_available_fallback(bool available)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var provider = Provider(available, (_, _, _) => throw new InvalidOperationException("Unexpected dispatch."));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RagStore.ApplyResolvedRerankerAsync("question", Chunks(), 1, provider, cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retired_query_does_not_publish_late_scores_or_fallback(bool providerFails)
    {
        using var cancellation = new CancellationTokenSource();
        var held = new TaskCompletionSource<IReadOnlyList<float?>>();
        var provider = Provider(true, (_, _, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            return held.Task;
        });
        var pending = RagStore.ApplyResolvedRerankerAsync("question", Chunks(), 1, provider, cancellation.Token);
        Assert.False(pending.IsCompleted);

        cancellation.Cancel();
        if (providerFails) held.SetException(new IOException("Inert scoring failure."));
        else held.SetResult(new float?[] { 0.1f, 0.9f });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Uncancelled_queries_still_rank_and_use_lexical_fallback()
    {
        var ranked = Provider(true, (_, _, _) => Task.FromResult<IReadOnlyList<float?>>(new float?[] { .1f, .9f }));
        var failed = Provider(true, (_, _, _) => Task.FromException<IReadOnlyList<float?>>(new IOException("Inert failure.")));
        var unavailable = Provider(false, (_, _, _) => throw new InvalidOperationException("Unexpected dispatch."));

        Assert.Equal("second", Assert.Single(await RagStore.ApplyResolvedRerankerAsync("question", Chunks(), 1,
            ranked, CancellationToken.None)).Content);
        Assert.Equal("first", Assert.Single(await RagStore.ApplyResolvedRerankerAsync("question", Chunks(), 1,
            failed, CancellationToken.None)).Content);
        Assert.Equal("first", Assert.Single(await RagStore.ApplyResolvedRerankerAsync("question", Chunks(), 1,
            unavailable, CancellationToken.None)).Content);
    }

    private static ResolvedRetrievalRerankerProvider Provider(bool available,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<float?>>> score) =>
        new(LegacyMiniLmRerankerProvider.DefaultIdentity, available, BaselineFallback: false, score);

    private static List<RagChunkMatch> Chunks() => [new() { Content = "first" }, new() { Content = "second" }];
}
