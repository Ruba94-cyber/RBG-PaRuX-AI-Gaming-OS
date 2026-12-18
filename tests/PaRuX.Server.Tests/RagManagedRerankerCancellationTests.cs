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

    [Theory]
    [InlineData(null)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public async Task Incomplete_scores_preserve_the_original_retrieval_order(float? unavailableScore)
    {
        var provider = Provider(true, (_, _, _) =>
            Task.FromResult<IReadOnlyList<float?>>(new float?[] { unavailableScore, .9f }));

        var result = await RagStore.ApplyResolvedRerankerAsync("question", Chunks(), 2, provider,
            CancellationToken.None);

        Assert.Equal(new[] { "first", "second" }, result.Select(item => item.Content));
    }

    private static ResolvedRetrievalRerankerProvider Provider(bool available,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<float?>>> score) =>
        new(LegacyMiniLmRerankerProvider.DefaultIdentity, available, BaselineFallback: false, score);

    private static List<RagChunkMatch> Chunks() => [new() { Content = "first" }, new() { Content = "second" }];
}

public sealed class DirectRerankerCancellationTests
{
    [Fact]
    public void Already_cancelled_direct_batch_does_not_invoke_a_score_even_for_empty_input()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        foreach (string[] documents in new[] { Array.Empty<string>(), new[] { "first" } })
            Assert.Throws<OperationCanceledException>(() => RerankerService.RankDocuments(
                "query", documents, null, (_, _, _) => throw new InvalidOperationException("Unexpected dispatch."), cancel.Token));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Direct_batch_cancellation_retires_late_scores_without_running_another_document(int cancelAt, bool scored)
    {
        using var cancel = new CancellationTokenSource();
        var visited = new List<string?>();
        Assert.Throws<OperationCanceledException>(() => RerankerService.RankDocuments(
            "query", ["first", "second"], 1, (query, document, token) =>
            {
                Assert.Equal(cancel.Token, token);
                Assert.Equal("query", query);
                if (visited.Count == cancelAt) cancel.Cancel();
                visited.Add(document);
                return scored ? 0.9f : null;
            }, cancel.Token));
        Assert.Equal(new[] { "first", "second" }.Take(cancelAt + 1), visited);
    }

    [Fact]
    public void Current_direct_batches_keep_existing_ranking_top_k_and_missing_score_behavior()
    {
        var ranked = RerankerService.RankDocuments("query", ["first", "no score", "winner"], 1, (_, document, _) =>
            document == "first" ? 0.1f : document == "winner" ? 0.8f : null, default);
        var winner = Assert.Single(ranked);
        Assert.Equal(2, winner.Index);
        Assert.Equal("winner", winner.Document);
        Assert.Equal(0.8f, winner.Score);
    }

    [Fact]
    public void Owner_route_forwards_its_request_token_and_rechecks_it_before_publishing()
    {
        const string relative = "src/PaRuX.Server/Program.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string program = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = program.IndexOf("""app.MapPost("/api/v1/reranker/rerank", """, StringComparison.Ordinal);
        int end = program.IndexOf("}).RequireDesktopOwner();", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string route = program[start..end];
        Assert.Contains("RerankerService reranker, CancellationToken ct", route);
        int run = route.IndexOf("reranker.Rerank(request.Query, request.Documents, request.TopK, ct)", StringComparison.Ordinal);
        int cancel = route.LastIndexOf("ct.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        int publish = route.IndexOf("return Results.Ok(ranked);", StringComparison.Ordinal);
        Assert.True(run >= 0 && cancel > run && publish > cancel);
        string service = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "RerankerService.cs"));
        Assert.Contains("RankDocuments(query, documents, topK, TryScore, ct);", service);
    }
    [Fact]
    public void Direct_score_rechecks_after_gate_and_load_and_keeps_borrow_cleanup_on_cancellation()
    {
        const string relative = "src/PaRuX.Server/RerankerService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("TryScore(query, document, CancellationToken.None)", view);
        int score = view.IndexOf("private float? TryScore(string? query, string? document, CancellationToken ct)", StringComparison.Ordinal);
        int rank = view.IndexOf("public List<RerankResult> Rerank(", score, StringComparison.Ordinal);
        string method = view[score..rank];
        int gate = method.IndexOf("lock (_loadGate)", StringComparison.Ordinal);
        int borrowed = method.IndexOf("!InferenceIdleAdmission.TryEnter", StringComparison.Ordinal);
        int load = method.IndexOf("bool loaded = TryEnsureLoaded(ct);", StringComparison.Ordinal);
        int run = method.IndexOf("_session!.Run(inputs)", StringComparison.Ordinal);
        int release = method.IndexOf("FinishBorrow();", StringComparison.Ordinal);
        Assert.True(gate >= 0 && borrowed > gate && load > borrowed && run > load && release > run);
        Assert.Contains("ct.ThrowIfCancellationRequested();", method[gate..borrowed]);
        Assert.Contains("ct.ThrowIfCancellationRequested();", method[load..run]);
        Assert.Contains("ct.ThrowIfCancellationRequested();", method[run..release]);
        Assert.Contains("catch\n        {\n            ct.ThrowIfCancellationRequested();", method.Replace("\r\n", "\n"));
        Assert.Contains("finally", method[run..release]);

        int start = view.IndexOf("private bool TryEnsureLoaded(CancellationToken ct)", StringComparison.Ordinal);
        int native = view.IndexOf("candidate = OpenNative(directory, _shutdown.Token);", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && native > start);
        string loader = view[start..native];
        int waiting = loader.IndexOf("completion.Task.WaitAsync(ct).GetAwaiter().GetResult()", StringComparison.Ordinal);
        int owned = loader.IndexOf("NativeEngine? candidate = null;", StringComparison.Ordinal);
        Assert.True(waiting > 0 && owned > waiting);
        Assert.Contains("string? directory = ResolveInstalledDirectory();", loader[owned..]);
        Assert.DoesNotContain("ct.ThrowIfCancellationRequested();", loader[owned..]);
    }

}
