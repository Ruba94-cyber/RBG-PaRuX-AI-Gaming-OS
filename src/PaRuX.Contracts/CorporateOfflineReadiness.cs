using System.Text;

namespace PaRuX.Contracts;

internal enum LegacyStarterInventory { Ordinary, LimitExceeded, AmbiguousNames }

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
    public CorporateCpuBundleState? CpuBundleState { get; init; }
    internal LegacyStarterInventory LegacyChatInventory { get; init; }
    internal const int MaximumLegacyStarterCandidates = 512;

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
        if (LegacyChatInventory != LegacyStarterInventory.Ordinary)
        {
            chatGuidance = (LegacyChatInventory, italian) switch
            {
                (LegacyStarterInventory.LimitExceeded, true) =>
                    " La cartella contiene troppi candidati GGUF per una scelta automatica. Nel catalogo modelli scegli esplicitamente un GGUF locale approvato.",
                (LegacyStarterInventory.LimitExceeded, false) =>
                    " There are too many GGUF candidates for automatic selection. In Model Hub, explicitly choose an approved local GGUF.",
                (_, true) =>
                    " Non è stato possibile scegliere automaticamente per la presenza di nomi di file equivalenti in Windows. Nel catalogo modelli scegli esplicitamente un GGUF locale approvato.",
                _ =>
                    " Automatic selection could not be verified because file names collide on Windows. In Model Hub, explicitly choose an approved local GGUF."
            };
            if (!CpuRuntimePresent && (CpuBundleState is null or CorporateCpuBundleState.Missing))
                chatGuidance += italian ? " Ripristina anche il motore CPU dal pacchetto autorizzato."
                    : " Also restore the CPU engine from the approved package.";
        }
        string chatModelState = StarterModelLocationUnconfirmed || LegacyChatInventory != LegacyStarterInventory.Ordinary
            ? (italian ? "NON CONFERMATO" : "UNCONFIRMED")
            : Mark(ChatModelPresent, italian);
        string cpuState = CpuBundleState switch
        {
            CorporateCpuBundleState.Incomplete => italian ? "INCOMPLETO" : "INCOMPLETE",
            CorporateCpuBundleState.Unconfirmed => italian ? "NON CONFERMATO" : "UNCONFIRMED",
            _ => Mark(CpuRuntimePresent, italian)
        };
        string cpuGuidance = CpuBundleState is CorporateCpuBundleState.Incomplete or CorporateCpuBundleState.Unconfirmed
            ? (italian
                ? " Ripristina il motore CPU dal pacchetto autorizzato in una cartella locale accessibile e non reindirizzata. Una versione precedente non viene scelta automaticamente."
                : " Restore the CPU engine from the approved package in an accessible, non-redirected local folder. An older build is not selected automatically.")
            : string.Empty;
        string searchGuidance = italian
            ? " In Ricerca documenti, usa Esatta o Parole nelle cartelle già indicizzate: non serve un modello Chat."
            : " In Document Search, use Exact or Words in already indexed folders: no Chat model is needed.";
        if (!hasSemanticSearchFiles)
            searchGuidance += italian
                ? " Queste modalità non richiedono i file per la ricerca semantica."
                : " These modes do not need the missing semantic-search files.";

        if (italian)
            return "Verifica locale (solo file, non prova di funzionamento): motore CPU "
                + cpuState + " · modello Chat " + chatModelState
                + " · ricerca semantica documenti " + embeddingState
                + " · reranker " + rerankerState + "." + chatGuidance + cpuGuidance + searchGuidance;
        return "Offline file check (not a functional test): CPU engine "
            + cpuState + " · Chat model " + chatModelState
            + " · document semantic search " + embeddingState
            + " · reranker " + rerankerState + "." + chatGuidance + cpuGuidance + searchGuidance;
    }

    public static CorporateOfflineReadiness Inspect(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            return new(false, false, false, false, null);
        try
        {
            dataRoot = Path.GetFullPath(dataRoot);
            var rootStatus = CorporatePackagePathObservation.InspectDirectoryChain(dataRoot);
            if (rootStatus != DirectoryObservation.Ordinary)
                return new(false, false, false, false, null)
                {
                    StarterModelLocationUnconfirmed = rootStatus == DirectoryObservation.Unconfirmed,
                    CpuBundleState = rootStatus == DirectoryObservation.Unconfirmed
                        ? CorporateCpuBundleState.Unconfirmed : CorporateCpuBundleState.Missing
                };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return new(false, false, false, false, null)
            {
                StarterModelLocationUnconfirmed = true,
                CpuBundleState = CorporateCpuBundleState.Unconfirmed
            };
        }

        StarterCandidate chat = ObserveChatModelCandidate(Path.Combine(dataRoot, "models"));
        string? selected = Path.GetFileName(chat.Candidate);

        var cpu = BundledCpuRuntimeSelection.ObserveCorporate(
            Path.Combine(dataRoot, "LocalAI", "runtime"), "llama-server.exe");
        string retrievalRoot = Path.Combine(dataRoot, "ai-runtimes");
        bool embeddings = HasRetrievalBundle(Path.Combine(retrievalRoot, "embeddings"),
            ("model.onnx", 100_000), ("vocab.txt", 1_000), ("config.json", 1), ("tokenizer_config.json", 1));
        bool reranker = HasRetrievalBundle(Path.Combine(retrievalRoot, "reranker"),
            ("model.onnx", 100_000), ("vocab.txt", 1_000));
        bool e5Present = HasRetrievalBundle(Path.Combine(retrievalRoot, "embeddings-e5"),
            ("model.onnx", 100_000), ("tokenizer.json", 1_000));
        bool mmarcoPresent = HasRetrievalBundle(Path.Combine(retrievalRoot, "rerank-mmarco"),
            ("model.onnx", 100_000), ("tokenizer.json", 1_000));
        return new(cpu.Directory != null, selected != null, embeddings, reranker, selected, e5Present, mmarcoPresent)
        {
            PinnedChatModelUnavailable = chat.PinnedUnavailable,
            StarterModelLocationUnconfirmed = chat.LocationUnconfirmed,
            LegacyChatInventory = chat.LegacyInventory,
            CpuBundleState = cpu.State
        };
    }

    private static bool HasRetrievalBundle(string directory, params (string Leaf, long MinimumBytes)[] leaves)
    {
        try
        {
            if (CorporatePackagePathObservation.InspectDirectoryChain(directory) != DirectoryObservation.Ordinary)
                return false;
            foreach (var (leaf, minimumBytes) in leaves)
            {
                var file = new FileInfo(Path.Combine(directory, leaf));
                // Observe metadata only; do not follow a redirection to treat external
                // content as packaged assets. This does not hold a filesystem lease.
                const FileAttributes unsupported = FileAttributes.Directory
                    | CorporatePackagePathObservation.UnavailableLocalPath;
                if ((file.Attributes & unsupported) != 0 || file.Length < minimumBytes)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // An unconfirmed bundle cannot erase an independent bundle observation.
            return false;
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
        StarterCandidate result = ObserveChatModelCandidate(modelsDirectory);
        return (result.Candidate, result.PinnedUnavailable);
    }

    internal readonly record struct StarterCandidate(string? Candidate, bool PinnedUnavailable, bool LocationUnconfirmed,
        LegacyStarterInventory LegacyInventory = LegacyStarterInventory.Ordinary);

    internal static StarterCandidate ObserveChatModelCandidate(string modelsDirectory,
        Func<string, FileAttributes>? readAttributes = null,
        Func<string, IEnumerable<string>>? enumerateLegacy = null)
    {
        readAttributes ??= File.GetAttributes;
        try
        {
            modelsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelsDirectory));
            var location = CorporatePackagePathObservation.InspectDirectoryChain(modelsDirectory, readAttributes);
            if (location != DirectoryObservation.Ordinary)
                return new(null, false, location == DirectoryObservation.Unconfirmed);

            string marker = Path.Combine(modelsDirectory, ".corporate-default-model");
            var (present, name) = ReadStarterMarker(marker, readAttributes);
            if (present)
            {
                if (!SafeGgufName(name)) return new(null, true, false);
                string pinned = Path.Combine(modelsDirectory, name!);
                return PlausibleGguf(pinned, readAttributes) ? new(pinned, false, false) : new(null, true, false);
            }

            IEnumerable<string> legacy = enumerateLegacy is null
                ? Directory.EnumerateFiles(modelsDirectory, "*.gguf", SearchOption.TopDirectoryOnly)
                : enumerateLegacy(modelsDirectory);
            string[] candidates = legacy.Take(MaximumLegacyStarterCandidates + 1).ToArray();
            if (candidates.Length > MaximumLegacyStarterCandidates)
                return new(null, false, false, LegacyStarterInventory.LimitExceeded);

            // Apply Windows filename equivalence to the observed names. A
            // competing case spelling is not another automatic model choice.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in candidates)
            {
                string leaf = Path.GetFileName(path);
                if (SafeGgufName(leaf) && !seen.Add(leaf)) ambiguous.Add(leaf);
            }
            string? winner = candidates.Where(path =>
                    SafeGgufName(Path.GetFileName(path)) && !ambiguous.Contains(Path.GetFileName(path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(path => PlausibleGguf(path, readAttributes));
            return new(winner, false, false, winner is null && ambiguous.Count != 0
                ? LegacyStarterInventory.AmbiguousNames : LegacyStarterInventory.Ordinary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(null, false, true);
        }
    }

    private static (bool Present, string? Name) ReadStarterMarker(string marker, Func<string, FileAttributes> readAttributes)
    {
        try
        {
            const int MaxMarkerBytes = 4096;
            // Only a missing marker permits discovery. A bad marker cannot turn an
            // explicitly pinned package into an unpinned legacy installation.
            FileAttributes attributes;
            try { attributes = readAttributes(marker); }
            catch (FileNotFoundException) { return (false, null); }
            if ((attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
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

    private static bool PlausibleGguf(string path, Func<string, FileAttributes> readAttributes)
    {
        try
        {
            if ((readAttributes(path) & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
                return false;
            return Nonempty(path, 65536) && CorporateModelImportPolicy.HasGgufHeader(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
