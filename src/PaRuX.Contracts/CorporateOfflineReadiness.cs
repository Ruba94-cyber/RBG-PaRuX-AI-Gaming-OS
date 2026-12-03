namespace PaRuX.Contracts;

/// <summary>
/// Cheap, offline, read-only packaging preflight for Corporate Lite. This is intentionally
/// NOT a native llama.cpp / ONNX load or a proof of RAG quality. Never scans user documents,
/// tries the network or starts a runtime. A separate live acceptance test is still required.
/// </summary>
public sealed record CorporateOfflineReadiness(
    bool CpuRuntimePresent, bool ChatModelPresent, bool EmbeddingPresent,
    bool RerankerPresent, string? StarterModelName,
    bool MultilingualEmbeddingPresent = false,
    bool MultilingualRerankerPresent = false)
{
    public bool HasChatAssets => CpuRuntimePresent && ChatModelPresent;
    public bool HasDocumentAssets => HasChatAssets && (EmbeddingPresent || MultilingualEmbeddingPresent);

    public string ToStatusText(bool italian)
    {
        static string Mark(bool found, bool italian) => found
            ? (italian ? "presente" : "present")
            : (italian ? "MANCANTE" : "MISSING");

        string embeddingState = MultilingualEmbeddingPresent
            ? (italian
                ? "presente (multilingue E5" + (EmbeddingPresent ? " + MiniLM)" : ")")
                : "present (multilingual E5" + (EmbeddingPresent ? " + MiniLM)" : ")"))
            : EmbeddingPresent
                ? (italian ? "presente (MiniLM)" : "present (MiniLM)")
                : (italian ? "MANCANTE" : "MISSING");

        string rerankerState = MultilingualRerankerPresent
            ? (italian
                ? "presente (multilingue mmarco" + (RerankerPresent ? " + fallback)" : ")")
                : "present (multilingual mmarco" + (RerankerPresent ? " + fallback)" : ")"))
            : Mark(RerankerPresent, italian);

        bool hasSemanticSearchFiles = EmbeddingPresent || MultilingualEmbeddingPresent;
        string chatGuidance = (CpuRuntimePresent, ChatModelPresent, italian) switch
        {
            (false, false, true) => " Per la Chat, ripristina il motore CPU dal pacchetto autorizzato e importa un modello GGUF locale.",
            (false, false, false) => " For Chat, restore the CPU engine from the approved package and import a local GGUF model.",
            (false, true, true) => " Per la Chat, ripristina il motore CPU dal pacchetto autorizzato.",
            (false, true, false) => " For Chat, restore the CPU engine from the approved package.",
            (true, false, true) => " Per la Chat, importa un modello GGUF locale dal catalogo modelli.",
            (true, false, false) => " For Chat, import a local GGUF model from Model Hub.",
            _ => string.Empty
        };
        string searchGuidance = italian
            ? " In Ricerca documenti, usa Esatta o Parole nelle cartelle già indicizzate: non serve un modello Chat."
            : " In Document Search, use Exact or Words in already indexed folders: no Chat model is needed.";
        if (!hasSemanticSearchFiles)
            searchGuidance += italian
                ? " Queste modalità non richiedono i file per la ricerca semantica."
                : " These modes do not need the missing semantic-search files.";

        if (italian)
            return "Verifica locale (solo file, non prova di funzionamento): motore CPU "
                + Mark(CpuRuntimePresent, true) + " · modello Chat " + Mark(ChatModelPresent, true)
                + " · ricerca semantica documenti " + embeddingState
                + " · reranker " + rerankerState + "." + chatGuidance + searchGuidance;
        return "Offline file check (not a functional test): CPU engine "
            + Mark(CpuRuntimePresent, false) + " · Chat model " + Mark(ChatModelPresent, false)
            + " · document semantic search " + embeddingState
            + " · reranker " + rerankerState + "." + chatGuidance + searchGuidance;
    }

    public static CorporateOfflineReadiness Inspect(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            return new(false, false, false, false, null);
        try
        {
            string runtimeRoot = Path.Combine(dataRoot, "LocalAI", "runtime");
            bool cpu = Directory.Exists(runtimeRoot) && Directory
                .EnumerateDirectories(runtimeRoot, "llama.cpp-*-cpu", SearchOption.TopDirectoryOnly)
                .Any(dir => Nonempty(Path.Combine(dir, "llama-server.exe"), 4096));

            string models = Path.Combine(dataRoot, "models");
            string? selected = null;
            if (Directory.Exists(models))
            {
                string marker = Path.Combine(models, ".corporate-default-model");
                if (File.Exists(marker) && new FileInfo(marker).Length <= 4096)
                {
                    string name = File.ReadAllText(marker).Trim().Trim('\uFEFF');
                    if (SafeGgufName(name))
                    {
                        string candidate = Path.Combine(models, name);
                        if (PlausibleGguf(candidate)) selected = name;
                    }
                }
                if (selected == null)
                {
                    selected = Directory.EnumerateFiles(models, "*.gguf", SearchOption.TopDirectoryOnly)
                        .Where(f => SafeGgufName(Path.GetFileName(f)) && PlausibleGguf(f))
                        .Select(Path.GetFileName).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                }
            }

            string embed = Path.Combine(dataRoot, "ai-runtimes", "embeddings");
            bool embeddings = Nonempty(Path.Combine(embed, "model.onnx"), 100_000)
                && Nonempty(Path.Combine(embed, "vocab.txt"), 1_000)
                && Nonempty(Path.Combine(embed, "config.json"), 1)
                && Nonempty(Path.Combine(embed, "tokenizer_config.json"), 1);
            string rerank = Path.Combine(dataRoot, "ai-runtimes", "reranker");
            bool reranker = Nonempty(Path.Combine(rerank, "model.onnx"), 100_000)
                && Nonempty(Path.Combine(rerank, "vocab.txt"), 1_000);
            string e5 = Path.Combine(dataRoot, "ai-runtimes", "embeddings-e5");
            bool e5Present = Nonempty(Path.Combine(e5, "model.onnx"), 100_000)
                && Nonempty(Path.Combine(e5, "tokenizer.json"), 1_000);
            string mmarco = Path.Combine(dataRoot, "ai-runtimes", "rerank-mmarco");
            bool mmarcoPresent = Nonempty(Path.Combine(mmarco, "model.onnx"), 100_000)
                && Nonempty(Path.Combine(mmarco, "tokenizer.json"), 1_000);
            return new(cpu, selected != null, embeddings, reranker, selected, e5Present, mmarcoPresent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // An unreadable package is not ready. No exception should crash the first screen.
            return new(false, false, false, false, null);
        }
    }

    private static bool Nonempty(string path, long minimumBytes)
    {
        try { return File.Exists(path) && new FileInfo(path).Length >= minimumBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool SafeGgufName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name == Path.GetFileName(name)
        && !name.Contains('/') && !name.Contains('\\')
        && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("projector", StringComparison.OrdinalIgnoreCase);

    private static bool PlausibleGguf(string path) =>
        Nonempty(path, 65536) && CorporateModelImportPolicy.HasGgufHeader(path);
}
