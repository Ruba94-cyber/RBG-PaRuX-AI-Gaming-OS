using System.Diagnostics;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

internal sealed record ReviewedLocalChatModel(string FileName, long SizeBytes, DateTime LastWriteUtc);
internal sealed class ReviewedLocalChatModelChangedException : IOException { }

/// <summary>
/// Core-owned interactive Chat model preference. Windows and Android therefore share one durable
/// choice: AUTO with an intelligence profile, or an exact managed-model lock. The versioned
/// settings.json mirror is the restore-authoritative copy; the sidecar remains a runtime-compatible
/// cache. Manual locks never silently substitute another model.
/// </summary>
public static class ChatRoutingPreferenceStore
{
    public sealed class Preference
    {
        public string Mode { get; set; } = RouteMode.Auto;
        public string AutoProfile { get; set; } = AutoIntelligenceProfile.Balanced;
        public string? ManualModelFileName { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public Guid IntentGeneration { get; set; }
    }

    private static readonly object Gate = new();
    private static string IntentCoreEpoch = Guid.NewGuid().ToString("N");

    // Explicit, reviewed owner intent is not implied by a restored/legacy
    // Manual basename. This bounded witness intentionally expires on restart.
    internal sealed record ReviewedLocalSelection(string Root, string Directory, ReviewedLocalChatModel Review)
    {
        internal Guid IntentGeneration { get; init; }
    }
    private static ReviewedLocalSelection? _reviewedLocalSelection;
    internal sealed record ObservedAutomaticPreference(string Root, string Profile);
    private static ObservedAutomaticPreference? _observedAutomaticPreference;

    /// <summary>A process-local witness of one Automatic preference. Reading or repairing an
    /// unchanged sidecar does not retire it; changing away and back does.</summary>
    internal static ObservedAutomaticPreference? ObserveAutomaticPreference(out bool manual, string? root = null)
    {
        lock (Gate)
        {
            string key = Path.GetFullPath(root ?? DefaultRoot);
            try
            {
                Preference choice = GetStrict(root);
                manual = choice.Mode == RouteMode.Manual;
                if (choice.Mode == RouteMode.Auto && AutoIntelligenceProfile.All.Contains(choice.AutoProfile))
                {
                    if (_observedAutomaticPreference is not { } current
                        || current.Root != key || current.Profile != choice.AutoProfile)
                        _observedAutomaticPreference = new(key, choice.AutoProfile);
                    return _observedAutomaticPreference;
                }
            }
            catch
            {
                RetireAutomaticPreference(key);
                throw;
            }
            RetireAutomaticPreference(key);
            return null;
        }
    }

    private static void RetireAutomaticPreference(string key)
    {
        if (_observedAutomaticPreference?.Root == key)
            _observedAutomaticPreference = null;
    }

    private static readonly JsonSerializerOptions ReviewedSelectionJson = new() { AllowDuplicateProperties = false, MaxDepth = 8 };
    private static string DefaultRoot => PaRuX.Contracts.PaRuXDataRoot.Path;

    private static string FilePath(string? root = null) =>
        Path.Combine(root ?? DefaultRoot, "chat-model-routing.json");

