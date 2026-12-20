using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeTokenCountBasisTests
{
    private const string StableIdentity = "managed|path=example.gguf|backend=text-vulkan;build=fixture;pid=42";

    [Theory]
    [InlineData(StableIdentity, true)]
    [InlineData("managed|backend=unresolved", false)]
    [InlineData("managed|backend=unknown", false)]
    [InlineData("managed|identity=unresolved", false)]
    [InlineData("managed|BACKEND=UNKNOWN", true)]
    [InlineData("", false)]
    [InlineData(" \t\r\n", false)]
    [InlineData(null, false)]
    public void Stable_identity_classification_matches_the_runtime_generation_rule(
        string? identity,
        bool expectedStable)
    {
        Assert.Equal(expectedStable, RuntimeTokenCounter.IsStableTokenizerIdentity(identity));
    }

    [Fact]
    public async Task Estimated_counts_are_not_written_to_the_shared_cache_for_a_stable_identity()
    {
        int attempts = 0;
        var handler = new TokenizeHandler(_ =>
            Interlocked.Increment(ref attempts) == 1 ? Failure() : Tokens(4));
        using var http = new HttpClient(handler);
        var cache = new RecordingTokenCountCache();
        var counter = new RuntimeTokenCounter(http, cache);

        RuntimeTokenCounter.PreparedCounter estimated = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, new[] { "retry this text" }, CancellationToken.None);

        Assert.Equal(RuntimeTokenCounter.CountBasis.Estimated, estimated.Basis);
        Assert.Empty(cache.Writes);

        RuntimeTokenCounter.PreparedCounter measured = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, new[] { "retry this text" }, CancellationToken.None);

        Assert.Equal(2, handler.Requests);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, measured.Basis);
        Assert.Single(cache.Writes);
        Assert.Equal(12, measured.Count("retry this text"));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("range")]
    [InlineData("short-body")]
    [InlineData("long-body")]
    [InlineData("ambiguous-length")]
    public async Task Incomplete_tokenizer_envelopes_do_not_certify_or_cache_an_exact_planning_count(string shape)
    {
        using HttpResponseMessage invalid = Tokens(4);
        int bodyBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { tokens = new[] { 0, 1, 2, 3 } }));
        switch (shape)
        {
            case "partial": invalid.StatusCode = HttpStatusCode.PartialContent; break;
            case "range": invalid.Content.Headers.ContentRange = new(0, bodyBytes - 1, bodyBytes * 2); break;
            case "short-body": invalid.Content.Headers.ContentLength = bodyBytes + 1; break;
            case "long-body": invalid.Content.Headers.ContentLength = bodyBytes - 1; break;
            case "ambiguous-length":
                Assert.True(invalid.Content.Headers.TryAddWithoutValidation("Content-Length", "20, 20"));
                break;
        }
        int attempts = 0;
        var handler = new TokenizeHandler(_ => Interlocked.Increment(ref attempts) == 1 ? invalid : Tokens(4));
        using var http = new HttpClient(handler);
        var cache = new RecordingTokenCountCache();
        var counter = new RuntimeTokenCounter(http, cache);
        string[] input = ["retry this text"];

        var rejected = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, input, CancellationToken.None);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Estimated, rejected.Basis);
        Assert.Empty(cache.Writes);

        var measured = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, input, CancellationToken.None);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, measured.Basis);
        Assert.Equal(12, measured.Count(input[0]));
        Assert.Single(cache.Writes);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Partly_estimated_basis_is_returned_on_the_context_window_plan()
    {
        var handler = new TokenizeHandler(text => text == "measured text" ? Tokens(3) : Failure());
        using var http = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(http, new RecordingTokenCountCache());

        RuntimeTokenCounter.PreparedCounter prepared = await counter.PrepareWithBasisAsync(
            "http://fixture",
            "model",
            StableIdentity,
            new[] { "measured text", "estimated text" },
            CancellationToken.None);

        Assert.Equal(RuntimeTokenCounter.CountBasis.PartlyEstimated, prepared.Basis);
        Assert.Equal(ConversationWindowPlanner.TokenCountBasis.PartlyEstimated, prepared.PlanBasis);

        ConversationWindowPlanner.WindowPlan report = ConversationWindowPlanner.Fit(
            new[] { new ConversationWindowPlanner.Turn("user", "estimated text") },
            contextTokens: 2048,
            reservedForReplyTokens: 32,
            countTokens: prepared.Count,
            countBasisProvider: () => prepared.PlanBasis);

        Assert.Equal(nameof(ConversationWindowPlanner.TokenCountBasis.PartlyEstimated), report.CountBasis);
        Assert.Contains("\"CountBasis\":\"PartlyEstimated\"", JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Estimated_synthetic_compaction_text_downgrades_the_report_basis()
    {
        string original = new('x', 5000);
        var handler = new TokenizeHandler(content => Tokens(Math.Max(1, content.Length / 2)));
        using var http = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(http, new RecordingTokenCountCache());
        RuntimeTokenCounter.PreparedCounter prepared = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, new[] { original }, CancellationToken.None);

        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, prepared.Basis);

        ConversationWindowPlanner.WindowPlan report = ConversationWindowPlanner.Fit(
            new[] { new ConversationWindowPlanner.Turn("user", original) },
            contextTokens: 512,
            reservedForReplyTokens: 32,
            countTokens: prepared.Count,
            countBasisProvider: () => prepared.PlanBasis);

        Assert.True(report.Compacted);
        Assert.Equal(nameof(ConversationWindowPlanner.TokenCountBasis.PartlyEstimated), report.CountBasis);
        Assert.Equal(RuntimeTokenCounter.CountBasis.PartlyEstimated, prepared.Basis);
    }

    [Fact]
    public async Task Estimated_empty_text_count_downgrades_the_report_basis()
    {
        var handler = new TokenizeHandler(_ => Tokens(2));
        using var http = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(http, new RecordingTokenCountCache());
        RuntimeTokenCounter.PreparedCounter prepared = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, new[] { "measured text" }, CancellationToken.None);

        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, prepared.Basis);

        ConversationWindowPlanner.WindowPlan report = ConversationWindowPlanner.Fit(
            new[]
            {
                new ConversationWindowPlanner.Turn("user", string.Empty),
                new ConversationWindowPlanner.Turn("user", "measured text")
            },
            contextTokens: 2048,
            reservedForReplyTokens: 32,
            countTokens: prepared.Count,
            countBasisProvider: () => prepared.PlanBasis);

        Assert.Equal(nameof(ConversationWindowPlanner.TokenCountBasis.PartlyEstimated), report.CountBasis);
    }

    [Fact]
    public async Task Long_corpus_keeps_its_exact_measurements_beyond_the_shared_cache_capacity()
    {
        string[] corpus = Enumerable.Range(0, 545).Select(i => $"turn-{i:D4}").ToArray();
        var handler = new TokenizeHandler(text => Tokens(int.Parse(text.AsSpan(5)) % 7 + 1));
        using var http = new HttpClient(handler);
        var cache = new RecordingTokenCountCache();
        var counter = new RuntimeTokenCounter(http, cache);

        var prepared = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, corpus.Concat(corpus), CancellationToken.None);

        Assert.Equal(corpus.Length, handler.Requests);
        Assert.InRange(cache.EntryCount, 1, 512);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, prepared.Basis);
        for (int i = 0; i < corpus.Length; i++)
            Assert.Equal(i % 7 + 1 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens,
                prepared.Count(corpus[i]));
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, prepared.Basis);
    }

    [Fact]
    public async Task Subsequent_warming_cannot_rewrite_an_earlier_preparations_measured_or_estimated_values()
    {
        int recovering = 0;
        var handler = new TokenizeHandler(text => text == "primary prompt"
            ? Tokens(2)
            : Volatile.Read(ref recovering) == 1 ? Tokens(17) : Failure());
        using var http = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(http);
        string[] texts = ["primary prompt", "secondary prompt"];
        var initial = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, texts, CancellationToken.None);
        int estimated = initial.Count(texts[1]);
        Assert.Equal(RuntimeTokenCounter.CountBasis.PartlyEstimated, initial.Basis);

        Volatile.Write(ref recovering, 1);
        var warmed = await counter.PrepareWithBasisAsync(
            "http://fixture", "model", StableIdentity, texts, CancellationToken.None);

        Assert.Equal(3, handler.Requests);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, warmed.Basis);
        Assert.Equal(17 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, warmed.Count(texts[1]));
        Assert.NotEqual(warmed.Count(texts[1]), estimated);
        Assert.Equal(estimated, initial.Count(texts[1]));
        Assert.Equal(2 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, initial.Count(texts[0]));
    }

    private static HttpResponseMessage Failure() => new(HttpStatusCode.ServiceUnavailable);

    private static HttpResponseMessage Tokens(int count) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new { tokens = Enumerable.Range(0, count).ToArray() }),
            Encoding.UTF8,
            "application/json")
    };

    private sealed class TokenizeHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument document = JsonDocument.Parse(body);
            string content = document.RootElement.GetProperty("content").GetString() ?? string.Empty;
            return respond(content);
        }
    }

    private sealed class RecordingTokenCountCache : IRuntimeTokenCountCache
    {
        private readonly ConcurrentDictionary<string, int> _entries = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<KeyValuePair<string, int>> _writes = new();

        public int EntryCount => _entries.Count;
        public KeyValuePair<string, int>[] Writes => _writes.ToArray();

        public bool ContainsKey(string key) => _entries.ContainsKey(key);

        public bool TryGetValue(string key, out int value) => _entries.TryGetValue(key, out value);

        public bool TryAdd(string key, int value)
        {
            if (!_entries.TryAdd(key, value)) return false;
            _writes.Enqueue(new KeyValuePair<string, int>(key, value));
            return true;
        }

        public bool TryRemove(string key, out int value) => _entries.TryRemove(key, out value);

        public void Clear() => _entries.Clear();
    }
}
