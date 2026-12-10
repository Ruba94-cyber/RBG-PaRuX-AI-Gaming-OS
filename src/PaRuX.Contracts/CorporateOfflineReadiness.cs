using System.Text;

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
    public bool PinnedChatModelUnavailable { get; init; }
    public bool StarterModelLocationUnconfirmed { get; init; }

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
        if (PinnedChatModelUnavailable)
            chatGuidance = (CpuRuntimePresent, italian) switch
            {
                (true, true) => " Il modello Chat del pacchetto è mancante, incompleto o illeggibile. Nel catalogo modelli scegli esplicitamente un GGUF locale oppure ripristina quello del pacchetto autorizzato.",
                (true, false) => " The packaged Chat model is missing, incomplete, or unreadable. In Model Hub, explicitly choose a local GGUF or restore the one from the approved package.",
                (false, true) => " Ripristina il motore CPU dal pacchetto autorizzato. Il modello Chat del pacchetto è mancante, incompleto o illeggibile: ripristinalo oppure scegli esplicitamente un GGUF locale nel catalogo modelli.",
                _ => " Restore the CPU engine from the approved package. The packaged Chat model is missing, incomplete, or unreadable: restore it or explicitly choose a local GGUF in Model Hub."
            };
        if (StarterModelLocationUnconfirmed)
            chatGuidance = italian
                ? " Non è stato possibile verificare la cartella dei modelli del pacchetto. Ripristina il pacchetto autorizzato in una cartella accessibile non reindirizzata."
                : " The packaged model folder could not be verified. Restore the approved package in an accessible, non-redirected folder.";
        string chatModelState = StarterModelLocationUnconfirmed
            ? (italian ? "NON CONFERMATO" : "UNCONFIRMED")
            : Mark(ChatModelPresent, italian);
        string searchGuidance = italian
            ? " In Ricerca documenti, usa Esatta o Parole nelle cartelle già indicizzate: non serve un modello Chat."
            : " In Document Search, use Exact or Words in already indexed folders: no Chat model is needed.";
        if (!hasSemanticSearchFiles)
            searchGuidance += italian
                ? " Queste modalità non richiedono i file per la ricerca semantica."
                : " These modes do not need the missing semantic-search files.";

        if (italian)
            return "Verifica locale (solo file, non prova di funzionamento): motore CPU "
                + Mark(CpuRuntimePresent, true) + " · modello Chat " + chatModelState
                + " · ricerca semantica documenti " + embeddingState
                + " · reranker " + rerankerState + "." + chatGuidance + searchGuidance;
        return "Offline file check (not a functional test): CPU engine "
            + Mark(CpuRuntimePresent, false) + " · Chat model " + chatModelState
            + " · document semantic search " + embeddingState
            + " · reranker " + rerankerState + "." + chatGuidance + searchGuidance;
    }

    public static CorporateOfflineReadiness Inspect(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            return new(false, false, false, false, null);
        try
        {
            dataRoot = Path.GetFullPath(dataRoot);
            var rootStatus = InspectDirectoryChain(dataRoot);
            if (rootStatus != DirectoryObservation.Ordinary)
                return new(false, false, false, false, null)
                {
                    StarterModelLocationUnconfirmed = rootStatus == DirectoryObservation.Unconfirmed
                };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return new(false, false, false, false, null) { StarterModelLocationUnconfirmed = true };
        }

        var (candidate, pinnedUnavailable, modelLocationUnconfirmed) =
            ObserveChatModelCandidate(Path.Combine(dataRoot, "models"));
        string? selected = Path.GetFileName(candidate);

        try
        {
            string runtimeRoot = Path.Combine(dataRoot, "LocalAI", "runtime");
            const string cpuExecutable = "llama-server.exe";
            string? selectedCpuRuntime = BundledCpuRuntimeSelection.FindDirectory(runtimeRoot, cpuExecutable);
            // Judge the selected bundle, never an older build that Core would not pick.
            bool cpu = selectedCpuRuntime != null && Nonempty(Path.Combine(selectedCpuRuntime, cpuExecutable), 4096);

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
            return new(cpu, selected != null, embeddings, reranker, selected, e5Present, mmarcoPresent)
            {
                PinnedChatModelUnavailable = pinnedUnavailable,
                StarterModelLocationUnconfirmed = modelLocationUnconfirmed
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // Unreadable runtime metadata cannot attest runtime readiness, and
            // does not replace the independent observation of the Chat model.
            return new(false, selected != null, false, false, selected)
            {
                PinnedChatModelUnavailable = pinnedUnavailable,
                StarterModelLocationUnconfirmed = modelLocationUnconfirmed
            };
        }
    }

    private static bool Nonempty(string path, long minimumBytes)
    {
        try { return File.Exists(path) && new FileInfo(path).Length >= minimumBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A bounded file plausibility check, shared by first-run guidance and Core.
    /// A named package default that is absent or unusable never silently becomes another model.
    /// Only the established unpinned legacy search skips incomplete candidates.</summary>
    public static (string? Candidate, bool PinnedUnavailable) FindChatModelCandidate(string modelsDirectory)
    {
        var (candidate, pinnedUnavailable, _) = ObserveChatModelCandidate(modelsDirectory);
        return (candidate, pinnedUnavailable);
    }

    private static (string? Candidate, bool PinnedUnavailable, bool LocationUnconfirmed)
        ObserveChatModelCandidate(string modelsDirectory)
    {
        try
        {
            modelsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsDirectory));
            var location = InspectDirectoryChain(modelsDirectory);
            if (location != DirectoryObservation.Ordinary)
                return (null, false, location == DirectoryObservation.Unconfirmed);

            string marker = Path.Combine(modelsDirectory, ".corporate-default-model");
            var (present, name) = ReadStarterMarker(marker);
            if (present)
            {
                if (!SafeGgufName(name)) return (null, true, false);
                string pinned = Path.Combine(modelsDirectory, name!);
                return PlausibleGguf(pinned) ? (pinned, false, false) : (null, true, false);
            }

            return (Directory.EnumerateFiles(modelsDirectory, "*.gguf", SearchOption.TopDirectoryOnly)
                .Where(path => SafeGgufName(Path.GetFileName(path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault(PlausibleGguf), false, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, false, true);
        }
    }

    private enum DirectoryObservation { Missing, Ordinary, Unconfirmed }

    private const FileAttributes RedirectedOrDevice = FileAttributes.ReparsePoint | FileAttributes.Device;

    private static DirectoryObservation InspectDirectoryChain(string fullPath)
    {
        var chain = new Stack<string>();
        for (string? directory = Path.TrimEndingDirectorySeparator(fullPath);
            directory != null;
            directory = Path.GetDirectoryName(directory))
            chain.Push(directory);

        // Inspect ancestors before descendants so an observed redirect is never
        // traversed to check a marker or read model bytes. This is not a handle
        // lease and does not prove identity across names changing concurrently.
        while (chain.TryPop(out string? directory))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (FileNotFoundException) { return DirectoryObservation.Missing; }
            catch (DirectoryNotFoundException) { return DirectoryObservation.Missing; }
            if ((attributes & RedirectedOrDevice) != 0 ||
                (attributes & FileAttributes.Directory) == 0)
                return DirectoryObservation.Unconfirmed;
        }

        return DirectoryObservation.Ordinary;
    }

    private static (bool Present, string? Name) ReadStarterMarker(string marker)
    {
        try
        {
            const int MaxMarkerBytes = 4096;
            // Only a missing marker permits discovery. A bad marker cannot turn an
            // explicitly pinned package into an unpinned legacy installation.
            FileAttributes attributes;
            try { attributes = File.GetAttributes(marker); }
            catch (FileNotFoundException) { return (false, null); }
            if ((attributes & (FileAttributes.Directory | RedirectedOrDevice)) != 0)
                return (true, null);

            using var stream = File.OpenRead(marker);
            byte[] buffer = new byte[MaxMarkerBytes + 1];
            int length = stream.ReadAtLeast(buffer, buffer.Length, false);
            if (length > MaxMarkerBytes) return (true, null);
            ReadOnlySpan<byte> bytes = buffer.AsSpan(0, length);
            // Do not decode corrupted bytes into a different filename. Keep the
            // established BOM formats; UTF-32 must win over the UTF-16 prefix.
            foreach (Encoding encoding in StarterMarkerBomEncodings)
            {
                if (bytes.StartsWith(encoding.Preamble))
                    return (true, NormalizeStarterMarker(encoding.GetString(bytes[encoding.Preamble.Length..])));
            }
            return (true, NormalizeStarterMarker(StarterMarkerUtf8.GetString(bytes)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return (true, null);
        }
    }

    private static readonly Encoding StarterMarkerUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding[] StarterMarkerBomEncodings =
    [
        new UTF32Encoding(false, true, true),
        new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true),
        new UnicodeEncoding(true, true, true),
        new UTF8Encoding(true, true),
    ];

    private static string NormalizeStarterMarker(string name) => name.Trim().Trim('\uFEFF');

    private static bool SafeGgufName(string? name) =>
        CorporateModelImportPolicy.IsAcceptableModel(name, 65536)
        && name != null
        && name.Equals(name.Trim(), StringComparison.Ordinal)
        && !name.Any(c => c is '/' or '\\' or ':' || char.IsControl(c));

    private static bool PlausibleGguf(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | RedirectedOrDevice)) != 0)
                return false;
            return Nonempty(path, 65536) && CorporateModelImportPolicy.HasGgufHeader(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