    /// <summary>
    /// Compatibility bridge for ChatCompletionRequest.Model. New clients should prefer the
    /// dedicated GET/POST /api/v1/chat/model-routing control-plane endpoint; this parser remains so
    /// older clients and local API callers cannot accidentally reset the durable preference.
    /// </summary>
    public static Preference ResolveAndPersist(
        string? wireModel,
        string? root = null,
        string? modelsDirectory = null)
    {
        string selector = (wireModel ?? string.Empty).Trim();
        bool mayPersist = selector.StartsWith("parux-auto:", StringComparison.OrdinalIgnoreCase)
            || selector.StartsWith("parux-manual:", StringComparison.OrdinalIgnoreCase);
        if (mayPersist)
        {
            using ManualSelectionGate.WriteLease writeLease = ManualSelectionGate.AcquireWrite(root);
            lock (Gate) return ResolveAndPersistUnsafe(selector, root, modelsDirectory);
        }

        // Nothing to persist here, so the answer is exactly what is stored. Re-reading settings.json (under its cross-process
        // file lock) and the sidecar on every turn cost about a millisecond; reuse the parsed value while neither file changed.
        lock (ManualSelectionGate.Sync)
        lock (Gate)
        {
            string rootKey = root ?? DefaultRoot;
            long stamp = ReadStamp(root);
            if (_readCache is { } cached && cached.Root == rootKey && cached.Stamp == stamp
                && Stopwatch.GetElapsedTime(cached.Ticks) < ReadCacheTtl)
                return Clone(cached.Value);
            Preference value = ResolveAndPersistUnsafe(selector, root, modelsDirectory);
            // Loading may itself refresh a mirror or sidecar; cache only when the files did not move under the read.
            _readCache = ReadStamp(root) == stamp ? new ReadCacheEntry(rootKey, stamp, Stopwatch.GetTimestamp(), Clone(value)) : null;
            return value;
        }
    }

    private sealed record ReadCacheEntry(string Root, long Stamp, long Ticks, Preference Value);
    private static ReadCacheEntry? _readCache;
    private static readonly TimeSpan ReadCacheTtl = TimeSpan.FromSeconds(30);

    private static long ReadStamp(string? root) =>
        RoutingStamp.Combine(RoutingBackupMirror.SettingsStamp(root), RoutingStamp.OfFile(FilePath(root)));

    private static Preference Clone(Preference p) => new()
    {
        Mode = p.Mode, AutoProfile = p.AutoProfile, ManualModelFileName = p.ManualModelFileName
    };

    /// <summary>Drops the read-through cache (tests, and every write).</summary>
    internal static void InvalidateReadCache() => _readCache = null;

    private static Preference ResolveAndPersistUnsafe(string selector, string? root, string? modelsDirectory)
    {
        Preference current = LoadUnsafe(root);
        if (selector.Length == 0
            || selector.Equals("local-default", StringComparison.OrdinalIgnoreCase)
            || selector.Equals("local-compare", StringComparison.OrdinalIgnoreCase))
            return current;

        const string autoPrefix = "parux-auto:";
        if (selector.StartsWith(autoPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string requestedProfile = selector[autoPrefix.Length..].Trim().ToLowerInvariant();
            if (current.Mode == RouteMode.Auto
                && string.Equals(current.AutoProfile, requestedProfile, StringComparison.OrdinalIgnoreCase))
                return current;
            return SetUnsafe(new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Auto,
                AutoProfile = requestedProfile
            }, root, modelsDirectory, current);
        }

        const string manualPrefix = "parux-manual:";
        if (selector.StartsWith(manualPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string requestedFile = selector[manualPrefix.Length..].Trim();
            if (current.Mode == RouteMode.Manual
                && string.Equals(current.ManualModelFileName, requestedFile, StringComparison.OrdinalIgnoreCase))
                return current;
            return SetUnsafe(new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Manual,
                ManualModelFileName = requestedFile
            }, root, modelsDirectory, current);
        }

        // Chat's model field is a routing selector, not a raw provider model id. Unknown values
        // cannot change the persisted preference and therefore cannot smuggle a path/model into
        // the local runtime.
        return current;
    }

    public static Preference Get(string? root = null)
    {
        lock (Gate) return LoadUnsafe(root);
    }

    /// <summary>Like <see cref="Get"/> but an unreadable/corrupt document throws instead of reading as Automatic,
    /// so a pin check can fail closed rather than lose a Manual selection.</summary>
    internal static Preference GetStrict(string? root = null)
    {
        lock (Gate) return LoadUnsafe(root, sidecarValidated: true, validatedSidecar: ReadStrictSidecar(root));
    }

