using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PromotedRerankerProviderCacheTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Replacing_a_durable_promotion_under_the_same_key_refuses_the_existing_instance(
        bool changePath, bool changeDigest)
    {
        var temp = Directory.CreateTempSubdirectory("parux-reranker-binding-");
        try
        {
            string original = Path.Combine(temp.FullName, "original.gguf");
            string replacement = changePath ? Path.Combine(temp.FullName, "replacement.gguf") : original;
            var store = new RetrievalProviderPromotionStore(Path.Combine(temp.FullName, "promotion.json"));
            var identity = new RetrievalRerankerIdentity("llama-cpp-reranker", "fixture", "shared-revision");
            RetrievalEvalMetrics baseline = new(8, 3, .50, .50, .50, 2, 4, 20, "baseline");
            RetrievalEvalMetrics winner = new(8, 3, .80, .80, .80, 2, 4, 20, "candidate");
            var cache = new PromotedRerankerProviderCache<object>();
            int creations = 0;
            object Create() { creations++; return new object(); }

            await File.WriteAllTextAsync(original, "original synthetic bytes");
            string originalDigest = await RetrievalProviderPromotionStore.ComputeSha256Async(original, default);
            store.PromoteReranker(identity, "fixture/synthetic", Path.GetFileName(original), originalDigest, baseline, winner);
            var first = store.Get().Reranker!;
            object? prior = cache.GetOrCreate(first, original, Create);
            Assert.NotNull(prior);
            Assert.Same(prior, cache.GetOrCreate(first, original, Create));

            await File.WriteAllTextAsync(replacement, changeDigest ? "different synthetic bytes" : "original synthetic bytes");
            string replacementDigest = await RetrievalProviderPromotionStore.ComputeSha256Async(replacement, default);
            store.PromoteReranker(identity, "fixture/synthetic", Path.GetFileName(replacement), replacementDigest, baseline, winner);
            var second = store.Get().Reranker!;
            Assert.Equal(first.ProviderKey, second.ProviderKey);
            Assert.Null(cache.GetOrCreate(second, replacement, Create));
            Assert.Equal(1, creations);
            Assert.Same(prior, Assert.Single(cache.Values));

            var nextCore = new PromotedRerankerProviderCache<object>();
            var newInstance = nextCore.GetOrCreate(second, replacement, Create);
            Assert.NotNull(newInstance);
            Assert.NotSame(prior, newInstance);
            Assert.Same(newInstance, nextCore.GetOrCreate(second, replacement, Create));
            Assert.Equal(2, creations);
        }
        finally { temp.Delete(recursive: true); }
    }
}
