using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateRetrievalOfflineObservationTests
{
    [Theory]
    [InlineData("redirected-directory")]
    [InlineData("offline-leaf")]
    [InlineData("recall-open-directory")]
    [InlineData("recall-access-directory")]
    [InlineData("recall-open-leaf")]
    [InlineData("recall-access-leaf")]
    [InlineData("denied-leaf")]
    [InlineData("io-length")]
    [InlineData("disappeared-after-attributes")]
    public void Unobservable_bundle_is_not_missing_and_cannot_hide_a_verified_alternative(string scenario)
    {
        using var root = new Fixture();
        string miniLm = root.Bundle("embeddings");
        string vocab = Path.Combine(miniLm, "vocab.txt");
        var attributes = new List<string>();
        var lengths = new List<string>();
        var result = CorporateOfflineReadiness.Inspect(root.Path,
            path =>
            {
                attributes.Add(path);
                FileAttributes deferred = scenario switch
                {
                    "redirected-directory" => FileAttributes.ReparsePoint,
                    "offline-leaf" => FileAttributes.Offline,
                    "recall-open-directory" or "recall-open-leaf" => (FileAttributes)0x00040000,
                    "recall-access-directory" or "recall-access-leaf" => (FileAttributes)0x00400000,
                    _ => 0
                };
                if (path == vocab && scenario == "denied-leaf") throw new UnauthorizedAccessException("fixture");
                bool flagged = path == miniLm && scenario.EndsWith("-directory", StringComparison.Ordinal)
                    || path == vocab && scenario.EndsWith("-leaf", StringComparison.Ordinal);
                return File.GetAttributes(path) | (flagged ? deferred : 0);
            },
            path =>
            {
                lengths.Add(path);
                if (path == vocab && scenario == "io-length") throw new IOException("fixture");
                if (path == vocab && scenario == "disappeared-after-attributes") throw new FileNotFoundException("fixture");
                return new FileInfo(path).Length;
            });

        Assert.False(result.EmbeddingPresent);
        Assert.True(result.MultilingualEmbeddingPresent);
        Assert.True(result.RerankerPresent && result.MultilingualRerankerPresent);
        string english = result.ToStatusText(false);
        Assert.Contains("document semantic search present (multilingual E5); MiniLM UNCONFIRMED", english);
        Assert.Contains("ricerca semantica documenti presente (multilingue E5); MiniLM NON CONFERMATO", result.ToStatusText(true));
        Assert.DoesNotContain(root.Path, english);
        if (scenario.EndsWith("-directory", StringComparison.Ordinal)) Assert.DoesNotContain(vocab, attributes);
        if (scenario is not ("io-length" or "disappeared-after-attributes")) Assert.DoesNotContain(vocab, lengths);
    }

    [Theory]
    [InlineData("missing-directory", "MISSING")]
    [InlineData("missing-leaf", "INCOMPLETE")]
    [InlineData("undersized", "INCOMPLETE")]
    [InlineData("incomplete-plus-unknown", "UNCONFIRMED")]
    public void Neither_variant_is_confirmed_and_only_completed_checks_claim_absence(string scenario, string state)
    {
        using var root = new Fixture();
        string e5 = root.Bundle("embeddings-e5");
        string mini = root.Bundle("embeddings");
        Directory.Delete(e5, recursive: true);
        if (scenario == "missing-directory") Directory.Delete(mini, recursive: true);
        else if (scenario == "undersized") File.WriteAllBytes(Path.Combine(mini, "model.onnx"), [0]);
        else File.Delete(Path.Combine(mini, "model.onnx"));
        var result = CorporateOfflineReadiness.Inspect(root.Path,
            path => path == Path.Combine(mini, "vocab.txt") && scenario == "incomplete-plus-unknown"
                ? throw new UnauthorizedAccessException("fixture") : File.GetAttributes(path),
            path => new FileInfo(path).Length);
        string text = result.ToStatusText(false);
        Assert.False(result.EmbeddingPresent || result.MultilingualEmbeddingPresent);
        Assert.Contains("document semantic search " + state, text);
        Assert.Contains("use Exact or Words", text);
        if (state == "UNCONFIRMED") Assert.DoesNotContain("missing semantic-search files", text);
    }

    [Fact]
    public void Unavailable_root_reports_unknown_without_inspecting_any_bundle_or_changing_chat_and_cpu_outcomes()
    {
        using var root = new Fixture();
        var attributes = new List<string>();
        var result = CorporateOfflineReadiness.Inspect(root.Path,
            path =>
            {
                attributes.Add(path);
                return path == root.Path ? FileAttributes.Directory | FileAttributes.Offline : File.GetAttributes(path);
            }, _ => throw new InvalidOperationException("No leaf inspection authorized in this fixture"));
        Assert.Equal(root.Path, attributes[^1]);
        Assert.Contains("CPU engine UNCONFIRMED", result.ToStatusText(false));
        Assert.Contains("Chat model UNCONFIRMED", result.ToStatusText(false));
        Assert.Contains("document semantic search UNCONFIRMED", result.ToStatusText(false));
        Assert.Contains("reranker UNCONFIRMED", result.ToStatusText(false));
        Assert.False(result.HasDocumentAssets);
    }

    [Fact]
    public void Verified_primary_reranker_does_not_confirm_a_redirected_multilingual_alternative()
    {
        using var root = new Fixture();
        string path = root.Bundle("rerank-mmarco");
        var result = CorporateOfflineReadiness.Inspect(root.Path,
            file => file == path ? FileAttributes.Directory | FileAttributes.ReparsePoint : File.GetAttributes(file),
            file => new FileInfo(file).Length);
        Assert.True(result.RerankerPresent);
        Assert.False(result.MultilingualRerankerPresent);
        Assert.Contains("reranker present; mmarco UNCONFIRMED", result.ToStatusText(false));
        Assert.Contains("reranker presente; mmarco NON CONFERMATO", result.ToStatusText(true));
        Assert.Contains("multilingual E5 + MiniLM", result.ToStatusText(false));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("px-retrieval-check-");
        public string Path => _root.FullName;
        public string Bundle(string name) => System.IO.Path.Combine(Path, "ai-runtimes", name);
        public Fixture()
        {
            foreach (string name in new[] { "embeddings", "reranker", "embeddings-e5", "rerank-mmarco" })
            {
                string dir = Directory.CreateDirectory(Bundle(name)).FullName;
                File.WriteAllBytes(System.IO.Path.Combine(dir, "model.onnx"), new byte[100_000]);
                if (name is "embeddings" or "reranker")
                    File.WriteAllBytes(System.IO.Path.Combine(dir, "vocab.txt"), new byte[1000]);
                else File.WriteAllBytes(System.IO.Path.Combine(dir, "tokenizer.json"), new byte[1000]);
                if (name == "embeddings")
                {
                    File.WriteAllText(System.IO.Path.Combine(dir, "config.json"), "{}");
                    File.WriteAllText(System.IO.Path.Combine(dir, "tokenizer_config.json"), "{}");
                }
            }
        }
        public void Dispose() => _root.Delete(recursive: true);
    }
}