    private static Preference? ReadStrictSidecar(string? root)
    {
        try
        {
            using var stream = new FileStream(FilePath(root), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var bytes = new byte[4097];
            int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length is 0 or > 4096) throw InvalidSidecar();
            // Preserve the BOM handling of the older File.ReadAllText reader.
            using var snapshot = new MemoryStream(bytes, 0, length, writable: false);
            using var reader = new StreamReader(snapshot, detectEncodingFromByteOrderMarks: true);
            using var json = JsonDocument.Parse(reader.ReadToEnd(), new JsonDocumentOptions { MaxDepth = 8 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidSidecar();
            bool sawMode = false, sawProfile = false, sawFile = false, sawIntent = false;
            foreach (JsonProperty property in json.RootElement.EnumerateObject())
            {
                string name = property.Name;
                if (name.Equals(nameof(Preference.Mode), StringComparison.OrdinalIgnoreCase))
                {
                    if (sawMode || name != nameof(Preference.Mode)) throw InvalidSidecar();
                    sawMode = true;
                }
                else if (name.Equals(nameof(Preference.AutoProfile), StringComparison.OrdinalIgnoreCase))
                {
                    if (sawProfile || name != nameof(Preference.AutoProfile)) throw InvalidSidecar();
                    sawProfile = true;
                }
                else if (name.Equals(nameof(Preference.ManualModelFileName), StringComparison.OrdinalIgnoreCase))
                {
                    if (sawFile || name != nameof(Preference.ManualModelFileName)) throw InvalidSidecar();
                    sawFile = true;
                }
                else if (name.Equals(nameof(Preference.IntentGeneration), StringComparison.OrdinalIgnoreCase))
                {
                    if (sawIntent || name != nameof(Preference.IntentGeneration) || property.Value.ValueKind != JsonValueKind.String
                        || !property.Value.TryGetGuid(out Guid generation) || generation == Guid.Empty)
                        throw InvalidSidecar();
                    sawIntent = true;
                }
            }

            var choice = json.RootElement.Deserialize<Preference>() ?? throw InvalidSidecar();
            if (!sawMode || !AutoIntelligenceProfile.All.Contains(choice.AutoProfile)) throw InvalidSidecar();
            if (choice.Mode == RouteMode.Manual)
                ValidateSafeManualFileName(choice.ManualModelFileName ?? string.Empty);
            else if (choice.Mode != RouteMode.Auto || choice.ManualModelFileName is not null)
                throw InvalidSidecar();
            return choice;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { throw new InvalidDataException("Chat routing preference is unreadable.", ex); }

        static InvalidDataException InvalidSidecar() => new("Chat routing preference is invalid or ambiguous.");
    }

    public static ChatRoutingPreferenceDto GetDto(string? root = null)
    {
        lock (Gate)
        {
            try { return ToDto(GetStrict(root)); }
            catch (InvalidDataException) { return ToDtoUnreadable(); }
        }
    }

    public static ChatRoutingPreferenceDto Set(
        SetChatRoutingPreferenceRequest request,
        string? root = null,
        string? modelsDirectory = null)
    {
        using ManualSelectionGate.WriteLease writeLease = ManualSelectionGate.AcquireWrite(root);
        lock (Gate)
        {
            Preference updated = SetUnsafe(request, root, modelsDirectory, LoadUnsafe(root));
            return ToDto(updated);
        }
    }

    /// <summary>Observe only the current durable routing preference. The ticket is a CAS precondition,
    /// not a file check, a grant to launch or a replacement for Desktop Owner authentication.</summary>
    internal static string ReadReviewedSelectionIntent(string? root = null, CancellationToken ct = default)
    {
        using ManualSelectionGate.WriteLease read = ManualSelectionGate.AcquireWrite(root, ct);
        lock (Gate) return ReadReviewedSelectionIntentUnsafe(root);
    }

    /// <summary>A portable backup may restore the same selector, but never a pending owner
    /// checkpoint. Restore and rollback cross the same gate as the conditional selection.</summary>
    internal static void RestoreSettingsAndRetireReviewedIntent(string json, string root) =>
        RetireReviewedIntentAtSettingsCommit(root, () => RoutingBackupMirror.ReplaceRestoredSettings(json, root));

    internal static void RemoveSettingsAndRetireReviewedIntent(string root) =>
        RetireReviewedIntentAtSettingsCommit(root, () => RoutingBackupMirror.RemoveRestoredSettings(root));

    private static void RetireReviewedIntentAtSettingsCommit(string root, Action replace)
    {
        using ManualSelectionGate.WriteLease write = ManualSelectionGate.AcquireWrite(root);
        lock (Gate)
        {
            IntentCoreEpoch = Guid.NewGuid().ToString("N");
            RetireReviewedSelection(root);
            InvalidateReadCache();
            replace();
        }
    }

    private static string ReadReviewedSelectionIntentUnsafe(string? root)
    {
        Preference? sidecar = ReadStrictSidecar(root);
        bool hasMirror = RoutingBackupMirror.TryReadPreference(root, out string? selector, out string profile,
            out Guid mirrorGeneration, strictIntent: true);
        if (hasMirror)
        {
            if (sidecar is null || SelectorFor(sidecar) != selector || sidecar.AutoProfile != profile
                || mirrorGeneration == Guid.Empty || sidecar.IntentGeneration != mirrorGeneration)
                throw new ReviewedLocalChatModelChangedException();
        }
        else if (sidecar is not null)
        {
            // The ordinary preference reader can recover a legacy pair; this operation does not repair it.
            throw new ReviewedLocalChatModelChangedException();
        }
        return IntentCoreEpoch + (sidecar?.IntentGeneration ?? Guid.Empty).ToString("N");
    }

    internal static ReviewedChatSelectionReceipt ApplyReviewedSelectionIntent(ReviewedChatSelectionRequest request,
        string? root = null, string? modelsDirectory = null, CancellationToken ct = default)
    {
        if (request.Intent is not { Length: 64 }) throw new InvalidDataException("A current reviewed selection intent is required.");
        return SaveReviewedLocalModel(new(request.FileName, request.SizeBytes, request.LastWriteUtc),
            root, modelsDirectory, ct, request.Intent);
    }

    /// <summary>Refuses an outdated desktop inventory card before saving its manual selection.
    /// The open handle is a point-in-time metadata fence, not a byte hash or activation proof.</summary>
    internal static ChatRoutingPreferenceDto SetReviewedLocalModel(ReviewedLocalChatModel review,
        string? root = null, string? modelsDirectory = null, CancellationToken ct = default) =>
        SaveReviewedLocalModel(review, root, modelsDirectory, ct, null).Preference;

    private static ReviewedChatSelectionReceipt SaveReviewedLocalModel(ReviewedLocalChatModel review,
        string? root, string? modelsDirectory, CancellationToken ct, string? expectedIntent)
    {
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(review.FileName)
            || !review.FileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            || GgufFileNaming.IsProjector(review.FileName) || GgufFileNaming.IsAuxiliaryHead(review.FileName)
            || GgufFileNaming.TryParseSplitPart(review.FileName, out _)
            || review.SizeBytes <= 0 || review.LastWriteUtc.Kind != DateTimeKind.Utc
            || review.LastWriteUtc <= DateTime.UnixEpoch)
            throw new InvalidDataException("A single reviewed managed GGUF with its size and UTC write time is required.");

        ct.ThrowIfCancellationRequested();
        string directory = Path.GetFullPath(modelsDirectory ?? ModelDownloadService.ModelsDirectory);
        if (!IsOrdinaryReviewedModelsDirectory(directory)) throw new ReviewedLocalChatModelChangedException();

        using ManualSelectionGate.WriteLease writeLease = ManualSelectionGate.AcquireWrite(root, ct);
        lock (Gate)
        {
            if (expectedIntent is not null && ReadReviewedSelectionIntentUnsafe(root) != expectedIntent)
                throw new ReviewedLocalChatModelChangedException();
            using FileStream held = OpenMatchingReviewedFile(review, directory, ct);
            ct.ThrowIfCancellationRequested();
            Preference updated = SetUnsafe(new SetChatRoutingPreferenceRequest
            {
                Mode = RouteMode.Manual,
                ManualModelFileName = review.FileName
            }, root, modelsDirectory, LoadUnsafe(root));
            string receipt = IntentCoreEpoch + updated.IntentGeneration.ToString("N");
            if (expectedIntent is not null && ReadReviewedSelectionIntentUnsafe(root) != receipt)
                throw new ReviewedLocalChatModelChangedException();
            _reviewedLocalSelection = new(Path.GetFullPath(root ?? DefaultRoot),
                directory, review) { IntentGeneration = updated.IntentGeneration };
            return new(receipt, ToDto(updated));
        }
    }

    /// <summary>
    /// Return the current in-process reviewed intent only while the same exact
    /// Manual selection and ordinary managed leaf can still be observed. This
    /// is metadata evidence, not a lane grant, byte hash or live launch proof.
    /// </summary>
    internal static ReviewedLocalSelection? ObserveReviewedLocalSelection(string? root = null,
        string? modelsDirectory = null, CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (_reviewedLocalSelection is not { } observed
                || observed.Root != Path.GetFullPath(root ?? DefaultRoot)
                || observed.Directory != Path.GetFullPath(modelsDirectory ?? ModelDownloadService.ModelsDirectory))
                return null;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (IsOrdinaryReviewedModelsDirectory(observed.Directory)
                    && ReadReviewedSidecar(root) is { } recorded && MatchesReviewedModel(recorded, observed)
                    && RoutingBackupMirror.TryReadPreference(root, out string? selector, out _,
                        out Guid mirrorGeneration, strictIntent: true)
                    && mirrorGeneration == observed.IntentGeneration
                    && selector == "parux-manual:" + observed.Review.FileName)
                {
                    using FileStream held = OpenMatchingReviewedFile(observed.Review, observed.Directory, ct);
                    ct.ThrowIfCancellationRequested();
                    return observed;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Refuse rather than reconstruct a reviewed selection from missing state.
            }
            _reviewedLocalSelection = null;
            return null;
        }
    }

    internal static FileStream? TryHoldReviewedLocalSelection(ReviewedLocalSelection expected, CancellationToken ct)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(expected, ObserveReviewedLocalSelection(ct: ct))) return null;
            try { return OpenMatchingReviewedFile(expected.Review, expected.Directory, ct); }
            catch (ReviewedLocalChatModelChangedException) { return null; }
        }
    }

    private static Preference? ReadReviewedSidecar(string? root)
    {
        try
        {
            string path = FilePath(root);
            const FileAttributes unsupported = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline;
            if ((File.GetAttributes(path) & unsupported) != 0) return null;
            using var sidecar = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> bytes = stackalloc byte[4097];
            int length = sidecar.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return length is > 0 and <= 4096
                ? JsonSerializer.Deserialize<Preference>(bytes[..length], ReviewedSelectionJson) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool MatchesReviewedModel(Preference choice, ReviewedLocalSelection observed) =>
        choice.Mode == RouteMode.Manual && choice.ManualModelFileName == observed.Review.FileName
        && choice.IntentGeneration == observed.IntentGeneration;

    private static bool IsOrdinaryReviewedModelsDirectory(string directory)
    {
        try
        {
            return CorporatePackagePathObservation.InspectDirectoryChain(directory) == DirectoryObservation.Ordinary;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static FileStream OpenMatchingReviewedFile(ReviewedLocalChatModel review, string directory,
        CancellationToken ct)
    {
        const FileAttributes notLocal = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;
        FileStream? stream = null;
        try
        {
            // Refuse known redirected or deferred ancestors before querying
            // their children. This preflight is not a handle lease for ancestors.
            ct.ThrowIfCancellationRequested();
            if (!IsOrdinaryReviewedModelsDirectory(directory)) throw new ReviewedLocalChatModelChangedException();
            // Search ignores case to detect competing aliases; the one accepted
            // leaf still has to carry exactly the spelling shown on the card.
            var options = new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                MatchType = MatchType.Simple,
                AttributesToSkip = 0,
                IgnoreInaccessible = false
            };
            string[] matches = Directory.EnumerateFiles(directory, review.FileName, options).Take(2).ToArray();
            if (matches.Length != 1 || Path.GetFileName(matches[0]) != review.FileName)
                throw new ReviewedLocalChatModelChangedException();
            string path = matches[0];
            bool MatchesMetadata()
            {
                var info = new FileInfo(path);
                return info.Exists && (info.Attributes & notLocal) == 0
                    && info.Length == review.SizeBytes && info.LastWriteTimeUtc == review.LastWriteUtc;
            }
            if (!MatchesMetadata()) throw new ReviewedLocalChatModelChangedException();
            ct.ThrowIfCancellationRequested();
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != review.SizeBytes || !IsOrdinaryReviewedModelsDirectory(directory) || !MatchesMetadata())
                throw new ReviewedLocalChatModelChangedException();
            FileStream held = stream;
            stream = null;
            return held;
        }
        catch (ReviewedLocalChatModelChangedException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ReviewedLocalChatModelChangedException(); }
        finally { stream?.Dispose(); }
    }

    private static Preference SetUnsafe(
        SetChatRoutingPreferenceRequest request,
        string? root,
        string? modelsDirectory,
        Preference current)
    {
        string mode = (request.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (mode == RouteMode.Auto)
        {
            string profile = string.IsNullOrWhiteSpace(request.AutoProfile)
                ? current.AutoProfile
                : request.AutoProfile.Trim().ToLowerInvariant();
            if (!AutoIntelligenceProfile.All.Contains(profile))
                throw new InvalidDataException(
                    "Unknown AUTO intelligence profile. Known profiles: "
                    + string.Join(", ", AutoIntelligenceProfile.All) + ".");

            var updated = new Preference
            {
                Mode = RouteMode.Auto,
                AutoProfile = profile,
                ManualModelFileName = null
            };
            SaveUnsafe(updated, current, root);
            return updated;
        }

        if (mode != RouteMode.Manual)
            throw new InvalidDataException("Chat routing mode must be \"auto\" or \"manual\".");

        string fileName = (request.ManualModelFileName ?? string.Empty).Trim();
        ResolveManagedModelPath(fileName, modelsDirectory);
        var manual = new Preference
        {
            Mode = RouteMode.Manual,
            AutoProfile = current.AutoProfile,
            ManualModelFileName = fileName
        };
        SaveUnsafe(manual, current, root);
        return manual;
    }

    private static string ResolveManagedModelPath(string fileName, string? modelsDirectory)
    {
        ValidateSafeManualFileName(fileName);
        string directory = modelsDirectory ?? ModelDownloadService.ModelsDirectory;
        string path = Path.GetFullPath(Path.Combine(directory, fileName));
        if (!PaRuXPathSafety.IsWithin(directory, path))
            throw new InvalidDataException("The selected model is outside PaRuX's managed model library.");
        if (!File.Exists(path))
            throw new FileNotFoundException("That model is not in the Managed Model Library.", path);
        return path;
    }

    private static void ValidateSafeManualFileName(string fileName)
    {
        if (!PaRuXPathSafety.IsSimpleFileName(fileName)
            || !fileName!.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Only a bare file name ending in .gguf can be selected from the managed model library.");
    }

    private static ChatRoutingPreferenceDto ToDtoUnreadable()
    {
        ChatRoutingPreferenceDto dto = ToDto(new Preference());
        dto.Unreadable = true;
        return dto;
    }

    private static ChatRoutingPreferenceDto ToDto(Preference preference)
    {
        string selector = SelectorFor(preference);
        return new ChatRoutingPreferenceDto
        {
            Mode = preference.Mode,
            AutoProfile = AutoIntelligenceProfile.Normalize(preference.AutoProfile),
            ManualModelFileName = preference.ManualModelFileName,
            Selector = selector
        };
    }

    private static string SelectorFor(Preference preference) =>
        preference.Mode == RouteMode.Manual && !string.IsNullOrWhiteSpace(preference.ManualModelFileName)
            ? "parux-manual:" + preference.ManualModelFileName
            : "parux-auto:" + AutoIntelligenceProfile.Normalize(preference.AutoProfile);

    private static Preference? PreferenceFromMirror(
        string? selector,
        string? rememberedAutoProfile)
    {
        string value = (selector ?? string.Empty).Trim();
        const string autoPrefix = "parux-auto:";
        if (value.StartsWith(autoPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string profile = value[autoPrefix.Length..].Trim().ToLowerInvariant();
            return AutoIntelligenceProfile.All.Contains(profile)
                ? new Preference { Mode = RouteMode.Auto, AutoProfile = profile }
                : null;
        }

        const string manualPrefix = "parux-manual:";
        if (value.StartsWith(manualPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string file = value[manualPrefix.Length..].Trim();
            try { ValidateSafeManualFileName(file); }
            catch { return null; }
            return new Preference
            {
                Mode = RouteMode.Manual,
                AutoProfile = AutoIntelligenceProfile.Normalize(rememberedAutoProfile),
                ManualModelFileName = file
            };
        }
        return null;
    }

    private static Preference LoadUnsafe(string? root, bool sidecarValidated = false, Preference? validatedSidecar = null)
    {
        if (RoutingBackupMirror.TryReadPreference(root, out string? mirroredSelector, out string mirroredAutoProfile))
        {
            Preference? mirrored = PreferenceFromMirror(mirroredSelector, mirroredAutoProfile);
            if (mirrored != null)
            {
                // A genuine repair retires the prior intent; ordinary reads of a coherent
                // preference must not manufacture a new owner action.
                if (ReadReviewedSidecar(root) is not { } sidecar
                    || SelectorFor(sidecar) != SelectorFor(mirrored)
                    || sidecar.Mode != mirrored.Mode || sidecar.AutoProfile != mirrored.AutoProfile
                    || sidecar.ManualModelFileName != mirrored.ManualModelFileName)
                    WriteSidecarUnsafe(mirrored, root);
                else
                    mirrored.IntentGeneration = sidecar.IntentGeneration;
                return mirrored;
            }
        }

        // A missing or invalid mirror must not be repaired into renewed
        // review authority from only the runtime-compatible sidecar.
        RetireReviewedSelection(root);
        try
        {
            string path = FilePath(root);
            Preference? loaded = sidecarValidated ? validatedSidecar : File.Exists(path)
                ? JsonSerializer.Deserialize<Preference>(File.ReadAllText(path)) : null;
            if (loaded == null) return new Preference();
            loaded.Mode = loaded.Mode == RouteMode.Manual ? RouteMode.Manual : RouteMode.Auto;
            loaded.AutoProfile = AutoIntelligenceProfile.Normalize(loaded.AutoProfile);
            if (loaded.Mode != RouteMode.Manual) loaded.ManualModelFileName = null;
            WriteSidecarUnsafe(loaded, root);
            RoutingBackupMirror.WritePreference(SelectorFor(loaded), loaded.AutoProfile, root, loaded.IntentGeneration);
            return loaded;
        }
        catch
        {
            return new Preference();
        }
    }

    private static void SaveUnsafe(Preference value, Preference previous, string? root)
    {
        if (value.Mode != previous.Mode || value.AutoProfile != previous.AutoProfile
            || value.ManualModelFileName != previous.ManualModelFileName)
            RetireAutomaticPreference(Path.GetFullPath(root ?? DefaultRoot));
        _readCache = null;
        WriteSidecarUnsafe(value, root);
        RoutingBackupMirror.WritePreference(SelectorFor(value), value.AutoProfile, root, value.IntentGeneration);
    }

    private static void RetireReviewedSelection(string? root)
    {
        if (_reviewedLocalSelection?.Root == Path.GetFullPath(root ?? DefaultRoot))
            _reviewedLocalSelection = null;
    }

    private static void WriteSidecarUnsafe(Preference value, string? root)
    {
        RetireReviewedSelection(root);
        value.IntentGeneration = Guid.NewGuid();
        string path = FilePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }
}
