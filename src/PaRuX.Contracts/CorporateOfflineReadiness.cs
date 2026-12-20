using System.Text;

namespace PaRuX.Contracts;

internal enum LegacyStarterInventory { Ordinary, LimitExceeded, AmbiguousNames, UnconfirmedFiles }
internal enum RetrievalAssetObservation { Missing, Present, Incomplete, Unconfirmed }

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
    internal RetrievalAssetObservation MiniLmAssets { get; init; }
    internal RetrievalAssetObservation E5Assets { get; init; }
    internal RetrievalAssetObservation FallbackRerankerAssets { get; init; }
    internal RetrievalAssetObservation MmarcoAssets { get; init; }
    private enum ChatFileObservation { NotUsable, Plausible, Unconfirmed }
    internal const int MaximumLegacyStarterCandidates = 512;
    internal const int MinimumMiniLmModelBytes = 100_000;

    public bool HasChatAssets => CpuRuntimePresent && ChatModelPresent;
    public bool HasDocumentAssets => HasChatAssets && (EmbeddingPresent || MultilingualEmbeddingPresent);

    public string ToStatusText(bool italian)
    {
        static string Mark(bool found, bool italian) => found
            ? (italian ? "presente" : "present")
            : (italian ? "MANCANTE" : "MISSING");

        static string AssetState(RetrievalAssetObservation state, bool it) => state switch
        {
            RetrievalAssetObservation.Unconfirmed => it ? "NON CONFERMATO" : "UNCONFIRMED",
            RetrievalAssetObservation.Incomplete => it ? "INCOMPLETO" : "INCOMPLETE",
            _ => Mark(false, it)
        };

        string DescribeRetrieval(bool fallback, bool multilingual, RetrievalAssetObservation fallbackState,
            RetrievalAssetObservation multilingualState, string fallbackName, string? fallbackLabel, string multilingualName,
            string multilingualLabel)
        {
            // Keep a positively observed alternative visible. Never turn its presence into
            // a claim that the other bundle was present or even readable.
            if (multilingual || fallback)
            {
                string positive = multilingual
                    ? Mark(true, italian) + " (" + multilingualLabel + (fallback ? " + " + fallbackName : "") + ")"
                    : Mark(true, italian) + (fallbackLabel is null ? "" : " (" + fallbackLabel + ")");
                var other = multilingual ? fallbackState : multilingualState;
                return (multilingual && fallback) || other == RetrievalAssetObservation.Missing
                    ? positive : positive + "; " + (multilingual ? fallbackName : multilingualName) + " " + AssetState(other, italian);
            }

            var overall = fallbackState == RetrievalAssetObservation.Unconfirmed || multilingualState == RetrievalAssetObservation.Unconfirmed
                ? RetrievalAssetObservation.Unconfirmed
                : fallbackState == RetrievalAssetObservation.Incomplete || multilingualState == RetrievalAssetObservation.Incomplete
                    ? RetrievalAssetObservation.Incomplete : RetrievalAssetObservation.Missing;
            string headline = AssetState(overall, italian);
            return fallbackState == multilingualState ? headline : headline + " (" +
                fallbackName + ": " + AssetState(fallbackState, italian) + "; " +
                multilingualName + ": " + AssetState(multilingualState, italian) + ")";
        }

        string embeddingState = DescribeRetrieval(EmbeddingPresent, MultilingualEmbeddingPresent, MiniLmAssets,
            E5Assets, "MiniLM", "MiniLM", "E5", italian ? "multilingue E5" : "multilingual E5");
        string rerankerState = DescribeRetrieval(RerankerPresent, MultilingualRerankerPresent, FallbackRerankerAssets,
            MmarcoAssets, "fallback", null, "mmarco", italian ? "multilingue mmarco" : "multilingual mmarco");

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
                (LegacyStarterInventory.UnconfirmedFiles, true) =>
                    " Alcuni file GGUF locali non sono verificabili. Nel catalogo modelli scegli un GGUF locale approvato e accessibile.",
                (LegacyStarterInventory.UnconfirmedFiles, false) =>
                    " Some local GGUF files could not be verified. In Model Hub, choose an accessible, approved local GGUF.",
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
            searchGuidance += MiniLmAssets == RetrievalAssetObservation.Missing && E5Assets == RetrievalAssetObservation.Missing
                ? (italian
                    ? " Queste modalità non richiedono i file per la ricerca semantica."
                    : " These modes do not need the missing semantic-search files.")
                : (italian
                    ? " Queste modalità non dipendono dai pacchetti di ricerca semantica."
                    : " These modes do not depend on the semantic-search bundles.");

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

    public static CorporateOfflineReadiness Inspect(string? dataRoot) =>
        Inspect(dataRoot, File.GetAttributes, path => new FileInfo(path).Length,
            observeCpu: runtime => BundledCpuRuntimeSelection.ObserveCorporate(runtime, "llama-server.exe"));

    internal static CorporateOfflineReadiness Inspect(string? dataRoot,
        Func<string, FileAttributes> readAttributes, Func<string, long> readLength,
        Func<string, DriveType>? readDriveType = null,
        Func<string, CorporateCpuBundleObservation>? observeCpu = null)
    {
        static CorporateOfflineReadiness UnconfirmedRoot() =>
            new(false, false, false, false, null)
            {
                StarterModelLocationUnconfirmed = true,
                CpuBundleState = CorporateCpuBundleState.Unconfirmed,
                MiniLmAssets = RetrievalAssetObservation.Unconfirmed,
                E5Assets = RetrievalAssetObservation.Unconfirmed,
                FallbackRerankerAssets = RetrievalAssetObservation.Unconfirmed,
                MmarcoAssets = RetrievalAssetObservation.Unconfirmed
            };
        if (string.IsNullOrWhiteSpace(dataRoot)) return UnconfirmedRoot();
        try
        {
            dataRoot = CorporateModelImportPolicy.GetApprovedLocalPath(dataRoot, readDriveType);
            if (dataRoot is null) return UnconfirmedRoot();
            var rootStatus = CorporatePackagePathObservation.InspectDirectoryChain(dataRoot, readAttributes);
            if (rootStatus == DirectoryObservation.Unconfirmed) return UnconfirmedRoot();
            if (rootStatus == DirectoryObservation.Missing)
                return new(false, false, false, false, null) { CpuBundleState = CorporateCpuBundleState.Missing };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return UnconfirmedRoot();
        }

        StarterCandidate chat = ObserveChatModelCandidate(Path.Combine(dataRoot, "models"), readAttributes, readDriveType: readDriveType);
        string? selected = Path.GetFileName(chat.Candidate);

        string runtimeDirectory = Path.Combine(dataRoot, "LocalAI", "runtime");
        var cpu = observeCpu is null
            ? BundledCpuRuntimeSelection.ObserveCorporate(runtimeDirectory, "llama-server.exe", readAttributes)
            : observeCpu(runtimeDirectory);
        string retrievalRoot = Path.Combine(dataRoot, "ai-runtimes");
        var embeddings = ObserveRetrievalBundle(Path.Combine(retrievalRoot, "embeddings"), readAttributes, readLength,
            ("model.onnx", MinimumMiniLmModelBytes), ("vocab.txt", 1_000), ("config.json", 1), ("tokenizer_config.json", 1));
        var reranker = ObserveRetrievalBundle(Path.Combine(retrievalRoot, "reranker"), readAttributes, readLength,
            ("model.onnx", 100_000), ("vocab.txt", 1_000));
        var e5 = ObserveRetrievalBundle(Path.Combine(retrievalRoot, "embeddings-e5"), readAttributes, readLength,
            ("model.onnx", 100_000), ("tokenizer.json", 1_000));
        var mmarco = ObserveRetrievalBundle(Path.Combine(retrievalRoot, "rerank-mmarco"), readAttributes, readLength,
            ("model.onnx", 100_000), ("tokenizer.json", 1_000));
        return new(cpu.Directory != null, selected != null, embeddings == RetrievalAssetObservation.Present,
            reranker == RetrievalAssetObservation.Present, selected, e5 == RetrievalAssetObservation.Present,
            mmarco == RetrievalAssetObservation.Present)
        {
            PinnedChatModelUnavailable = chat.PinnedUnavailable,
            StarterModelLocationUnconfirmed = chat.LocationUnconfirmed,
            LegacyChatInventory = chat.LegacyInventory,
            CpuBundleState = cpu.State,
            MiniLmAssets = embeddings,
            E5Assets = e5,
            FallbackRerankerAssets = reranker,
            MmarcoAssets = mmarco
        };
    }

    private static RetrievalAssetObservation ObserveRetrievalBundle(string directory,
        Func<string, FileAttributes> readAttributes, Func<string, long> readLength,
        params (string Leaf, long MinimumBytes)[] leaves)
    {
        try
        {
            var location = CorporatePackagePathObservation.InspectDirectoryChain(directory, readAttributes);
            if (location == DirectoryObservation.Missing) return RetrievalAssetObservation.Missing;
            if (location != DirectoryObservation.Ordinary) return RetrievalAssetObservation.Unconfirmed;

            bool incomplete = false;
            foreach (var (leaf, minimumBytes) in leaves)
            {
                string path = Path.Combine(directory, leaf);
                FileAttributes attributes;
                try { attributes = readAttributes(path); }
                catch (FileNotFoundException) { incomplete = true; continue; }

                // Do not traverse or verify the length of redirected/offline entries.
                if ((attributes & CorporatePackagePathObservation.UnavailableLocalPath) != 0)
                    return RetrievalAssetObservation.Unconfirmed;
                if ((attributes & FileAttributes.Directory) != 0 || readLength(path) < minimumBytes)
                    incomplete = true;
            }
            return incomplete ? RetrievalAssetObservation.Incomplete : RetrievalAssetObservation.Present;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // A read error (including a file disappearing after attributes) is not an
            // ordinary missing observation and cannot erase independent alternatives.
            return RetrievalAssetObservation.Unconfirmed;
        }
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
        Func<string, IEnumerable<string>>? enumerateLegacy = null,
        Func<string, DriveType>? readDriveType = null)
    {
        readAttributes ??= File.GetAttributes;
        try
        {
            string? localDirectory = CorporateModelImportPolicy.GetApprovedLocalPath(modelsDirectory, readDriveType);
            if (localDirectory is null) return new(null, false, true);
            modelsDirectory = Path.TrimEndingDirectorySeparator(localDirectory);
            var location = CorporatePackagePathObservation.InspectDirectoryChain(modelsDirectory, readAttributes);
            if (location != DirectoryObservation.Ordinary)
                return new(null, false, location == DirectoryObservation.Unconfirmed);

            string marker = Path.Combine(modelsDirectory, ".corporate-default-model");
            var (present, name) = ReadStarterMarker(marker, readAttributes);
            if (present)
            {
                if (!SafeGgufName(name)) return new(null, true, false);
                string pinned = Path.Combine(modelsDirectory, name!);
                return ObserveGguf(pinned, readAttributes) == ChatFileObservation.Plausible
                    ? new(pinned, false, false) : new(null, true, false);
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
            bool unconfirmed = false;
            foreach (string path in candidates.Where(path =>
                    SafeGgufName(Path.GetFileName(path)) && !ambiguous.Contains(Path.GetFileName(path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                ChatFileObservation observation = ObserveGguf(path, readAttributes);
                if (observation == ChatFileObservation.Plausible) return new(path, false, false);
                unconfirmed |= observation == ChatFileObservation.Unconfirmed;
            }
            // An inaccessible candidate is not an authoritative empty inventory.
            return new(null, false, false, ambiguous.Count != 0 ? LegacyStarterInventory.AmbiguousNames
                : unconfirmed ? LegacyStarterInventory.UnconfirmedFiles : LegacyStarterInventory.Ordinary);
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

    private static ChatFileObservation ObserveGguf(string path, Func<string, FileAttributes> readAttributes)
    {
        try
        {
            FileAttributes attributes = readAttributes(path);
            if ((attributes & CorporatePackagePathObservation.UnavailableLocalPath) != 0)
                return ChatFileObservation.Unconfirmed;
            if ((attributes & FileAttributes.Directory) != 0)
                return ChatFileObservation.NotUsable;

            // Require minimum length and the signature from one bounded open
            // observation. This is still plausibility, not a loaded model.
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan);
            if (stream.Length < 65536) return ChatFileObservation.NotUsable;
            Span<byte> header = stackalloc byte[4];
            return stream.ReadAtLeast(header, header.Length, false) != header.Length
                ? ChatFileObservation.Unconfirmed
                : header.SequenceEqual("GGUF"u8) ? ChatFileObservation.Plausible : ChatFileObservation.NotUsable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ChatFileObservation.Unconfirmed;
        }
    }
}
