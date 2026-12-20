using System;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateOfflineReadinessPresentationTests
{
    [Theory]
    [InlineData(false, "For Chat, import a local GGUF model from Model Hub.", "document semantic search present (multilingual E5)")]
    [InlineData(true, "Per la Chat, importa un modello GGUF locale", "ricerca semantica documenti presente (multilingue E5)")]
    public void Missing_chat_model_does_not_hide_existing_document_search_options(
        bool italian, string chatRecovery, string semanticStatus)
    {
        var readiness = new CorporateOfflineReadiness(true, false, false, false, null,
            MultilingualEmbeddingPresent: true);
        string text = readiness.ToStatusText(italian);
        Assert.False(readiness.HasChatAssets);
        Assert.False(readiness.HasDocumentAssets); // existing combined Chat + retrieval asset check
        Assert.Contains(chatRecovery, text, StringComparison.Ordinal);
        Assert.Contains(semanticStatus, text, StringComparison.Ordinal);
        AssertKeywordGuidance(text, italian);
        Assert.DoesNotContain(SemanticFilesNotNeeded(italian), text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_chat_and_embedding_files_still_leave_indexed_word_search_guidance(bool italian)
    {
        var readiness = new CorporateOfflineReadiness(false, false, false, false, null);
        string text = readiness.ToStatusText(italian);
        Assert.Contains(italian ? "motore CPU dal pacchetto autorizzato" : "CPU engine from the approved package",
            text, StringComparison.Ordinal);
        Assert.Contains(italian ? "importa un modello GGUF locale" : "import a local GGUF model",
            text, StringComparison.Ordinal);
        Assert.Contains(SemanticFilesNotNeeded(italian), text, StringComparison.Ordinal);
        AssertKeywordGuidance(text, italian);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Chat_files_without_embeddings_do_not_show_chat_repair_advice(bool italian)
    {
        var readiness = new CorporateOfflineReadiness(true, true, false, false, "local.gguf");
        string text = readiness.ToStatusText(italian);
        Assert.True(readiness.HasChatAssets);
        Assert.False(readiness.HasDocumentAssets);
        Assert.DoesNotContain(italian ? "Per la Chat," : "For Chat,", text, StringComparison.Ordinal);
        Assert.Contains(SemanticFilesNotNeeded(italian), text, StringComparison.Ordinal);
        AssertKeywordGuidance(text, italian);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Complete_asset_check_stays_file_only_and_preserves_alternative_model_labels(bool italian)
    {
        var readiness = new CorporateOfflineReadiness(true, true, true, true, "local.gguf", true, true);
        string text = readiness.ToStatusText(italian);
        Assert.True(readiness.HasChatAssets);
        Assert.True(readiness.HasDocumentAssets);
        Assert.Contains(italian ? "solo file, non prova di funzionamento" : "not a functional test", text, StringComparison.Ordinal);
        Assert.Contains(italian ? "multilingue E5 + MiniLM" : "multilingual E5 + MiniLM", text, StringComparison.Ordinal);
        Assert.Contains(italian ? "multilingue mmarco + fallback" : "multilingual mmarco + fallback", text, StringComparison.Ordinal);
        Assert.DoesNotContain(italian ? "MANCANTE" : "MISSING", text, StringComparison.Ordinal);
        Assert.DoesNotContain(italian ? "Per la Chat," : "For Chat,", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Readiness_checks_the_same_selected_cpu_bundle_despite_older_complete_files()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-cpu-readiness-");
        try
        {
            string root = Path.Combine(temp.FullName, "LocalAI", "runtime");
            string older = Directory.CreateDirectory(Path.Combine(root, "llama.cpp-b9000-cpu")).FullName;
            string newest = Directory.CreateDirectory(Path.Combine(root, "llama.cpp-b10000-cpu")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(root, "llama.cpp-b11000-cpu"));
            string nonCpu = Directory.CreateDirectory(Path.Combine(root, "llama.cpp-b12000-vulkan")).FullName;
            const string executable = "llama-server.exe";
            string selectedFile = Path.Combine(newest, executable);
            File.WriteAllBytes(Path.Combine(older, executable), new byte[4096]);
            CorporateCpuPackageFixture.WriteAppLocalDependencies(older);
            CorporateCpuPackageFixture.WriteAppLocalDependencies(newest);
            File.WriteAllBytes(Path.Combine(nonCpu, executable), new byte[8192]);

            Assert.True(CorporateOfflineReadiness.Inspect(temp.FullName).CpuRuntimePresent);
            File.WriteAllBytes(selectedFile, new byte[4095]);
            var incomplete = CorporateOfflineReadiness.Inspect(temp.FullName);
            Assert.False(incomplete.CpuRuntimePresent);
            Assert.Contains("CPU engine INCOMPLETE", incomplete.ToStatusText(false));
            Assert.Contains("motore CPU INCOMPLETO", incomplete.ToStatusText(true));

            File.WriteAllBytes(selectedFile, new byte[4096]);
            Assert.True(CorporateOfflineReadiness.Inspect(temp.FullName).CpuRuntimePresent);
        }
        finally { temp.Delete(recursive: true); }
    }

    [UnixFixtureTheory]
    [InlineData("embeddings", "model.onnx", true)]
    [InlineData("reranker", "vocab.txt", true)]
    [InlineData("embeddings-e5", "tokenizer.json", true)]
    [InlineData("rerank-mmarco", "tokenizer.json", true)]
    [InlineData("embeddings", "config.json", false)]
    public void Readiness_counts_only_ordinary_local_retrieval_bundles(
        string selectedBundle, string selectedLeaf, bool redirectDirectory)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-retrieval-readiness-");
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(temp.FullName, "data")).FullName;
            string outside = Directory.CreateDirectory(Path.Combine(temp.FullName, "unrelated-fixture")).FullName;
            string retrieval = Directory.CreateDirectory(Path.Combine(root, "ai-runtimes")).FullName;
            foreach (string bundle in new[] { "embeddings", "reranker", "embeddings-e5", "rerank-mmarco" })
            {
                string directory = Directory.CreateDirectory(Path.Combine(retrieval, bundle)).FullName;
                File.WriteAllBytes(Path.Combine(directory, "model.onnx"), new byte[100_000]);
                if (bundle is "embeddings" or "reranker")
                    File.WriteAllBytes(Path.Combine(directory, "vocab.txt"), new byte[1_000]);
                else
                    File.WriteAllBytes(Path.Combine(directory, "tokenizer.json"), new byte[1_000]);
                if (bundle == "embeddings")
                {
                    File.WriteAllText(Path.Combine(directory, "config.json"), "{}");
                    File.WriteAllText(Path.Combine(directory, "tokenizer_config.json"), "{}");
                }
            }

            var before = CorporateOfflineReadiness.Inspect(root);
            Assert.True(before.EmbeddingPresent && before.RerankerPresent
                && before.MultilingualEmbeddingPresent && before.MultilingualRerankerPresent);

            string bundled = Path.Combine(retrieval, selectedBundle);
            if (redirectDirectory)
            {
                string target = Path.Combine(outside, "unrelated-directory");
                Directory.Move(bundled, target);
                Directory.CreateSymbolicLink(bundled, target);
            }
            else
            {
                string leaf = Path.Combine(bundled, selectedLeaf);
                string target = Path.Combine(outside, "unrelated-file");
                File.Move(leaf, target);
                File.CreateSymbolicLink(leaf, target);
            }

            var available = CorporateOfflineReadiness.Inspect(root);
            Assert.Equal(selectedBundle != "embeddings", available.EmbeddingPresent);
            Assert.Equal(selectedBundle != "reranker", available.RerankerPresent);
            Assert.Equal(selectedBundle != "embeddings-e5", available.MultilingualEmbeddingPresent);
            Assert.Equal(selectedBundle != "rerank-mmarco", available.MultilingualRerankerPresent);
            string expectedEvidence = selectedBundle switch
            {
                "embeddings" => "multilingual E5); MiniLM UNCONFIRMED",
                "embeddings-e5" => "MiniLM); E5 UNCONFIRMED",
                "reranker" => "multilingual mmarco); fallback UNCONFIRMED",
                _ => "reranker present; mmarco UNCONFIRMED"
            };
            Assert.Contains(expectedEvidence, available.ToStatusText(false));
            Assert.Equal(before.CpuRuntimePresent, available.CpuRuntimePresent);
            Assert.Equal(before.ChatModelPresent, available.ChatModelPresent);
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class UnixFixtureTheoryAttribute : TheoryAttribute
    {
        public UnixFixtureTheoryAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Requires a symlink fixture; native Windows reparse acceptance is separate.";
        }
    }

    private static void AssertKeywordGuidance(string text, bool italian)
    {
        Assert.Contains(italian ? "usa Esatta o Parole" : "use Exact or Words", text, StringComparison.Ordinal);
        Assert.Contains(italian ? "cartelle già indicizzate" : "already indexed folders", text, StringComparison.Ordinal);
        Assert.Contains(italian ? "non serve un modello Chat" : "no Chat model is needed", text, StringComparison.Ordinal);
    }

    private static string SemanticFilesNotNeeded(bool italian) =>
        italian ? "non richiedono i file per la ricerca semantica" : "do not need the missing semantic-search files";
}
