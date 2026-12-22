using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

internal sealed class GuidedTextWeightsQuotaExceededException(string revision, string message) : InvalidOperationException(message)
{
    internal string Revision { get; } = revision;
}

/// <summary>
/// In-app Model Manager's search+download half. Downloads land in PaRuX's managed model directory
/// and are constrained to Hugging Face model resolve URLs before any network or filesystem work.
/// Every download is checked against the global 700 GB AI storage budget.
/// </summary>
public sealed partial class ModelDownloadService : PaRuX.Server.Orchestration.Gaming.IGamingResumable
{
    // Orphan discovery only needs a small provenance record; cap startup reads at 64 KiB.
    private const int MaximumOrphanPartialIdentityBytes = 64 * 1024;

    private sealed class PartialSourceIdentity
    {
        public string RepoId { get; set; } = string.Empty;
        public string? Revision { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string DownloadUrl { get; set; } = string.Empty;
        public long? ExpectedSizeBytes { get; set; }
        public string? ExpectedSha256 { get; set; }
    }

    private sealed class Entry
    {
        public readonly object Gate = new();
        public readonly ModelDownloadStatus Status;
        public readonly ModelDownloadRequest Request;
        public readonly bool TriggerCompletionHandler;
        public readonly bool AllowUnclassifiedSafetensors;
        public readonly string? CandidateKey;
        public readonly long? ExactSizeBytes;
        /// <summary>Size the first successful probe declared; null when no source declared one. A transfer that
        /// delivers fewer bytes than this never completes.</summary>
        public long? DeclaredSizeBytes;
        public CancellationTokenSource Cancellation = new();
        public CancellationTokenSource? RunCancellation;
        public bool PauseRequested;
        public readonly ModelDownloadSpeedMeter Speed = new();
        public bool PausedForGaming;
        public OrdinaryGamingResume? PendingGamingResume;
        public HashSet<OrdinaryGamingResume>? PendingManualGamingResumes;
        /// <summary>True for the narrow LoRA lane (CivitAI source, exact-host redirects, optional CivitAI token).</summary>
        public bool LoraLane;
        public bool DeferGuidedMediaPlacement;
        public bool CreateOnlyPublication;
        public bool GuidedAnonymousText { get; init; }
        public Func<bool>? PairedPermit;
        public Func<bool>? PairedContinue;
        public CancellationToken PairedNetworkCancellation;
        public RuntimeDependencyInternetAdmission? PlanInternet;
        public string? ScopedPlanKey;
        public Guid? ManualReviewId;
        public Task? DispatchTask;
        // Set only after this exact job has landed and entered the whole-set proof.
        // Paused jobs in this lane may verify, but never start another transfer.
        public bool SplitVerificationPending;
        public long SplitVerificationAttempt;
        public bool SplitVerificationChecking;
        /// <summary>The set request this file belongs to, or null for a single file.</summary>
        public SplitSetCompletionTracker? SplitSet { get; init; }
        public Entry(ModelDownloadStatus status, ModelDownloadRequest request,
            bool triggerCompletionHandler, string? candidateKey, long? exactSizeBytes,
            bool allowUnclassifiedSafetensors)
        {
            Status = status;
            Request = request;
            TriggerCompletionHandler = triggerCompletionHandler;
            AllowUnclassifiedSafetensors = allowUnclassifiedSafetensors;
            CandidateKey = candidateKey;
            ExactSizeBytes = exactSizeBytes;
        }
    }

    private sealed class DownloadByteLimitExceededException(string message) : IOException(message);

    internal const string GamingPauseReason = "Paused for Gaming";

    /// <summary>Gaming Mode signal; production reads the persisted marker, tests inject.</summary>
    internal Func<bool> GamingActive { get; set; } = GamingHardOffWatch.MarkerActive;

    /// <summary>Timeouts, retry budget and free-space reserves. Production keeps the defaults; tests shorten the windows.</summary>
    internal ModelDownloadTransferPolicy TransferPolicy { get; set; } = ModelDownloadTransferPolicy.Default;

    /// <summary>Reads the shared managed AI storage budget for admission and for the re-check while bytes stream.
    /// Production leaves it unset and reads the real budget; tests inject a reading to exercise a budget that runs out.</summary>
    internal Func<long, Task<AiStorageBudgetStatus>>? BudgetProbe { get; set; }

    private Task<AiStorageBudgetStatus> ReadBudgetAsync(long additionalBytes) =>
        BudgetProbe is { } probe ? probe(additionalBytes) : AiStorageBudget.GetStatusAsync(additionalBytes);

    private const int MaxRedirects = 5;
    private const string FreeSpaceUnknownMessage = "Free space could not be verified. Choose a writable folder, then retry.";

    private sealed class OrdinaryGamingResume(Entry source, bool manual = false)
    {
        public Entry Source { get; } = source;
        public bool Manual { get; } = manual;
    }

    /// <summary>Largest slice the shared bandwidth schedule charges at once.</summary>
    private const int BandwidthSliceBytes = 16 * 1024;

    /// <summary>
    /// Resumes the downloads this service itself paused for Gaming, continuing from their .partial files.
    /// Called only under an explicit resume policy (profile RestoreAiOnExit); otherwise the user resumes manually.
    /// </summary>
    public async Task<int> ResumeGamingPausedAsync(CancellationToken ct)
    {
        if (GamingActive()) return 0;
        var candidates = new List<string>();
        foreach (var pair in _jobs)
            lock (pair.Value.Gate)
                if (pair.Value.PairedContinue is null && pair.Value.PausedForGaming
                    && pair.Value.Status.Status == "paused" && !PlanInternetRevoked(pair.Value)) candidates.Add(pair.Key);
        int resumed = 0;
        foreach (string id in candidates)
        {
            if (!_jobs.TryGetValue(id, out Entry? e)) continue;
            if (e.PlanInternet is not null)
            {
                try { if (await ResumeScopedPlanMemberAsync(e, gamingResume: true, ct) is not null) resumed++; }
                catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException && !ct.IsCancellationRequested)
                { /* Retired or superseded reviews cannot auto-resume. */ }
                continue;
            }
            ct.ThrowIfCancellationRequested();
            OrdinaryGamingResume review;
            lock (e.Gate)
            {
                if (!IsCurrentOrdinaryGamingPause(e) || e.PendingGamingResume is not null
                    || e.PendingManualGamingResumes is { Count: > 0 } || GamingActive()) continue;
                e.PendingGamingResume = review = new(e);
            }
            try
            {
                await CreateDownloadAsync(new() { ResumeFromDownloadId = id }, ct, review).ConfigureAwait(false);
                resumed++;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            { /* An abandoned review keeps its original pause unless the owner superseded it. */ }
            finally
            {
                lock (e.Gate)
                    if (ReferenceEquals(e.PendingGamingResume, review)) e.PendingGamingResume = null;
            }
        }
        return resumed;
    }

    // The source gate protects the pause claim; the final transfer still uses the
    // normal destination lock and reservation checks. No model file or network I/O runs in this gate.
    private bool IsCurrentOrdinaryGamingPause(Entry entry) =>
        entry.PlanInternet is null && entry.PairedContinue is null && entry.PairedPermit is null
        && entry.PausedForGaming && entry.Status.Status == "paused"
        && _jobs.TryGetValue(entry.Status.Id, out Entry? live) && ReferenceEquals(live, entry);

    private void UseOrdinaryGamingResume(OrdinaryGamingResume review, CancellationToken ct, Action? publish = null,
        bool consume = true)
    {
        Entry source = review.Source;
        lock (source.Gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentOrdinaryGamingPause(source)
                || (review.Manual
                    ? source.PendingManualGamingResumes?.Contains(review) != true
                    : !ReferenceEquals(source.PendingGamingResume, review) || GamingActive()))
                throw new InvalidOperationException("The exact Gaming-paused model download is no longer available for this resume.");
            if (publish is null) return;
            ct.ThrowIfCancellationRequested();
            publish();
            if (!consume) return;
            source.PausedForGaming = false;
            source.PendingGamingResume = null;
        }
    }

    private readonly HttpClient _http;
    private readonly HttpClient _metadataProbe;
    private readonly HttpClient _manualPublicMetadata;
    private readonly HttpClient _guidedAnonymousHttp;
    private readonly IModelDownloadCompletionHandler? _completionHandler;
    private readonly IModelDestinationSpaceProvider _destinationSpaceProvider;
    private readonly ConcurrentDictionary<string, Entry> _jobs = new();
    private readonly ConcurrentDictionary<string, string> _candidateDownloadJobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _candidateDownloadStartSlots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string[]> _planDownloadJobs = new(StringComparer.Ordinal);
    // A per-plan lock with bounded lifetime, so repeated model reviews cannot grow a lock cache forever.
    private readonly Dictionary<string, PlanStartSlot> _planDownloadStartSlots = new(StringComparer.Ordinal);
    private const int MaxConcurrentDownloads = 3;
    private const long MaximumSingleDownloadBytes = 700L * 1024 * 1024 * 1024;
    private readonly long _maximumSingleDownloadBytes;
    private readonly SemaphoreSlim _downloadSlots = new(MaxConcurrentDownloads, MaxConcurrentDownloads);
    private readonly string? _stateDirectory;
    private readonly Func<string?>? _hubTokenOverride;
    private volatile bool _hubTokenConfigured;
    internal Func<string, bool> ClearHubTokenStore { get; set; } = ModelHubTokenStore.Clear;
    private readonly ModelDownloadRateLimiter _bandwidth = new();
    private static readonly object PartialSourceIdentityLock = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DestinationDownloadSlots =
        new(StringComparer.OrdinalIgnoreCase);

    public ModelDownloadService(HttpClient? httpClient = null, HttpClient? metadataProbe = null,
        IModelDownloadCompletionHandler? completionHandler = null,
        IModelDestinationSpaceProvider? destinationSpaceProvider = null,
        long maximumSingleDownloadBytes = MaximumSingleDownloadBytes,
        string? stateDirectory = null,
        Func<string?>? hubTokenProvider = null,
        bool scanOrphanPartials = false)
    {
        if (maximumSingleDownloadBytes <= 0 || maximumSingleDownloadBytes > MaximumSingleDownloadBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumSingleDownloadBytes));
        // No total deadline: a large model may legitimately take hours on an ordinary link. Liveness is
        // enforced per phase instead - a connect timeout on response headers and a stall timeout between
        // body reads (see ModelDownloadTransferPolicy). Redirects are followed by hand, host by host.
        // Corporate retains the dead-loopback proxy for ALL other HTTP clients.
        // Only an explicitly consented model-download session may bypass it, and only
        // through this existing Hugging Face model service (which validates pinned
        // sources, redirect hosts, model sizes, licences and download destinations).
        // No general Internet/cloud inference capability is enabled by this change.
        bool corporateModelNetwork = PaRuX.Contracts.CorporateMode.ModelDownloadsAllowed;
        System.Net.IWebProxy? approvedProxy = corporateModelNetwork
            ? PaRuX.Contracts.CorporateNetworkGuard.ApprovedModelProxy : null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            // The original OS/enterprise proxy, not an unconditional direct bypass.
            // For ordinary installs use the system default. For Corporate use the
            // proxy captured before the dead-loopback guard was applied.
            UseProxy = !corporateModelNetwork || approvedProxy != null,
            Proxy = approvedProxy,
            ConnectTimeout = ModelDownloadTransferPolicy.Default.ConnectTimeout
        });
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _metadataProbe = metadataProbe ?? new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = !corporateModelNetwork || approvedProxy != null,
            Proxy = approvedProxy
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        // A separate cookie-free client for the exact public review never borrows a
        // weight-transfer credential or a cookie received on an authenticated weight request.
        _manualPublicMetadata = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = ModelDownloadTransferPolicy.Default.ConnectTimeout
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _guidedAnonymousHttp = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = !corporateModelNetwork || approvedProxy != null,
            Proxy = approvedProxy,
            ConnectTimeout = ModelDownloadTransferPolicy.Default.ConnectTimeout
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _completionHandler = completionHandler;
        _destinationSpaceProvider = destinationSpaceProvider ?? new ModelDestinationSpaceProvider();
        _maximumSingleDownloadBytes = maximumSingleDownloadBytes;
        _stateDirectory = stateDirectory;
        _hubTokenOverride = hubTokenProvider;
        _hubTokenConfigured = hubTokenProvider?.Invoke() is not null
            || (stateDirectory is not null && ModelHubTokenStore.Exists(stateDirectory));
        // The shared bandwidth limit is read once at startup; later changes are applied at once by the setter.
        if (stateDirectory is not null)
            _bandwidth.SetMegabytesPerSecond(ModelDownloadSettingsStore.LoadBandwidthLimitMegabytesPerSecond(stateDirectory));
        if (scanOrphanPartials)
            DiscoverOrphanPartials();
    }

    private void DiscoverOrphanPartials()
    {
        string modelsDirectory = ModelsDirectory;
        if (!Directory.Exists(modelsDirectory)) return;

        string[] partialPaths;
        try
        {
            partialPaths = Directory.EnumerateFiles(modelsDirectory, "*.partial", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return;
        }

        foreach (string partialPath in partialPaths)
        {
            try
            {
                if (IsReparsePoint(File.GetAttributes(partialPath))) continue;
                string identityPath = partialPath + ".source.json";
                if (!File.Exists(identityPath) || IsReparsePoint(File.GetAttributes(identityPath))) continue;

                byte[]? identityBytes;
                using (var identityStream = new FileStream(identityPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    identityBytes = ReadOrphanPartialIdentityBytes(identityStream);
                if (identityBytes is null) continue;

                PartialSourceIdentity? identity = JsonSerializer.Deserialize<PartialSourceIdentity>(identityBytes);
                if (identity is null) continue;

                var request = ValidateDownloadRequest(new ModelDownloadRequest
                {
                    RepoId = identity.RepoId,
                    Revision = identity.Revision,
                    FileName = identity.FileName,
                    DownloadUrl = identity.DownloadUrl,
                    SizeBytes = identity.ExpectedSizeBytes ?? 0,
                    // Restore publisher verification, not just the hash displayed on the paused card.
                    ExpectedSha256 = identity.ExpectedSha256
                });
                if (!string.Equals(Path.GetFileName(partialPath), request.FileName + ".partial", StringComparison.OrdinalIgnoreCase))
                    continue;

                var partialInfo = new FileInfo(partialPath);
                if (!partialInfo.Exists) continue;
                long bytesDownloaded = partialInfo.Length;
                // Older sidecars can legitimately lack a length. When a pinned sidecar
                // did record the publisher's length, keep it as an exact transfer bound.
                long? exactSize = request.ExpectedSha256 is null ? null : identity.ExpectedSizeBytes;
                if (exactSize is long size && (size <= 0 || size > _maximumSingleDownloadBytes || bytesDownloaded > size))
                    continue;

                DateTime updatedUtc = partialInfo.LastWriteTimeUtc;
                DateTime createdUtc = partialInfo.CreationTimeUtc;
                var status = new ModelDownloadStatus
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Status = "paused",
                    FileName = request.FileName,
                    Revision = request.Revision,
                    BytesDownloaded = bytesDownloaded,
                    TotalBytes = Math.Max(identity.ExpectedSizeBytes ?? 0, bytesDownloaded),
                    Sha256 = request.ExpectedSha256,
                    VerificationStatus = "pending",
                    Error = "Paused after a previous PaRuX Core session. The partial file is preserved; resume this job to continue.",
                    CreatedUtc = createdUtc == DateTime.MinValue ? updatedUtc : createdUtc,
                    UpdatedUtc = updatedUtc
                };
                _jobs.TryAdd(status.Id, new Entry(status, request, triggerCompletionHandler: true, candidateKey: null, exactSizeBytes: exactSize, allowUnclassifiedSafetensors: false));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or ArgumentException or NotSupportedException)
            {
                // A missing, malformed or unsafe sidecar cannot authorize resuming these bytes.
            }
        }
    }

    internal static bool IsReparsePoint(FileAttributes attributes) =>
        (attributes & FileAttributes.ReparsePoint) != 0;

    internal static byte[]? ReadOrphanPartialIdentityBytes(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        long streamLength = stream.CanSeek ? stream.Length : 0;
        if (streamLength > MaximumOrphanPartialIdentityBytes)
            return null;

        int initialCapacity = (int)streamLength;
        using var contents = new MemoryStream(initialCapacity);
        byte[] buffer = new byte[8192];
        while (contents.Length <= MaximumOrphanPartialIdentityBytes)
        {
            int remainingWithSentinel = MaximumOrphanPartialIdentityBytes + 1 - (int)contents.Length;
            int bytesRead = stream.Read(buffer, 0, Math.Min(buffer.Length, remainingWithSentinel));
            if (bytesRead == 0) break;
            contents.Write(buffer, 0, bytesRead);
        }

        return contents.Length > MaximumOrphanPartialIdentityBytes ? null : contents.ToArray();
    }

    // Physical-PC regression, 2026-09-09: PaRuXDataRoot.Path is deliberately a single
    // process-wide static (see its own doc comment) so real production code always agrees on one
    // location - but that means ModelsDirectory is the SAME physical directory for every test in
    // one test-process run, not just within one test class. HotModelPoolCatalog.Build() calls
    // DiscoverKnownCandidates(), which unconditionally scans this directory for *.gguf files as
    // additional real candidates - so any concurrently-running test elsewhere (e.g.
    // ModelDownloadServiceTests, which by its own design writes real GUID-named .gguf files here)
    // could be picked up mid-run and treated as a real installed model, confirmed live as an
    // intermittent HotModelPoolCatalogTests failure under the full suite's parallel execution
    // (passed cleanly every time in isolation). This mirrors LocalAiPaths' UseRootForTests/
    // UseStateDirForTests seams: production is unaffected (no test ever sets this), and a test that
    // needs a truly clean ModelsDirectory - unlike ModelDownloadServiceTests, which intentionally
    // exercises the real shared path - can opt into isolation instead.
    private static readonly AsyncLocal<string?> ScopedModelsDirectory = new();

    internal static IDisposable UseModelsDirectoryForTests(string path) => new ModelsDirectoryScope(path);

    private sealed class ModelsDirectoryScope : IDisposable
    {
        private readonly string? _previous;
        public ModelsDirectoryScope(string path)
        {
            _previous = ScopedModelsDirectory.Value;
            ScopedModelsDirectory.Value = path;
        }
        public void Dispose() => ScopedModelsDirectory.Value = _previous;
    }

    public static string ModelsDirectory => ScopedModelsDirectory.Value ?? Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "models");

    /// <summary>
    /// Normalises the requested sort. Null, empty or "relevance" keeps the Hugging Face order. "downloads"
    /// and "likes" sort by that count, newest-first. Anything else is refused, not silently ignored.
    /// </summary>
    internal static string? NormalizeSearchSort(string? sort)
    {
        string key = (sort ?? string.Empty).Trim().ToLowerInvariant();
        return key switch
        {
            "" or "relevance" => null,
            "downloads" => "downloads",
            "likes" => "likes",
            _ => throw new InvalidDataException("sort must be relevance, downloads or likes.")
        };
    }

    internal static IReadOnlyList<string> BuildSearchQueryVariants(string query)
    {
        string trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0) return Array.Empty<string>();

        var variants = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            string clean = System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"\s+", " ");
            if (clean.Length > 0 && seen.Add(clean)) variants.Add(clean);
        }

        Add(trimmed);

        // Split known glued model prefixes (e.g. "qwenimage2.1" -> "qwen-image 2.1", "qwen image 2.1").
        string splitKnown = System.Text.RegularExpressions.Regex.Replace(
            trimmed,
            @"(?i)(qwen|zimage|flux|wan|llama|deepseek|gemma|mistral|kokoro|parakeet|whisper|acestep|chroma)(?=[a-z])",
            "$1 ");
        splitKnown = System.Text.RegularExpressions.Regex.Replace(splitKnown, @"([a-zA-Z])(\d)", "$1 $2");
        splitKnown = System.Text.RegularExpressions.Regex.Replace(splitKnown, @"([a-z])([A-Z])", "$1 $2");

        string hyphenated = System.Text.RegularExpressions.Regex.Replace(splitKnown.Trim(), @"\s+", "-");
        // Keep trailing version numbers space-separated in the hyphenated variant ("qwen-image 2.1").
        string hyphenBaseSpaceVer = System.Text.RegularExpressions.Regex.Replace(hyphenated, @"-(\d+(?:\.\d+)*)$", " $1");
        Add(hyphenBaseSpaceVer);
        Add(splitKnown);

        // If query ends with a version/size suffix, also offer the base model name ("qwen-image", "qwen image").
        string noTrailingVer = System.Text.RegularExpressions.Regex.Replace(hyphenBaseSpaceVer, @"\s+\d+(?:\.\d+)*$", string.Empty);
        Add(noTrailingVer);
        Add(noTrailingVer.Replace('-', ' '));

        return variants.Take(4).ToList();
    }

    public async Task<List<ModelSearchResult>> SearchAsync(string query, int limit, CancellationToken ct, string? sort = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<ModelSearchResult>();
        if (ModelNetworkPolicy.IsOffline())
            throw new InvalidOperationException("Offline mode is active; online Hugging Face search is disabled.");
        limit = Math.Clamp(limit <= 0 ? 15 : limit, 1, 50);
        string? sortKey = NormalizeSearchSort(sort);

        IReadOnlyList<string> queryVariants = BuildSearchQueryVariants(query);
        var byRepo = new Dictionary<string, HfModel>(StringComparer.OrdinalIgnoreCase);
        var orderedModels = new List<HfModel>();

        foreach (string variantQuery in queryVariants)
        {
            string url = "https://huggingface.co/api/models?search=" + Uri.EscapeDataString(variantQuery)
                + "&limit=" + limit + "&full=true&blobs=true"
                + (sortKey == null ? string.Empty : "&sort=" + sortKey + "&direction=-1");
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
            using HttpResponseMessage response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
            List<HfModel>? batch = await JsonSerializer.DeserializeAsync<List<HfModel>>(stream, JsonOptions, ct);
            if (batch != null)
            {
                foreach (HfModel m in batch)
                {
                    if (!string.IsNullOrWhiteSpace(m.Id) && byRepo.TryAdd(m.Id, m))
                        orderedModels.Add(m);
                }
            }
            if (orderedModels.Count >= 3 || orderedModels.Count >= limit) break;
        }

        // Best-effort detail size hydration when HF search endpoint omits blob sizes on siblings.
        var toHydrate = orderedModels
            .Where(m => HasAnyWeightFile(m.Siblings) && (m.Siblings ?? new List<HfSibling>())
                .Where(s => IsSearchWeightFile(s.RFilename))
                .All(s => (s.Size ?? s.Lfs?.Size ?? 0) <= 0))
            .Take(6)
            .ToList();
        if (toHydrate.Count > 0)
        {
            using var gate = new SemaphoreSlim(4, 4);
            await Task.WhenAll(toHydrate.Select(async m =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    string detailUrl = "https://huggingface.co/api/models/" + m.Id + "?blobs=true";
                    using var detailReq = new HttpRequestMessage(HttpMethod.Get, detailUrl);
                    detailReq.Headers.UserAgent.ParseAdd("PaRuX/1.0");
                    using HttpResponseMessage detailResp = await _http.SendAsync(detailReq, ct);
                    if (!detailResp.IsSuccessStatusCode) return;
                    await using Stream ds = await detailResp.Content.ReadAsStreamAsync(ct);
                    HfModelDetail? detail = await JsonSerializer.DeserializeAsync<HfModelDetail>(ds, JsonOptions, ct);
                    if (detail != null && string.Equals(detail.Id, m.Id, StringComparison.OrdinalIgnoreCase) && detail.Siblings is { Count: > 0 })
                    {
                        m.Siblings = detail.Siblings;
                        // Never carry the search result's revision over a replacement
                        // file list: these bytes must have the same publisher witness.
                        m.Sha = string.Equals(detail.Id, m.Id, StringComparison.Ordinal) ? detail.Sha : null;
                        if (string.IsNullOrWhiteSpace(m.PipelineTag)) m.PipelineTag = detail.PipelineTag;
                        if ((m.Tags == null || m.Tags.Count == 0) && detail.Tags != null) m.Tags = detail.Tags;
                    }
                }
                catch { /* best-effort hydration; search still succeeds without per-repo sizes */ }
                finally { gate.Release(); }
            }));
        }

        var results = new List<ModelSearchResult>();
        foreach (HfModel model in orderedModels)
        {
            List<HfSibling> weightSiblings = (model.Siblings ?? new List<HfSibling>())
                .Where(s => IsSearchWeightFile(s.RFilename))
                .ToList();
            if (weightSiblings.Count == 0) continue;

            List<HfSibling> ggufSiblings = weightSiblings
                .Where(s => s.RFilename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var ambiguousGgufPaths = ggufSiblings.GroupBy(s => s.RFilename.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A browse estimate need not carry a download pin. It must not
            // claim a positive footprint where the same publisher listing
            // would reject the size or exact file identity during review.
            var ggufSizes = ggufSiblings.ToDictionary(s => s, s =>
                ModelDiscoveryIdentity.IsSafeRepoFilePath(s.RFilename) && !ambiguousGgufPaths.Contains(s.RFilename)
                    ? ReadPublisherPlanEntry(s).SizeBytes : 0L);

            List<ModelFileOption> files = weightSiblings
                .Select(s => new ModelFileOption
                {
                    // The source may be nested inside the HF repo, but PaRuX's local managed
                    // directory is intentionally flat. The source URL retains the repo path while
                    // the destination is always a simple basename validated again on POST.
                    FileName = Path.GetFileName(s.RFilename.Replace('\\', '/')),
                    SizeBytes = ggufSizes.TryGetValue(s, out long ggufBytes) ? ggufBytes : s.Size ?? s.Lfs?.Size ?? 0,
                    RepositoryPath = ModelDiscoveryIdentity.IsSafeRepoFilePath(s.RFilename)
                        && CorporateModelDownloadPolicy.IsTextGgufFileName(Path.GetFileName(s.RFilename))
                        && !GgufFileNaming.IsAuxiliaryHead(Path.GetFileName(s.RFilename))
                        && !GgufFileNaming.TryParseSplitPart(Path.GetFileName(s.RFilename), out _)
                        ? s.RFilename : null,
                    DownloadUrl = BuildHuggingFaceResolveUrl(model.Id, s.RFilename)
                })
                .Where(option => !string.IsNullOrWhiteSpace(option.FileName))
                .ToList();
            if (files.Count == 0) continue;

            IEnumerable<string> classifierTags = (model.Tags ?? Enumerable.Empty<string>())
                .Concat(string.IsNullOrWhiteSpace(model.PipelineTag) ? Enumerable.Empty<string>() : new[] { model.PipelineTag! });

            string author = model.Id.Contains('/') ? model.Id[..model.Id.IndexOf('/')] : string.Empty;
            results.Add(new ModelSearchResult
            {
                RepoId = model.Id,
                Author = author,
                Downloads = model.Downloads,
                Likes = model.Likes,
                GgufFiles = files,
                RepositoryRevision = ModelDiscoveryIdentity.IsSafeRepoId(model.Id)
                    ? ModelRevisionIdentity.Normalize(model.Sha) : null,
                // Grouped on the repository path, not the bare file name: a quant can sit in a folder
                // ("Q4_K_M/model-00001-of-00002.gguf") and the parts of one set share that folder.
                QuantChoices = ggufSiblings.Count > 0
                    ? ModelDownloadPlanner.BuildQuantChoices(
                        ggufSiblings.Select(s => new GgufSplitSetGrouper.Entry(
                            s.RFilename.Replace('\\', '/'), ggufSizes[s], null)))
                    : new List<ModelQuantChoice>(),
                Category = ModelCategoryClassifier.Classify(model.Id, files.Select(f => f.FileName), classifierTags)
            });
            if (results.Count >= limit) break;
        }

        // Sorted here too, so the order holds even when the server ignores the parameter.
        return sortKey switch
        {
            "downloads" => results.OrderByDescending(r => r.Downloads).ToList(),
            "likes" => results.OrderByDescending(r => r.Likes).ToList(),
            _ => results
        };
    }

    private static bool IsSearchWeightFile(string path) =>
        path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".nemo", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".pth", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase);

    private static bool HasAnyWeightFile(List<HfSibling>? siblings) =>
        siblings != null && siblings.Any(s => IsSearchWeightFile(s.RFilename));

    public Task<AiStorageBudgetStatus> GetBudgetAsync(long additionalBytes = 0) =>
        AiStorageBudget.GetStatusAsync(additionalBytes, ModelsDirectory, _destinationSpaceProvider);

    /// <summary>
    /// The models a runtime may load. A split set appears once, as its complete set, and an
    /// incomplete set does not appear at all: a partial set must never be offered for loading.
    /// </summary>
    public IReadOnlyList<ManagedModelInfo> ListManagedModels() => BuildLibrary(includeIncomplete: false);

    /// <summary>
    /// Every entry the library should show, including split sets that are missing parts. Those
    /// carry <see cref="ManagedModelInfo.SplitSet"/> with Complete = false and the missing indexes.
    /// </summary>
    public IReadOnlyList<ManagedModelInfo> ListManagedLibrary() => BuildLibrary(includeIncomplete: true);

    internal IReadOnlyList<ManagedModelInfo> ListManagedModelsForSplitUpdateReview(bool includeMissingSummaries = false) =>
        BuildLibrary(includeIncomplete: false, includeSplitUpdateReview: true, includeMissingSummaries: includeMissingSummaries);

    internal IReadOnlyList<ManagedModelInfo> ListManagedModelsForStarterAdvice(
        out IReadOnlyDictionary<ManagedModelInfo, ManagedSplitSetAdmission.ReviewSnapshot> recordedSplits)
    {
        // Keep the per-shard manifest identity in Core, tied to the exact same
        // inventory object. This is negative advisory evidence, never bytes or authorization.
        var captured = new Dictionary<ManagedModelInfo, ManagedSplitSetAdmission.ReviewSnapshot>(ReferenceEqualityComparer.Instance);
        var models = BuildLibrary(includeIncomplete: false, starterRecordedSplits: captured);
        recordedSplits = captured;
        return models;
    }

    private static IReadOnlyList<ManagedModelInfo> BuildLibrary(bool includeIncomplete, bool includeSplitUpdateReview = false,
        Dictionary<ManagedModelInfo, ManagedSplitSetAdmission.ReviewSnapshot>? starterRecordedSplits = null,
        bool includeMissingSummaries = false)
    {
        if (!Directory.Exists(ModelsDirectory)) return Array.Empty<ManagedModelInfo>();
        try
        {
            Dictionary<string, string> aliases = LoadAliases();
            Dictionary<string, string> repoIds = LoadRepoIds();
            ModelProvenanceManifestDocument provenance = ModelDownloadProvenanceManifestStore.Load(ModelsDirectory);
            var files = Directory.EnumerateFiles(ModelsDirectory, "*.gguf", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .ToList();
            ManagedModelInfo ToInfo(FileInfo info) => new()
            {
                FileName = info.Name, FilePath = info.FullName, SizeBytes = info.Length,
                LastWriteTimeUtc = info.LastWriteTimeUtc, Quantization = GgufFileNaming.QuantizationOrUnknown(info.Name),
                Alias = aliases.TryGetValue(info.Name, out string? alias) ? alias : null,
                RepoId = repoIds.TryGetValue(info.Name, out string? repoId) ? repoId : null,
                Provenance = provenance.Entries.TryGetValue(info.Name, out ModelDownloadProvenance? entry)
                    && IsCurrentFileIdentity(info, entry) ? entry : null
            };

            ManagedProjectorAdvisory.Observation ObserveProjectorIdentity(FileInfo info)
            {
                provenance.Entries.TryGetValue(info.Name, out ModelDownloadProvenance? entry);
                try
                {
                    const FileAttributes unavailable = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;
                    bool currentOrdinary = entry is not null && (info.Attributes & unavailable) == 0
                        && IsCurrentFileIdentity(info, entry);
                    return new(info.Name, entry, currentOrdinary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or System.Security.SecurityException or NotSupportedException)
                {
                    // Retain the raw pin so uncertainty cannot reopen legacy pairing.
                    return new(info.Name, entry, false);
                }
            }

            var projectors = files.Where(f => GgufFileNaming.IsProjector(f.Name))
                .Select(ObserveProjectorIdentity).ToArray();
            var byName = files.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
            var result = new List<ManagedModelInfo>();
            var splitMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var splitGroups = GgufSplitSetGrouper.Group(
                // Projectors are not split parts. Do not read their lengths again
                // outside the per-file advisory observation above.
                files.Where(f => !GgufFileNaming.IsProjector(f.Name))
                    .Select(f => new GgufSplitSetGrouper.Entry(f.Name, f.Length, null)));
            foreach (var group in splitGroups)
            {
                foreach (string name in group.Parts.Select(p => p.Path).Concat(group.ConflictingPaths))
                    splitMembers.Add(name);
                if (!group.Complete && !includeIncomplete) continue;

                ManagedModelInfo model = ToInfo(byName[group.Parts[0].Path]);
                model.SizeBytes = group.TotalBytes;
                model.Quantization = group.Quantization;
                model.SplitSet = new ManagedModelSplitInfo
                {
                    SetName = group.SetName,
                    PartCount = group.PartCount,
                    Complete = group.Complete,
                    PartFileNames = group.Parts.Select(p => p.Path).ToList(),
                    MissingPartIndexes = group.MissingPartIndexes.ToList()
                };
                var observations = group.Parts.Select(part => ObserveProjectorIdentity(byName[part.Path])).ToArray();
                if (group.Complete && (includeSplitUpdateReview || starterRecordedSplits is not null))
                {
                    var recorded = ManagedSplitSetAdmission.CaptureRecordedUpdateReview(observations);
                    if (includeSplitUpdateReview) model.SplitSet.UpdateReviewFingerprint = recorded?.Fingerprint();
                    if (recorded is not null) starterRecordedSplits?.Add(model, recorded);
                }
                model.ProjectorFileName = ManagedProjectorAdvisory.Choose(VisionProjectorManifest.Default,
                    observations, projectors, out bool observedRecordedPair, group.Complete);
                model.HasObservedRecordedProjectorPair = observedRecordedPair;
                result.Add(model);
            }

            // A projector is never listed as a model of its own. It is paired with the model of its family.
            foreach (FileInfo file in files.Where(f => !splitMembers.Contains(f.Name) && !GgufFileNaming.IsProjector(f.Name)))
            {
                ManagedModelInfo model = ToInfo(file);
                model.ProjectorFileName = ManagedProjectorAdvisory.Choose(VisionProjectorManifest.Default,
                    [ObserveProjectorIdentity(file)], projectors, out bool observedRecordedPair);
                model.HasObservedRecordedProjectorPair = observedRecordedPair;
                result.Add(model);
            }
            var ordered = result.OrderByDescending(m => m.LastWriteTimeUtc).ToList();
            if (includeSplitUpdateReview && includeMissingSummaries)
                ordered.AddRange(ManagedSplitSetAdmission.ObserveMissingRecordedUpdateSets(ModelsDirectory, splitGroups));
            return ordered;

        }
        catch { return Array.Empty<ManagedModelInfo>(); }
    }

    // Guards every read-modify-write of .aliases.json/.repo-ids.json. Concurrent downloads
    // (bounded by the download concurrency limit) can complete at nearly the same moment; without
    // this lock two completions each load the same on-disk dictionary and the later write silently
    // discards the earlier one's entry - a real, reproducible-under-load data-loss race, not merely
    // a test-isolation artifact.
    private static readonly object RepoMetadataLock = new();

    private static string AliasesPath => Path.Combine(ModelsDirectory, ".aliases.json");
    private static Dictionary<string, string> LoadAliases() => LoadAliasesFrom(ModelsDirectory);

    public static Dictionary<string, string>? ExportAliasesForBackup(string? modelsDirectory = null)
    {
        Dictionary<string, string> aliases = LoadAliasesFrom(modelsDirectory ?? ModelsDirectory);
        return aliases.Count == 0 ? null : aliases;
    }

    public static void ImportAliasesForBackup(Dictionary<string, string> aliases, string? modelsDirectory = null) =>
        ImportLabelsForBackup(aliases, modelsDirectory ?? ModelsDirectory, isAlias: true, undo: null);

    private static Dictionary<string, string> LoadAliasesFrom(string modelsDirectory)
    {
        try
        {
            string path = Path.Combine(modelsDirectory, ".aliases.json");
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch { return new(); }
    }

    private static string RepoIdsPath => Path.Combine(ModelsDirectory, ".repo-ids.json");
    private static Dictionary<string, string> LoadRepoIds() => LoadRepoIdsFrom(ModelsDirectory);

    private static Dictionary<string, string> LoadRepoIdsFrom(string modelsDirectory)
    {
        try
        {
            string path = Path.Combine(modelsDirectory, ".repo-ids.json");
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch { return new(); }
    }

    public static Dictionary<string, string>? ExportRepoIdsForBackup(string? modelsDirectory = null)
    {
        Dictionary<string, string> repoIds = LoadRepoIdsFrom(modelsDirectory ?? ModelsDirectory);
        return repoIds.Count == 0 ? null : repoIds;
    }

    public static void ImportRepoIdsForBackup(Dictionary<string, string> repoIds, string? modelsDirectory = null) =>
        ImportLabelsForBackup(repoIds, modelsDirectory ?? ModelsDirectory, isAlias: false, undo: null);

    internal static void ImportLabelsForBackup(Dictionary<string, string> labels, string directory,
        bool isAlias, BackupLabelUndo? undo)
    {
        byte[] replacement = JsonSerializer.SerializeToUtf8Bytes(labels);
        if (replacement.Length > MaximumBackupLabelBytes) throw new InvalidDataException("A model label map is too large to restore.");
        lock (RepoMetadataLock)
        {
            string root = Path.GetFullPath(directory);
            if (CorporatePackagePathObservation.InspectDirectoryChain(root) == DirectoryObservation.Unconfirmed)
                throw new IOException("Model label storage is not an ordinary local directory.");
            Directory.CreateDirectory(root);
            RequireOrdinaryLabelDirectory(root);
            string path = Path.Combine(root, isAlias ? ".aliases.json" : ".repo-ids.json");
            var before = ReadLabelObservation(path);
            if (SameLabelBytes(before?.Bytes, replacement)) return;
            PublishLabelBytes(path, before, replacement);
            // Register before any post-commit I/O. If capture is interrupted or
            // not exact, this forward write must not permit a green rollback.
            undo?.Record(path, before, replacement);
        }
    }

    private const int MaximumBackupLabelBytes = 4 * 1024 * 1024;
    internal sealed record BackupLabelObservation(byte[] Bytes, DateTime WriteUtc, DateTime CreationUtc);
    private static bool SameLabelBytes(byte[]? x, byte[]? y) =>
        x is null ? y is null : y is not null && x.AsSpan().SequenceEqual(y);
    private static bool SameLabelObservation(BackupLabelObservation? x, BackupLabelObservation? y) =>
        x?.WriteUtc == y?.WriteUtc && x?.CreationUtc == y?.CreationUtc && SameLabelBytes(x?.Bytes, y?.Bytes);

    private static void RequireOrdinaryLabelDirectory(string directory)
    {
        if (CorporatePackagePathObservation.InspectDirectoryChain(directory) != DirectoryObservation.Ordinary)
            throw new IOException("Model label storage is not an ordinary local directory.");
    }

    private static BackupLabelObservation? ReadLabelObservation(string path)
    {
        RequireOrdinaryLabelDirectory(Path.GetDirectoryName(path)!);
        FileInfo first = new(path);
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0
                || first.Length > MaximumBackupLabelBytes)
                throw new IOException("A model label map is unavailable or exceeds its backup limit.");
        }
        catch (FileNotFoundException) { return null; }

        long length = first.Length;
        DateTime write = first.LastWriteTimeUtc, created = first.CreationTimeUtc;
        // Reuse the existing owned, regular-file-only bounded local backup reader.
        byte[]? bytes = LocalAiPaths.ReadBackupConfigBytes(path);
        FileInfo last = new(path);
        if (bytes is null || !last.Exists || bytes.LongLength != length || last.Length != length
            || last.LastWriteTimeUtc != write || last.CreationTimeUtc != created
            || (last.Attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0)
            throw new IOException("A model label map changed while it was being reviewed.");
        return new(bytes, write, created);
    }

    private static void PublishLabelBytes(string path, BackupLabelObservation? expected, byte[]? bytes)
    {
        if (bytes is null)
        {
            if (!SameLabelObservation(expected, ReadLabelObservation(path)))
                throw new IOException("Model labels changed; the later edit was not overwritten.");
            if (expected is not null) File.Delete(path);
            return;
        }

        string stage = path + "." + Guid.NewGuid().ToString("N") + ".import-tmp";
        bool ownStage = false;
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownStage = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!SameLabelObservation(expected, ReadLabelObservation(path)))
                throw new IOException("Model labels changed; the later edit was not overwritten.");
            File.Move(stage, path, overwrite: expected is not null);
            ownStage = false;
        }
        finally
        {
            if (ownStage && CorporatePackagePathObservation.InspectDirectoryChain(Path.GetDirectoryName(path)!) == DirectoryObservation.Ordinary)
            {
                try { File.Delete(stage); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Local byte-exact undo for only the model label writes this restore made.</summary>
    internal sealed class BackupLabelUndo
    {
        private sealed record Write(string Path, BackupLabelObservation? Before, BackupLabelObservation? Published);
        private readonly List<Write> _writes = [];

        internal void Record(string path, BackupLabelObservation? before, byte[] replacement)
        {
            int index = _writes.Count;
            _writes.Add(new(path, before, null));
            if (ReadLabelObservation(path) is not { } after || !SameLabelBytes(after.Bytes, replacement))
                throw new IOException("The imported model label map could not be confirmed.");
            _writes[index] = new(path, before, after);
        }

        internal void Restore()
        {
            lock (RepoMetadataLock)
            {
                // Both label maps represent the same reviewed restore. Confirm
                // all owned outputs before rolling back either map.
                foreach (Write write in _writes)
                    if (write.Published is null || !SameLabelObservation(write.Published, ReadLabelObservation(write.Path)))
                        throw new IOException("Local model labels changed after restore started; model label rollback is unconfirmed.");
                foreach (Write write in _writes)
                    PublishLabelBytes(write.Path, write.Published, write.Before?.Bytes);
            }
        }
    }

    public static ModelProvenanceManifestDocument? ExportModelProvenanceForBackup(string? modelsDirectory = null)
    {
        ModelProvenanceManifestDocument document = ModelDownloadProvenanceManifestStore.Export(modelsDirectory ?? ModelsDirectory);
        return document.Entries.Count == 0 ? null : document;
    }

    internal static void ValidateModelProvenanceBackup(ModelProvenanceManifestDocument document) =>
        ModelDownloadProvenanceManifestStore.ValidateDocument(document);

    public static async Task<int> ImportModelProvenanceForBackupAsync(
        ModelProvenanceManifestDocument document, string? modelsDirectory, CancellationToken cancellationToken)
    {
        int? importedEntryCount = await ModelDownloadProvenanceManifestStore.ImportAsync(
            modelsDirectory ?? ModelsDirectory, document, cancellationToken).ConfigureAwait(false);
        if (importedEntryCount is null)
            throw new InvalidDataException("The backup contains an invalid model provenance manifest.");
        return importedEntryCount.Value;
    }

    private static bool IsCurrentFileIdentity(FileInfo info, ModelDownloadProvenance provenance) =>
        info.Length == provenance.SizeBytes && info.LastWriteTimeUtc == provenance.FileLastWriteUtc;

    internal ManagedModelAliasReceipt SetReviewedAlias(ManagedModelAliasReview review, CancellationToken ct)
    {
        lock (RepoMetadataLock)
            return ReviewedManagedAliasStore.Apply(ModelsDirectory, review, ct);
    }

    public ManagedModelInfo SetAlias(string fileName, string? alias)
    {
        string path = ResolveManagedModelPath(fileName);
        Directory.CreateDirectory(ModelsDirectory);
        Dictionary<string, string> aliases;
        lock (RepoMetadataLock)
        {
            aliases = new(LoadAliases());
            if (string.IsNullOrWhiteSpace(alias)) aliases.Remove(fileName);
            else aliases[fileName] = alias.Trim();
            File.WriteAllText(AliasesPath, JsonSerializer.Serialize(aliases));
        }

        FileInfo info = new(path);
        return new ManagedModelInfo
        {
            FileName = info.Name, FilePath = info.FullName, SizeBytes = info.Length,
            LastWriteTimeUtc = info.LastWriteTimeUtc, Quantization = GgufFileNaming.QuantizationOrUnknown(info.Name),
            Alias = aliases.TryGetValue(info.Name, out string? saved) ? saved : null,
            RepoId = LoadRepoIds().TryGetValue(info.Name, out string? repoId) ? repoId : null,
            Provenance = ModelDownloadProvenanceManifestStore.Get(ModelsDirectory, info.Name) is { } provenance
                && IsCurrentFileIdentity(info, provenance) ? provenance : null
        };
    }

    /// <summary>
    /// The path a runtime may open. A split part is refused unless its whole set is present, so a
    /// partial set cannot be loaded even when a caller holds the name of one of its parts.
    /// </summary>
    public static string ResolveManagedModelPath(string fileName)
    {
        string path = ResolveManagedFilePath(fileName);
        if (GgufFileNaming.TryParseSplitPart(fileName, out _))
        {
            GgufSplitSetGrouper.SetGroup? splitSet = FindSplitSet(fileName);
            if (splitSet is { Complete: false })
                throw new InvalidDataException("This split model is incomplete: missing part "
                    + string.Join(", ", splitSet.MissingPartIndexes) + " of " + splitSet.PartCount
                    + ". Download the missing parts before loading it.");
        }
        return path;
    }

    private static string ResolveManagedFilePath(string fileName)
    {
        if (!PaRuXPathSafety.IsSimpleFileName(fileName)
            || !fileName!.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only a file name ending in .gguf can be referenced in the managed library.");
        string safeName = fileName;
        string path = Path.GetFullPath(Path.Combine(ModelsDirectory, safeName));
        if (!PaRuXPathSafety.IsWithin(ModelsDirectory, path))
            throw new InvalidDataException("The model path is outside PaRuX's managed library.");
        if (!File.Exists(path)) throw new FileNotFoundException("That model is not in the Managed Model Library.", path);
        return path;
    }

    /// <summary>The split set that <paramref name="fileName"/> belongs to in the flat library, or null.</summary>
    private static GgufSplitSetGrouper.SetGroup? FindSplitSet(string fileName)
    {
        if (!Directory.Exists(ModelsDirectory)) return null;
        var files = Directory.EnumerateFiles(ModelsDirectory, "*.gguf", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .Select(f => new GgufSplitSetGrouper.Entry(f.Name, f.Length, null));
        foreach (GgufSplitSetGrouper.SetGroup group in GgufSplitSetGrouper.Group(files))
        {
            if (group.Parts.Any(p => string.Equals(p.Path, fileName, StringComparison.OrdinalIgnoreCase))
                || group.ConflictingPaths.Any(p => string.Equals(p, fileName, StringComparison.OrdinalIgnoreCase)))
                return group;
        }
        return null;
    }

    public bool DeleteManagedModel(string fileName)
    {
        string path;
        try { path = ResolveManagedFilePath(fileName); }
        catch (FileNotFoundException) { return false; }

        // A split set is removed as a whole, complete or not, so no orphan part is left behind to be
        // mistaken for a model later. Only files inside the managed library are touched.
        List<string> names = new() { Path.GetFileName(path) };
        GgufSplitSetGrouper.SetGroup? splitSet = FindSplitSet(fileName);
        if (splitSet != null) names = splitSet.Parts.Select(p => p.Path).Concat(splitSet.ConflictingPaths).ToList();
        foreach (string name in names) File.Delete(Path.Combine(ModelsDirectory, name));

        lock (RepoMetadataLock)
        {
            foreach (string name in names)
            {
                try
                {
                    Dictionary<string, string> aliases = new(LoadAliases());
                    if (aliases.Remove(name)) File.WriteAllText(AliasesPath, JsonSerializer.Serialize(aliases));
                }
                catch { }
                try
                {
                    Dictionary<string, string> repoIds = new(LoadRepoIds());
                    if (repoIds.Remove(name)) File.WriteAllText(RepoIdsPath, JsonSerializer.Serialize(repoIds));
                }
                catch { }
                try { ModelDownloadProvenanceManifestStore.Remove(ModelsDirectory, name); } catch { }
            }
        }
        return true;
    }

    public ManagedModelInfo ImportManagedModel(string sourcePath, string? fileName = null)
    {
        bool corporate = CorporateMode.IsActive;
        if (corporate && !CorporateModelImportPolicy.IsMaterializedLocalSource(sourcePath))
            throw new InvalidDataException("Choose a GGUF already available on a local drive.");
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("The selected model file was not found.", sourcePath);
        if (!sourcePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only .gguf model files can be imported.");
        // The source path is a real path the user picked, so its file name is taken from it; an
        // explicit destination name, however, is caller-supplied and has to survive the simple-name
        // rules on every platform, not just the one this happens to be running on.
        string safeName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(sourcePath) : fileName;
        if (!PaRuXPathSafety.IsSimpleFileName(safeName)
            || !safeName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The destination must be a simple .gguf file name.");
        if (corporate)
        {
            long bytes = new FileInfo(sourcePath).Length;
            if (!CorporateModelImportPolicy.IsAcceptableModel(safeName, bytes)
                || !CorporateModelImportPolicy.IsMaterializedLocalSource(sourcePath)
                || !CorporateModelImportPolicy.HasGgufHeader(sourcePath))
                throw new InvalidDataException(
                    "This file is not a valid text GGUF candidate (name, size or GGUF signature). Choose a different model.");
        }
        Directory.CreateDirectory(ModelsDirectory);
        string destination = Path.GetFullPath(Path.Combine(ModelsDirectory, safeName));
        if (!PaRuXPathSafety.IsWithin(ModelsDirectory, destination))
            throw new InvalidDataException("The destination is outside PaRuX's managed library.");
        if (File.Exists(destination)) throw new InvalidOperationException("A managed model with that file name already exists.");

        // A multi-GB GGUF must never appear in the visible managed library halfway through
        // import. Stage into a unique non-GGUF file on the SAME filesystem, verify its
        // length, then publish atomically without overwriting another model. On disk-full,
        // revoked permissions or a failed read, clean the staging file in finally.
        string staging = Path.Combine(ModelsDirectory, ".model-import-" + Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            // The picker and header check are not source leases. Recheck before copying.
            if (corporate && !CorporateModelImportPolicy.IsMaterializedLocalSource(sourcePath))
                throw new InvalidDataException("The selected local model could not be verified before copying.");
            using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1024 * 1024, options: FileOptions.SequentialScan))
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1024 * 1024, options: FileOptions.SequentialScan))
            {
                long expected = input.Length;
                input.CopyTo(output, bufferSize: 1024 * 1024);
                output.Flush(flushToDisk: true);
                if (output.Length != expected)
                    throw new InvalidDataException("The selected model changed while copying. No incomplete model was published.");
            }
            // File.Move without overwrite fails closed if another import claimed this name.
            File.Move(staging, destination);
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); }
            catch (IOException) { /* orphan .partial is not a usable model */ }
            catch (UnauthorizedAccessException) { /* cleanup can be retried manually */ }
        }

        FileInfo info = new(destination);
        return new ManagedModelInfo
        {
            FileName = info.Name, FilePath = info.FullName, SizeBytes = info.Length,
            LastWriteTimeUtc = info.LastWriteTimeUtc, Quantization = GgufFileNaming.QuantizationOrUnknown(info.Name)
        };
    }

    public async Task<ModelRepoDetails> GetLicenseAsync(string repoId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoId)) return new ModelRepoDetails();

        // The license check needs publisher metadata, not the README displayed in full details.
        HfModelDetail? detail = await FetchHfModelDetailAsync(repoId, ct);
        return new ModelRepoDetails
        {
            RepoId = detail?.Id ?? repoId,
            License = detail?.CardData != null ? DatasetDownloadService.NormalizeLicense(detail.CardData.License) : null,
            Revision = ModelRevisionIdentity.Normalize(detail?.Sha)
        };
    }

    /// <summary>The Hugging Face repository a managed file was downloaded from, or null when unknown (imported / user-placed files).</summary>
    internal static string? RepoIdFor(string fileName) =>
        LoadRepoIds().TryGetValue(Path.GetFileName(fileName), out string? repo) && !string.IsNullOrWhiteSpace(repo) ? repo : null;

    /// <summary>Read-only listing of the GGUF files of one repository (name, size). Nothing is downloaded.</summary>
    internal async Task<IReadOnlyList<(string FileName, long SizeBytes)>> ListRepoGgufFilesAsync(string repoId, CancellationToken ct)
    {
        string[] repoParts = (repoId ?? string.Empty).Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (repoParts.Length != 2 || repoParts.Any(part => !IsSafeRepoPart(part)))
            return Array.Empty<(string, long)>();
        HfModelDetail? detail = await FetchHfModelDetailAsync(repoParts[0] + "/" + repoParts[1], ct).ConfigureAwait(false);
        return (detail?.Siblings ?? new List<HfSibling>())
            .Where(s => s.RFilename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            .Select(s => (s.RFilename.Replace('\\', '/'), s.Size ?? s.Lfs?.Size ?? 0L))
            .ToList();
    }

    private const int MaxHubApiRedirects = 3;

    private async Task<HfModelDetail?> FetchHfModelDetailAsync(string repoId, CancellationToken ct,
        RuntimeDependencyInternetAdmission? planInternet = null, bool strictManual = false, bool requireUngated = false, bool exactWholeResponse = false)
    {
        HttpClient transport = requireUngated ? RequireAnonymousGuidedTransport() : strictManual ? _manualPublicMetadata : _http;
        if (strictManual && (transport.DefaultRequestHeaders.Authorization is not null
            || transport.DefaultRequestHeaders.Contains("Cookie")))
            throw new InvalidDataException(ManualListingUnavailable);
        // Redirects are followed by hand (the client disables them for the file transfer). Hugging Face
        // answers a renamed repository (for example Comfy-Org/Qwen-Image_ComfyUI) with 307 and a relative
        // Location; without following it every such repository failed with a 500. Only huggingface.co
        // over https is followed, with a small hop limit.
        // The exact listing reads headers first. HttpClient.Timeout alone would
        // leave its body and any redirect chain outside the intended deadline.
        using CancellationTokenSource? deadline = strictManual ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        deadline?.CancelAfter(ManualPublicListingDeadline);
        CancellationToken network = deadline?.Token ?? ct;
        try
        {
            Uri uri = new("https://huggingface.co/api/models/" + repoId + "?blobs=true");
            for (int hop = 0; ; hop++)
            {
                using HttpRequestMessage request = new(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
                if (strictManual) request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                using HttpResponseMessage response = await StartPlanOperation(planInternet,
                    () => transport.SendAsync(request,
                        strictManual ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, network), network);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (exactWholeResponse) throw new InvalidDataException(ManualListingUnavailable);
                    Uri next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (hop >= MaxHubApiRedirects
                        || next.Scheme != Uri.UriSchemeHttps
                        || !string.Equals(next.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase)
                        || !next.AbsolutePath.StartsWith("/api/models/", StringComparison.Ordinal)
                        || strictManual && (!next.IsDefaultPort || !string.IsNullOrEmpty(next.UserInfo)))
                        throw new HttpRequestException("Model Hub redirected the repository lookup somewhere PaRuX will not follow.");
                    uri = next;
                    continue;
                }
                if (strictManual && (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > ManualListingByteLimit))
                    throw new InvalidDataException(ManualListingUnavailable);
                if (exactWholeResponse && (response.StatusCode != HttpStatusCode.OK
                    || response.RequestMessage?.RequestUri is { } final && final != uri
                    || response.Headers.NonValidated.Contains("Content-Range")
                    || response.Content.Headers.NonValidated.Contains("Content-Range")))
                    throw new InvalidDataException(ManualListingUnavailable);
                response.EnsureSuccessStatusCode();
                await using Stream stream = await response.Content.ReadAsStreamAsync(network);
                if (!strictManual)
                    return await JsonSerializer.DeserializeAsync<HfModelDetail>(stream, JsonOptions, network);
                using var observed = exactWholeResponse ? new BoundedReadStream(stream, ManualListingByteLimit) : null;
                HfModelDetail detail = await ReadStrictManualListingAsync(observed ?? stream, network, requireUngated).ConfigureAwait(false);
                if (observed is not null && response.Content.Headers.ContentLength is { } declared && declared != observed.BytesRead)
                    throw new InvalidDataException(ManualListingUnavailable);
                network.ThrowIfCancellationRequested();
                return detail;
            }
        }
        catch (OperationCanceledException) when (deadline?.IsCancellationRequested == true && !ct.IsCancellationRequested
            && planInternet?.IsCurrent != false)
        { throw new InvalidDataException(ManualListingUnavailable); }
    }

    /// <summary>
    /// Plans one quantisation of a split model from the repository listing. Read-only: nothing is
    /// downloaded or written. The plan lists every part with its size and digest, and says which
    /// parts are missing when the set is incomplete.
    /// </summary>
    public Task<ModelDownloadPlan> PlanModelDownloadAsync(
        string repoId, string? quantization, CancellationToken ct, string? setName = null,
        string? directory = null, int? partCount = null) =>
        ReadDownloadPlanAsync(repoId, quantization, ct, setName, directory, partCount, null);

    internal async Task<ModelDownloadPlan> PlanGuidedTextWeightsAsync(
        string repoId, string? quantization, CancellationToken ct, string? setName, string? directory, int? partCount,
        RuntimeDependencyInternetAdmission internet)
    {
        RequireGuidedTextSelection(setName, directory, partCount);
        return (await ReadDownloadPlanObservationAsync(repoId, quantization, ct, setName, directory, partCount, internet,
            strictManual: false, textWeightsOnly: true).ConfigureAwait(false)).Plan;
    }

    // Existing anonymous/ungated publisher resolver plus exact paged tree
    // verification, without ever entering any download planner dispatch path.
    internal async Task<ModelDownloadPlan> ReadVerifiedManagedSplitPublisherAsync(string repoId, string setName,
        string directory, int partCount, RuntimeDependencyInternetAdmission internet, CancellationToken ct)
    {
        RequireGuidedTextSelection(setName, directory, partCount);
        ModelDownloadPlan initial = (await ReadDownloadPlanObservationAsync(repoId, null, ct, setName, directory, partCount,
            internet, strictManual: false, textWeightsOnly: true, exactWholeResponse: true).ConfigureAwait(false)).Plan;
        if (!initial.Complete || initial.PartCount != partCount || initial.Parts.Count != partCount)
            return initial; // The owner comparison reports the changed/incomplete layout.
        await GuidedGgufPublisherTree.VerifyAsync(RequireAnonymousGuidedTransport(), initial, ct,
            send => StartPlanOperation(internet, send, ct), requireExactSplitLayout: true).ConfigureAwait(false);
        CheckPlanInternet(internet, ct);
        return initial;
    }

    private static void RequireGuidedTextSelection(string? setName, string? directory, int? partCount)
    {
        if (partCount is not (>= 1 and <= 120) || string.IsNullOrWhiteSpace(setName) || directory is null)
            throw new InvalidDataException("An exact guided text-weight selection is required. Nothing was downloaded.");
    }

    private async Task<ModelDownloadPlan> ReadDownloadPlanAsync(
        string repoId, string? quantization, CancellationToken ct, string? setName,
        string? directory, int? partCount, RuntimeDependencyInternetAdmission? planInternet) =>
        (await ReadDownloadPlanObservationAsync(repoId, quantization, ct, setName, directory, partCount,
            planInternet, strictManual: false).ConfigureAwait(false)).Plan;

    private async Task<(ModelDownloadPlan Plan, ManualPublisherLicense? Terms)> ReadDownloadPlanObservationAsync(
        string repoId, string? quantization, CancellationToken ct, string? setName,
        string? directory, int? partCount, RuntimeDependencyInternetAdmission? planInternet, bool strictManual,
        bool textWeightsOnly = false, bool exactWholeResponse = false)
    {
        string[] repoParts = (repoId ?? string.Empty).Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (repoParts.Length != 2 || repoParts.Any(part => !IsSafeRepoPart(part)))
            throw new InvalidDataException("repoId must be a simple Hugging Face owner/repository id.");
        string safeRepoId = repoParts[0] + "/" + repoParts[1];

        HfModelDetail? detail = await FetchHfModelDetailAsync(safeRepoId, ct, planInternet,
            strictManual: strictManual || textWeightsOnly, requireUngated: textWeightsOnly, exactWholeResponse: exactWholeResponse);
        if (detail != null && !string.Equals(detail.Id, safeRepoId, textWeightsOnly
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The publisher listing did not identify the requested repository.");
        string? revision = ModelRevisionIdentity.Normalize(detail?.Sha);
        IEnumerable<GgufSplitSetGrouper.Entry> entries = (detail?.Siblings ?? new List<HfSibling>())
            .Where(s => s.RFilename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            .Select(ReadPublisherPlanEntry);
        ModelDownloadPlan plan = ModelDownloadPlanner.Plan(safeRepoId, revision, entries, quantization,
            setName: setName, directory: directory, partCount: partCount, textWeightsOnly: textWeightsOnly);
        plan.SupportsExpectedPublisherFiles = !strictManual;
        ManualPublisherLicense? terms = strictManual || textWeightsOnly ? ReadManualPublisherTerms(detail?.CardData) : null;
        if (textWeightsOnly)
        {
            if (detail is null || ModelLicenseReviewRules.RequiresReview(terms?.Declared, metadataRetrieved: true)
                || !GeneralChatPublisherPipeline.AllowsGeneralChat(detail.PipelineTag)
                || plan.Parts.Any(part => ModelLaneClassifier.Assign(safeRepoId, part.RepoFilePath, detail.Tags).Lane
                    != ModelContentProfileIds.Standard))
                throw new InvalidDataException("The publisher no longer confirms Standard text weights under permissive terms. Nothing was downloaded.");
            plan.TextWeightsPublisherDeclaredLicense = terms!.Declared;
        }
        return (plan, terms);
    }

    private static GgufSplitSetGrouper.Entry ReadPublisherPlanEntry(HfSibling file)
    {
        HfLfs? lfs = file.Lfs;
        string? hash = ModelDiscoveryIdentity.NormalizeSha256(lfs?.Sha256);
        string? oid = ModelDiscoveryIdentity.NormalizeSha256(lfs?.Oid);
        long? lfsSize = lfs?.Size;
        long size = file.Size ?? lfsSize ?? 0;
        // A contradictory field never becomes a usable pin. Leave the file in the
        // read-only plan so an exact path cannot silently fall back to another entry.
        if (lfs?.Sha256 != null && hash == null || lfs?.Oid != null && oid == null
            || hash != null && oid != null && hash != oid
            || file.Size.HasValue && lfsSize.HasValue && file.Size != lfsSize
            || size <= 0)
            return new GgufSplitSetGrouper.Entry(file.RFilename.Replace('\\', '/'), 0, null);
        return new GgufSplitSetGrouper.Entry(file.RFilename.Replace('\\', '/'), size, hash ?? oid);
    }

    /// <summary>
    /// Starts a reviewed plan in the managed library. Exact publisher pins are mandatory for all
    /// selected parts and the projector. A successful empty result means all bytes were verified
    /// in place. If a transfer cannot be queued, jobs already queued by this request are cancelled.
    /// </summary>
    public Task<IReadOnlyList<ModelDownloadStatus>> StartModelDownloadPlanAsync(
        string repoId, string? quantization, ModelDownloadLicenseEvidence? licenseEvidence, CancellationToken ct,
        string? setName = null, string? expectedRevision = null, string? directory = null, int? partCount = null,
        IReadOnlyList<RecommendedModelPublisherFile>? expectedPublisherFiles = null) =>
        StartModelDownloadPlanAsync(repoId, quantization, licenseEvidence, ct, setName, expectedRevision,
            directory, partCount, expectedPublisherFiles, null);

    internal Task<IReadOnlyList<ModelDownloadStatus>> StartPublisherPinnedDownloadPlanAsync(
        ModelDownloadPlanRequest request, RuntimeDependencyInternetAdmission internet, CancellationToken ct,
        bool textWeightsOnly = false) =>
        StartModelDownloadPlanAsync(request.RepoId, request.Quantization, request.LicenseEvidence, ct,
            request.SetName, request.Revision, request.Directory, request.PartCount,
            request.ExpectedPublisherFiles ?? throw new InvalidDataException("A reviewed publisher file inventory is required."), internet,
            textWeightsOnly: textWeightsOnly);

    private async Task<IReadOnlyList<ModelDownloadStatus>> StartModelDownloadPlanAsync(
        string repoId, string? quantization, ModelDownloadLicenseEvidence? licenseEvidence, CancellationToken ct,
        string? setName, string? expectedRevision, string? directory, int? partCount,
        IReadOnlyList<RecommendedModelPublisherFile>? expectedPublisherFiles, RuntimeDependencyInternetAdmission? planInternet,
        ManualReview? manualReview = null, bool textWeightsOnly = false)
    {
        if (textWeightsOnly)
        {
            RequireGuidedTextSelection(setName, directory, partCount);
            if (manualReview is not null || expectedPublisherFiles is null || planInternet is null)
                throw new InvalidDataException("An exact guided text-weight review is required. Nothing was downloaded.");
        }
        if (!ModelRevisionIdentity.IsValid(expectedRevision))
            throw new InvalidDataException("A valid reviewed repository revision is required before downloading this set.");
        var expectedPins = expectedPublisherFiles == null ? null : SnapshotExpectedPublisherPins(expectedPublisherFiles);
        (ModelDownloadPlan plan, ManualPublisherLicense? observedTerms) = await ReadDownloadPlanObservationAsync(
            repoId, quantization, ct, setName, directory, partCount, planInternet, strictManual: manualReview is not null,
            textWeightsOnly: textWeightsOnly);
        if (!string.Equals(ModelRevisionIdentity.Normalize(expectedRevision), plan.Revision, StringComparison.Ordinal))
            throw new InvalidDataException("The repository revision changed after review. Refresh the plan and review the current terms before downloading.");
        if (textWeightsOnly && (licenseEvidence is not { MetadataStatus: ModelLicenseMetadataStatus.Declared, ReviewRequired: false }
            || !string.Equals(licenseEvidence.PublisherDeclaredLicense, plan.TextWeightsPublisherDeclaredLicense, StringComparison.Ordinal)))
            throw new InvalidDataException("The publisher licence changed after the guided review. Nothing was downloaded.");
        if (!plan.Complete)
        {
            string detail = plan.ConflictingPaths.Count > 0
                ? "conflicting parts: " + string.Join(", ", plan.ConflictingPaths)
                : "missing part(s) " + string.Join(", ", plan.MissingPartIndexes);
            throw new InvalidDataException("The split set is incomplete in the repository (" + detail + "). Nothing was downloaded.");
        }
        if (string.IsNullOrEmpty(plan.Revision))
            throw new InvalidDataException("The repository did not report a commit, so the parts cannot be pinned to one revision. Nothing was downloaded.");

        // The projector travels with the model as a second file, so it is planned and admitted like a part.
        var files = plan.Parts.Concat(plan.Projector != null ? new[] { plan.Projector } : Array.Empty<ModelDownloadPlanFile>()).ToList();
        if (CorporateMode.IsActive && (!CorporateMode.ModelDownloadsAllowed
            || files.Any(file => !CorporateModelDownloadPolicy.IsTextGgufFileName(file.FileName))))
            throw new InvalidDataException("Corporate Lite can download text GGUF models only when the model-download launcher is enabled. Vision projectors/media are not supported.");
        if (files.Count == 0
            || files.Any(file => !ModelDownloadProvenanceManifestStore.IsSafeFileName(file.FileName)
                || file.SizeBytes <= 0 || file.SizeBytes > _maximumSingleDownloadBytes
                || !VerifiedDownload.IsValidSha256(file.Sha256))
            || files.Select(file => file.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidDataException("Every planned model file requires a distinct safe name, a supported exact size and publisher SHA-256. Nothing was downloaded.");

        // An optional client inventory is an equality constraint only. No path, URL, size or
        // hash from the client becomes queue input; the verified provider plan below is reused.
        if (expectedPins != null && (files.Count != expectedPins.Count
            || files.Any(file => !expectedPins.TryGetValue(file.RepoFilePath, out var pin)
                || !string.Equals(file.RepoFilePath, pin.Path, StringComparison.Ordinal)
                || file.SizeBytes != pin.SizeBytes
                || !string.Equals(ModelDiscoveryIdentity.NormalizeSha256(file.Sha256), pin.Sha256, StringComparison.Ordinal))))
            throw new InvalidDataException("The publisher file set changed after review. Refresh the plan and review it again. Nothing was downloaded.");

        // A guided download requires a complete immutable publisher tree, not
        // just the matching prefix from repository details. Legacy/manual starts
        // without reviewed publisher pins keep their existing behavior.
        if (manualReview is not null)
            licenseEvidence = MatchManualReview(manualReview, plan, files, observedTerms, licenseEvidence);
        else if (expectedPins != null)
            await GuidedGgufPublisherTree.VerifyAsync(textWeightsOnly ? RequireAnonymousGuidedTransport() : _metadataProbe, plan, ct,
                planInternet is null ? null : send => StartPlanOperation(planInternet, send, ct)).ConfigureAwait(false);

        string planKey = CreatePlanDownloadKey(plan, files) + (textWeightsOnly ? ":guided-text-weights" : ":verified");
        PlanStartSlot startSlot = AcquirePlanStartSlot(planKey);
        try
        {
            await startSlot.Gate.WaitAsync(ct);
            try
            {
                CheckPlanInternet(planInternet, ct);
                CheckManualReviewAtDispatch(manualReview);
                if (FindInFlightPlanJobs(planKey, planInternet, manualReview?.Id) is { } existingJobs) return existingJobs;
                _planDownloadJobs.TryRemove(planKey, out _);
                return await StartModelDownloadPlanCoreAsync(plan, files, planKey, licenseEvidence, ct, planInternet, manualReview);
            }
            finally { startSlot.Gate.Release(); }
        }
        finally { ReleasePlanStartSlot(planKey, startSlot); }
    }

    private static Dictionary<string, (string Path, long SizeBytes, string Sha256)> SnapshotExpectedPublisherPins(
        IReadOnlyList<RecommendedModelPublisherFile> expected)
    {
        // Discovery admits at most 120 model rows from a repository; one projector may accompany the set.
        if (expected.Count is < 1 or > 121)
            throw new InvalidDataException("A bounded, non-empty reviewed publisher file set is required.");

        var snapshot = new Dictionary<string, (string Path, long SizeBytes, string Sha256)>(StringComparer.OrdinalIgnoreCase);
        foreach (RecommendedModelPublisherFile entry in expected)
        {
            string? digest = ModelDiscoveryIdentity.NormalizeSha256(entry?.Sha256);
            if (entry == null || !ModelDiscoveryIdentity.IsSafeRepoFilePath(entry.Path)
                || entry.SizeBytes <= 0 || digest == null
                || !snapshot.TryAdd(entry.Path, (entry.Path, entry.SizeBytes, digest)))
                throw new InvalidDataException("The reviewed publisher file set contains an invalid or duplicate pin.");
        }
        return snapshot;
    }

    /// <summary>A start gate shared by the starts of one plan. Users counts the starts that hold or wait for it.</summary>
    private sealed class PlanStartSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private PlanStartSlot AcquirePlanStartSlot(string planKey)
    {
        lock (_planDownloadStartSlots)
        {
            if (!_planDownloadStartSlots.TryGetValue(planKey, out PlanStartSlot? slot))
            {
                slot = new PlanStartSlot();
                _planDownloadStartSlots[planKey] = slot;
            }
            slot.Users++;
            return slot;
        }
    }

    private void ReleasePlanStartSlot(string planKey, PlanStartSlot slot)
    {
        lock (_planDownloadStartSlots)
        {
            if (--slot.Users == 0) _planDownloadStartSlots.Remove(planKey);
        }
    }

    /// <summary>Test seam: how many plan start gates are registered. Zero once no start is in progress.</summary>
    internal Action<string>? BeforeMediaPlacementPublishForTests { get; init; }
    internal Action? BeforeLandedSplitVerificationForTests { get; init; }

    internal int PlanStartSlotCountForTests
    {
        get { lock (_planDownloadStartSlots) return _planDownloadStartSlots.Count; }
    }

    private async Task<IReadOnlyList<ModelDownloadStatus>> StartModelDownloadPlanCoreAsync(
        ModelDownloadPlan plan, IReadOnlyList<ModelDownloadPlanFile> files, string planKey,
        ModelDownloadLicenseEvidence? licenseEvidence, CancellationToken ct, RuntimeDependencyInternetAdmission? planInternet,
        ManualReview? manualReview)
    {
        List<ModelDownloadPlanFile> toFetch;
        IReadOnlyList<string> alreadyLanded;
        using (PlannedModelReadSet reuse = await ReadPlannedModelSetAsync(files, allowMissing: true, ct)
            .ConfigureAwait(false))
        {
            reuse.RequireCurrentPaths();
            CheckPlanInternet(planInternet, ct);
            CheckManualReviewAtDispatch(manualReview);
            if (reuse.Missing.Count == 0) return Array.Empty<ModelDownloadStatus>();
            toFetch = reuse.Missing;
            alreadyLanded = reuse.ExistingNames;
        }

        long additionalBytes = toFetch.Sum(p => p.SizeBytes);
        AiStorageBudgetStatus budget;
        if (plan.TextWeightsOnly && planInternet is not null)
        {
            // The shared snapshot already counts preserved guided partial bytes. Re-review
            // after cancellation or an Internet epoch change must charge only additional bytes.
            (budget, additionalBytes) = await ReadGuidedPlanQuotaAsync(plan, toFetch, additionalBytes, ct);
            CheckPlanInternet(planInternet, ct);
        }
        else budget = await AiStorageBudget.GetStatusAsync(additionalBytes);
        RequirePlanStorageBudget(budget, additionalBytes, plan.TextWeightsOnly && planInternet is not null,
            plan.Revision);

        // A contradiction on the last shard or projector must be caught before the first
        // weight transfer is queued. Missing optional HEAD fields do not erase the API pins.
        string? token = plan.TextWeightsOnly ? null : ResolveHubToken();
        foreach (ModelDownloadPlanFile part in toFetch)
            await CheckPlannedFileHeadAsync(part, token, ct, planInternet, plan.TextWeightsOnly).ConfigureAwait(false);
        CheckManualReviewAtDispatch(manualReview);

        // One callback for the whole set, fired when its last started file lands, naming the first part. A set
        // with a file that never lands (failed or cancelled) never fires it, so a partial set is not a model.
        ModelDownloadPlanFile firstPart = plan.Parts.OrderBy(part => part.Index).First();
        string label = GgufFileNaming.TryParseSplitPart(firstPart.FileName, out GgufFileNaming.SplitPart split)
            ? split.SetKey
            : Path.GetFileNameWithoutExtension(firstPart.FileName);
        // Completion state is volatile. Rebuild it from this exact plan and the files already in
        // the managed library so a set that partly landed before Core restarted still completes
        // once the remaining parts land.
        var setCompletion = new SplitSetCompletionTracker(
            files, alreadyLanded,
            Path.Combine(ModelsDirectory, firstPart.FileName), label);

        var started = new List<ModelDownloadStatus>();
        try
        {
            foreach (ModelDownloadPlanFile part in toFetch)
            {
                ct.ThrowIfCancellationRequested();
                var request = new ModelDownloadRequest
                {
                    RepoId = plan.RepoId,
                    Revision = plan.Revision,
                    FileName = part.FileName,
                    DownloadUrl = part.DownloadUrl,
                    SizeBytes = part.SizeBytes,
                    ExpectedSha256 = part.Sha256,
                    LicenseEvidence = licenseEvidence
                };
                started.Add(await CreateDownloadCoreAsync(request, ct, triggerCompletionHandler: false,
                    candidateKey: null, exactSizeBytes: part.SizeBytes,
                    requireAuthoritativeSize: false, splitSet: setCompletion, createOnlyPublication: true,
                    plannedHeadPreflight: true, planInternet: planInternet, scopedPlanKey: planKey, manualReview: manualReview,
                    guidedAnonymousText: plan.TextWeightsOnly));
            }
            CheckPlanInternet(planInternet, ct);
        }
        catch
        {
            foreach (ModelDownloadStatus status in started) Cancel(status.Id);
            throw;
        }
        _planDownloadJobs[planKey] = started.Select(status => status.Id).ToArray();
        return started;
    }

    internal static void RequirePlanStorageBudget(AiStorageBudgetStatus budget, long additionalBytes,
        bool exactGuidedText, string? revision)
    {
        if (budget.WithinBudget) return;
        string message = "Downloading this model (" + AiStorageBudget.FormatBytes(additionalBytes)
            + ") would exceed the 700 GB AI storage budget (currently using "
            + AiStorageBudget.FormatBytes(budget.UsedBytes) + "). Free up space or choose a smaller model.";
        if (exactGuidedText && ModelRevisionIdentity.Normalize(revision) == revision && revision is not null)
            throw new GuidedTextWeightsQuotaExceededException(revision, message);
        throw new InvalidOperationException(message);
    }

    internal static async Task<(AiStorageBudgetStatus Budget, long AdditionalBytes)> ReadGuidedPlanQuotaAsync(
        ModelDownloadPlan plan, IReadOnlyList<ModelDownloadPlanFile> missing, long total, CancellationToken ct,
        Action? afterSampleForTests = null)
    {
        var retained = new Dictionary<string, GuidedQuotaPartial>(StringComparer.Ordinal);
        var counted = new Dictionary<string, long?>(StringComparer.Ordinal);
        try
        {
            foreach (ModelDownloadPlanFile file in missing)
            {
                ct.ThrowIfCancellationRequested();
                GuidedQuotaPartial? partial = GuidedQuotaPartial.TryCapture(plan, file);
                if (partial is null) continue;
                if (!retained.TryAdd(partial.Path, partial)) partial.Dispose();
            }
            if (retained.Count == 0) return (await AiStorageBudget.GetStatusAsync(total), total);

            // An observation earns credit only if the very same managed-model
            // directory walk included it once at its held length.
            AiStorageBudgetStatus budget = await AiStorageBudget.GetStatusAsync(countedManagedFile: (path, length) =>
            {
                if (retained.ContainsKey(path) && !counted.TryAdd(path, length)) counted[path] = null;
            }).ConfigureAwait(false);
            afterSampleForTests?.Invoke();
            ct.ThrowIfCancellationRequested();
            long credit = 0;
            foreach (GuidedQuotaPartial partial in retained.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (counted.TryGetValue(partial.Path, out long? length) && length == partial.Length && partial.IsCurrent())
                    credit = checked(credit + partial.Length);
            }
            long additional = checked(total - credit);
            budget.WithinBudget = AiStorageBudget.IsWithinBudget(budget.UsedBytes, additional);
            return (budget, additional);
        }
        finally
        {
            foreach (GuidedQuotaPartial partial in retained.Values) partial.Dispose();
        }
    }

    private sealed class GuidedQuotaPartial : IDisposable
    {
        private const int MaximumIdentityBytes = 8192;
        private static readonly JsonSerializerOptions StrictIdentityJson = new() { AllowDuplicateProperties = false, MaxDepth = 2 };
        private const FileAttributes NonOrdinary = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;

        private readonly FileStream _partial, _sidecar;
        private readonly DateTime _partialWrite, _sidecarWrite;
        private readonly byte[] _identityBytes;
        internal string Path { get; }
        internal long Length { get; }

        private GuidedQuotaPartial(string path, FileStream partial, FileStream sidecar, DateTime partialWrite,
            DateTime sidecarWrite, long length, byte[] identityBytes)
        {
            Path = path;
            _partial = partial;
            _sidecar = sidecar;
            _partialWrite = partialWrite;
            _sidecarWrite = sidecarWrite;
            Length = length;
            _identityBytes = identityBytes;
        }

        internal static GuidedQuotaPartial? TryCapture(ModelDownloadPlan plan, ModelDownloadPlanFile pin)
        {
            FileStream? partial = null, sidecar = null;
            try
            {
                if (pin.SizeBytes <= 0 || !VerifiedDownload.IsValidSha256(pin.Sha256)) return null;
                if (CorporatePackagePathObservation.InspectDirectoryChain(ModelsDirectory) != DirectoryObservation.Ordinary)
                    return null;
                string path = ModelPartialPath(System.IO.Path.GetFullPath(System.IO.Path.Combine(ModelsDirectory, pin.FileName)),
                    createOnlyPublication: true, candidateKey: null, guidedAnonymousText: true);
                string identityPath = path + ".source.json";
                if (!Ordinary(path) || !Ordinary(identityPath)) return null;
                var file = new FileInfo(path);
                var identity = new FileInfo(identityPath);
                long length = file.Length;
                long identityLength = identity.Length;
                DateTime write = file.LastWriteTimeUtc, identityWrite = identity.LastWriteTimeUtc;
                if (length <= 0 || length > pin.SizeBytes || identityLength is <= 0 or > MaximumIdentityBytes) return null;
                partial = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                sidecar = new FileStream(identityPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (partial.Length != length || sidecar.Length != identityLength) return null;
                byte[] bytes = new byte[(int)identityLength];
                sidecar.ReadExactly(bytes);
                var metadata = JsonSerializer.Deserialize<PartialSourceIdentity>(bytes, StrictIdentityJson);
                if (metadata is null || metadata.RepoId != plan.RepoId || metadata.Revision != plan.Revision
                    || metadata.FileName != pin.FileName || metadata.DownloadUrl != pin.DownloadUrl
                    || metadata.ExpectedSizeBytes != pin.SizeBytes || metadata.ExpectedSha256 != pin.Sha256)
                    return null;
                var reviewed = new GuidedQuotaPartial(path, partial, sidecar, write, identityWrite, length, bytes);
                if (!reviewed.IsCurrent()) return null;
                partial = null;
                sidecar = null;
                return reviewed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException
                or InvalidDataException or NotSupportedException) { return null; }
            finally
            {
                sidecar?.Dispose();
                partial?.Dispose();
            }
        }

        private static bool Ordinary(string path) =>
            TryReadGuidedPathAttributes(path) is { } attributes && (attributes & NonOrdinary) == 0;

        private static bool NamesHeldFile(FileStream held, long length, DateTime write)
        {
            string path = held.Name;
            if (!Ordinary(path)) return false;
            var current = new FileInfo(path);
            if (held.Length != length || current.Length != length || current.LastWriteTimeUtc != write) return false;
            if (OperatingSystem.IsWindows())
            {
                using var observed = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return ExactCandidateFileId.Same(ExactCandidateFileCustody.Read(held, path),
                    ExactCandidateFileCustody.Read(observed, path));
            }
            if (!OperatingSystem.IsLinux()) return false;
            string fd = "/proc/self/fd/" + held.SafeFileHandle.DangerousGetHandle().ToInt64()
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
            return string.Equals(new FileInfo(fd).LinkTarget, path, StringComparison.Ordinal);
        }

        internal bool IsCurrent()
        {
            try
            {
                if (CorporatePackagePathObservation.InspectDirectoryChain(ModelsDirectory) != DirectoryObservation.Ordinary)
                    return false;
                if (!NamesHeldFile(_partial, Length, _partialWrite)
                    || !NamesHeldFile(_sidecar, _identityBytes.Length, _sidecarWrite))
                    return false;
                _sidecar.Position = 0;
                byte[] observed = new byte[_identityBytes.Length];
                _sidecar.ReadExactly(observed);
                return observed.AsSpan().SequenceEqual(_identityBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidDataException or NotSupportedException) { return false; }
        }

        public void Dispose()
        {
            _sidecar.Dispose();
            _partial.Dispose();
        }
    }

    private async Task CheckPlannedFileHeadAsync(ModelDownloadPlanFile part, string? token, CancellationToken ct,
        RuntimeDependencyInternetAdmission? planInternet, bool guidedAnonymousText)
    {
        try
        {
            async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message)
            {
                if (!guidedAnonymousText) return await _metadataProbe.SendAsync(message, ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                return await RequireAnonymousGuidedTransport()
                    .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            using var request = new HttpRequestMessage(HttpMethod.Head, part.DownloadUrl);
            AttachHubAuthorization(request, token);
            using HttpResponseMessage response = await StartPlanOperation(planInternet, () => SendAsync(request), ct).ConfigureAwait(false);
            ValidatePublisherHeadPin(response, part.SizeBytes, part.Sha256!);
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                Uri target = location.IsAbsoluteUri ? location : new Uri(request.RequestUri!, location);
                if (!ModelDownloadHostPolicy.IsAllowedTransferHost(target))
                    throw new InvalidDataException("The selected model plan redirected outside trusted model hosts.");
                using var redirected = new HttpRequestMessage(HttpMethod.Head, target);
                AttachHubAuthorization(redirected, token);
                using HttpResponseMessage followed = await StartPlanOperation(planInternet, () => SendAsync(redirected), ct).ConfigureAwait(false);
                ValidatePublisherHeadPin(followed, part.SizeBytes, part.Sha256!);
            }
        }
        // Some publishers do not provide HEAD; exact API pins still protect every byte.
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && planInternet?.IsCurrent != false) { }
        CheckPlanInternet(planInternet, ct);
    }

    private static void EnsureGuidedLibraryIsNotLinked()
    {
        for (DirectoryInfo? parent = new(ModelsDirectory); parent is not null; parent = parent.Parent)
        {
            try
            {
                FileAttributes? attributes = TryReadGuidedPathAttributes(parent.FullName);
                if (attributes.HasValue && IsReparsePoint(attributes.Value))
                    throw new InvalidDataException("The guided managed library must not traverse a symbolic link.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string ModelPartialPath(string finalPath, bool createOnlyPublication, string? candidateKey, bool paired = false,
        bool guidedAnonymousText = false) =>
        finalPath + (guidedAnonymousText ? ".guided-text-part" : paired ? ".paired-model-part" : candidateKey is not null ? ".candidate-part"
            : createOnlyPublication ? ".guided-part" : ".partial");

    private static FileAttributes? TryReadGuidedPathAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private sealed class PlannedModelReadSet : IDisposable
    {
        private readonly List<(ModelDownloadPlanFile Pin, string Path, FileStream Stream, DateTime WriteUtc)> _leases = new();
        internal List<ModelDownloadPlanFile> Missing { get; } = new();
        internal IReadOnlyList<string> ExistingNames => _leases.Select(lease => lease.Pin.FileName).ToArray();

        internal void Open(ModelDownloadPlanFile file, bool allowMissing)
        {
            string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(ModelsDirectory, file.FileName));
            FileAttributes? attributes = TryReadGuidedPathAttributes(path);
            if (attributes is null && allowMissing) { Missing.Add(file); return; }
            if (attributes is null || (attributes.Value & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("A planned model file is missing or is not a regular managed file.");
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            _leases.Add((file, path, handle, stamp));
        }

        internal async Task VerifyBytesAsync(CancellationToken ct)
        {
            foreach (var lease in _leases)
            {
                ct.ThrowIfCancellationRequested();
                if (lease.Stream.Length != lease.Pin.SizeBytes)
                    throw new IOException("A planned model file has a different size and was left unchanged.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[128 * 1024];
                long remaining = lease.Pin.SizeBytes;
                while (remaining > 0)
                {
                    int read = await lease.Stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                        .ConfigureAwait(false);
                    if (read == 0) throw new IOException("A planned model file changed while being verified.");
                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                }
                if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(lease.Pin.Sha256!)))
                    throw new IOException("A planned model file does not match the pinned SHA-256 and was left unchanged.");
            }
        }

        internal void RequireCurrentPaths()
        {
            EnsureGuidedLibraryIsNotLinked();
            foreach (var lease in _leases)
            {
                FileInfo info = new(lease.Path);
                if (!info.Exists || IsReparsePoint(info.Attributes) || info.Length != lease.Pin.SizeBytes
                    || lease.Stream.Length != lease.Pin.SizeBytes || info.LastWriteTimeUtc != lease.WriteUtc)
                    throw new IOException("A planned model path changed while its set was verified.");
                if (OperatingSystem.IsLinux())
                {
                    // Linux allows renaming/unlinking an open file. Prove the read descriptor
                    // still names this path rather than accepting an orphaned same-sized inode.
                    string fd = "/proc/self/fd/" + lease.Stream.SafeFileHandle.DangerousGetHandle().ToInt64()
                        .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.Equals(new FileInfo(fd).LinkTarget, lease.Path, StringComparison.Ordinal))
                        throw new IOException("A planned model file was replaced while its set was verified.");
                }
            }
        }

        public void Dispose()
        {
            foreach (var lease in _leases) lease.Stream.Dispose();
        }
    }

    private static async Task<PlannedModelReadSet> ReadPlannedModelSetAsync(
        IReadOnlyList<ModelDownloadPlanFile> files, bool allowMissing, CancellationToken ct)
    {
        EnsureGuidedLibraryIsNotLinked();
        var set = new PlannedModelReadSet();
        try
        {
            // Open every handle first so no already-verified file is released while later shards are read.
            foreach (ModelDownloadPlanFile file in files)
            {
                ct.ThrowIfCancellationRequested();
                set.Open(file, allowMissing);
            }
            await set.VerifyBytesAsync(ct).ConfigureAwait(false);
            set.RequireCurrentPaths();
            ct.ThrowIfCancellationRequested();
            return set;
        }
        catch
        {
            set.Dispose();
            throw;
        }
    }

    private static string CreatePlanDownloadKey(ModelDownloadPlan plan, IReadOnlyCollection<ModelDownloadPlanFile> files)
    {
        byte[] identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            plan.RepoId,
            plan.Revision,
            Files = files.OrderBy(file => file.Index).Select(file => new
            {
                file.Index,
                file.FileName,
                file.RepoFilePath,
                file.SizeBytes,
                file.Sha256,
                file.DownloadUrl
            }).ToArray()
        });
        return Convert.ToHexString(SHA256.HashData(identity));
    }

    private IReadOnlyList<ModelDownloadStatus>? FindInFlightPlanJobs(string planKey, RuntimeDependencyInternetAdmission? planInternet, Guid? manualReviewId)
    {
        if (!_planDownloadJobs.TryGetValue(planKey, out string[]? ids)) return null;

        var existing = new List<ModelDownloadStatus>(ids.Length);
        bool hasInFlightJob = false;
        foreach (string id in ids)
        {
            if (!_jobs.TryGetValue(id, out Entry? entry)) continue;

            ModelDownloadStatus status = Snapshot(entry);
            existing.Add(status);
            if (status.Status is "completed" or ModelDownloadStatus.VerifiedExisting or "failed" or "cancelled"
                || entry.PlanInternet?.IsCurrent == false)
                continue;
            // A paused exact file is not independent authority to resume one member of a set.
            if (entry.PlanInternet is not null && status.Status == "paused") continue;
            if (entry.PlanInternet?.Epoch != planInternet?.Epoch || entry.ManualReviewId != manualReviewId)
                throw new InvalidOperationException("Another transfer already owns this set. Wait for it or cancel it before reviewing this set again.");
            hasInFlightJob = true;
        }

        if (hasInFlightJob)
        {
            if (existing.Count != ids.Length || existing.Any(job => job.Status is "failed" or "cancelled"))
                throw new InvalidOperationException("The selected set is incomplete while another file is still transferring. Wait for it or cancel the remaining jobs, then retry the reviewed plan.");
            return existing;
        }
        _planDownloadJobs.TryRemove(planKey, out _);
        return null;
    }

    public async Task<ModelRepoDetails> GetDetailsAsync(string repoId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoId)) return new ModelRepoDetails();

        // blobs=true is required to get real per-file sizes here - confirmed live: without it,
        // Hugging Face's single-repo endpoint returns siblings with only rfilename (no size/lfs at
        // all), which silently produced "0 B" hardware-fit estimates for every GGUF variant in the
        // Compare-variants dialog. The list/search endpoint (SearchAsync above) has no equivalent
        // flag - it never returns sizes regardless - which is exactly why ChooseFileAsync in
        // ModelHubView.cs now prefers this endpoint's size over the search result's when available.
        HfModelDetail? detail = await FetchHfModelDetailAsync(repoId, ct);
        string? license = detail?.CardData != null ? DatasetDownloadService.NormalizeLicense(detail.CardData.License) : null;
        string? revision = ModelRevisionIdentity.Normalize(detail?.Sha);
        string? readme = null;
        try
        {
            string readmeRevision = revision ?? "main";
            string[] canonicalParts = (detail?.Id ?? string.Empty).Split('/');
            string readmeRepo = canonicalParts.Length == 2 && canonicalParts.All(IsSafeRepoPart) ? detail!.Id : repoId;
            using HttpResponseMessage readmeResponse = await _http.GetAsync(
                "https://huggingface.co/" + readmeRepo + "/raw/" + readmeRevision + "/README.md", ct);
            if (readmeResponse.IsSuccessStatusCode)
            {
                readme = await readmeResponse.Content.ReadAsStringAsync(ct);
                if (readme.Length > 12000) readme = readme[..12000] + "\n\n[README truncated by PaRuX]";
            }
        }
        catch { }

        string author = detail?.Id?.Contains('/') == true ? detail.Id[..detail.Id.IndexOf('/')] : string.Empty;
        var files = (detail?.Siblings ?? new List<HfSibling>())
            .Where(s => s.RFilename.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            .Select(s => new ModelFileDetails
            {
                FileName = s.RFilename,
                SizeBytes = s.Size ?? s.Lfs?.Size,
                Quantization = GgufFileNaming.ParseQuantizationFromRepoPath(s.RFilename) ?? GgufFileNaming.UnknownQuantization
            }).ToList();
        return new ModelRepoDetails
        {
            RepoId = detail?.Id ?? repoId, Revision = revision, Author = author,
            Downloads = detail?.Downloads ?? 0, Likes = detail?.Likes ?? 0,
            License = license, PipelineTag = detail?.PipelineTag,
            Tags = detail?.Tags ?? new List<string>(), Readme = readme, Files = files
        };
    }

    internal bool IsCandidateDownload(string? id) => !string.IsNullOrEmpty(id)
        && _jobs.TryGetValue(id, out Entry? entry) && entry.CandidateKey is not null;

    internal bool IsPublisherPinnedPlanDownload(string? id) => !string.IsNullOrEmpty(id)
        && _jobs.TryGetValue(id, out Entry? entry) && entry.PlanInternet is not null;

    public Task<ModelDownloadStatus> CreateDownloadAsync(ModelDownloadRequest request, CancellationToken ct) =>
        CreateDownloadAsync(request, ct, gamingResume: null);

    private async Task<ModelDownloadStatus> CreateDownloadAsync(ModelDownloadRequest request, CancellationToken ct,
        OrdinaryGamingResume? gamingResume)
    {
        Entry? resumedEntry;
        request = ResolveDownloadRequest(request, out resumedEntry);
        if (resumedEntry?.PlanInternet is not null)
        {
            if (request.ReplaceExisting || request.DiscardPartial)
                throw new InvalidOperationException("A verified GGUF plan cannot replace or discard existing files during resume.");
            return await ResumeScopedPlanMemberAsync(resumedEntry, gamingResume: false, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("This reviewed download is no longer paused or retryable.");
        }
        if (resumedEntry?.PairedPermit is not null)
            throw new InvalidOperationException("This paired transfer requires a new verified offer; the old job cannot resume.");
        if (gamingResume is not null && !ReferenceEquals(resumedEntry, gamingResume.Source))
            throw new InvalidOperationException("The exact Gaming-paused model download was not found.");

        OrdinaryGamingResume? manualReview = null;
        if (gamingResume is null && resumedEntry is not null)
        {
            lock (resumedEntry.Gate)
            {
                ct.ThrowIfCancellationRequested();
                if (IsCurrentOrdinaryGamingPause(resumedEntry))
                {
                    // New explicit intent retires only the pending automatic attempt, not the
                    // pause itself. A future Gaming-return event may review a failed manual attempt.
                    resumedEntry.PendingGamingResume = null;
                    manualReview = new(resumedEntry, manual: true);
                    (resumedEntry.PendingManualGamingResumes ??= new()).Add(manualReview);
                }
            }
        }

        try
        {
            OrdinaryGamingResume? review = gamingResume ?? manualReview;
            if (review is not null) UseOrdinaryGamingResume(review, ct);
            return await CreateDownloadCoreAsync(request, ct,
                resumedEntry?.TriggerCompletionHandler ?? true,
                resumedEntry?.CandidateKey,
                resumedEntry?.ExactSizeBytes,
                requireAuthoritativeSize: resumedEntry?.CandidateKey is not null,
                splitSet: resumedEntry?.SplitSet,
                allowUnclassifiedSafetensors: resumedEntry?.AllowUnclassifiedSafetensors ?? false,
                requiredSha256: resumedEntry?.DeferGuidedMediaPlacement == true ? resumedEntry.Status.Sha256 : null,
                deferGuidedMediaPlacement: resumedEntry?.DeferGuidedMediaPlacement ?? false,
                createOnlyPublication: resumedEntry?.CreateOnlyPublication ?? false, gamingResume: review);
        }
        finally
        {
            if (manualReview is not null)
            {
                Entry source = manualReview.Source;
                lock (source.Gate)
                {
                    source.PendingManualGamingResumes?.Remove(manualReview);
                    if (source.PendingManualGamingResumes?.Count == 0) source.PendingManualGamingResumes = null;
                }
            }
        }
    }

    internal async Task<LandedSplitVerificationAccepted?> RequestLandedSplitVerificationAsync(
        LandedSplitVerificationRequest request, CancellationToken ct)
    {
        if (!request.IsWellFormed() || GamingActive()
            || !_jobs.TryGetValue(request.DownloadId, out Entry? entry)
            || entry.PlanInternet is null || entry.ScopedPlanKey is null)
            return null;
        return await ResumeScopedPlanMemberAsync(entry, gamingResume: false, ct, request).ConfigureAwait(false) is not null
            ? new(request.DownloadId, request.ObservedAttempt + 1) : null;
    }

    private static bool MatchesLandedVerificationIntent(Entry entry, LandedSplitVerificationRequest intent) =>
        entry.SplitVerificationPending && entry.SplitSet is not null
        && entry.Status.Id == intent.DownloadId && entry.Status.FileName == intent.FileName
        && entry.Status.Revision == intent.Revision && entry.SplitVerificationAttempt == intent.ObservedAttempt
        && entry.Status.Status is ("paused" or "failed");

    // Continue the exact original entry; cloning it into CreateDownloadCoreAsync would lose
    // ownership of the plan's epoch, dedupe roster and current split completion tracker.
    private async Task<ModelDownloadStatus?> ResumeScopedPlanMemberAsync(Entry entry,
        bool gamingResume, CancellationToken ct, LandedSplitVerificationRequest? verificationIntent = null)
    {
        const string reviewRequired = "Review the complete GGUF download plan again. Any partial bytes were kept.";
        var internet = entry.PlanInternet!;
        string key = entry.ScopedPlanKey!;
        if (!internet.IsCurrent) throw new InvalidOperationException(reviewRequired);
        Task? previous;
        lock (entry.Gate)
        {
            // A second click while the exact verification is running does not
            // queue an automatic second proof if the first one later refuses.
            if (entry.SplitVerificationPending && entry.Status.Status is not ("paused" or "failed"))
                return null;
            if (verificationIntent is not null && !MatchesLandedVerificationIntent(entry, verificationIntent))
                return null;
            previous = entry.DispatchTask;
        }
        if (previous is not null) await previous.WaitAsync(ct).ConfigureAwait(false);

        PlanStartSlot slot = AcquirePlanStartSlot(key);
        try
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct, internet.Epoch);
            await slot.Gate.WaitAsync(caller.Token).ConfigureAwait(false);
            try
            {
                if (!_planDownloadJobs.TryGetValue(key, out string[]? ids) || !ids.Contains(entry.Status.Id)
                    || !_jobs.TryGetValue(entry.Status.Id, out Entry? current) || !ReferenceEquals(current, entry))
                    throw new InvalidOperationException(reviewRequired);
                lock (entry.Gate)
                {
                    if (RequiresPlanReview(entry)) throw new InvalidOperationException(reviewRequired);
                    if (verificationIntent is not null && !MatchesLandedVerificationIntent(entry, verificationIntent))
                        return null;
                    if (entry.DispatchTask != previous || entry.RunCancellation is not null
                        || entry.Status.Status is not ("paused" or "failed")
                        || (gamingResume && (!entry.PausedForGaming || entry.Status.Status != "paused" || GamingActive())))
                        return null;
                    string[]? verificationRoster = entry.SplitVerificationPending ? ids : null;
                    if (verificationRoster is not null && (gamingResume || GamingActive()
                        || entry.SplitVerificationAttempt == long.MaxValue || !OwnsSplitVerificationRoster(entry, verificationRoster)))
                        return null;
                    StartPlanOperation(internet, () =>
                    {
                        if (verificationRoster is not null) entry.SplitVerificationAttempt++;
                        entry.PauseRequested = false;
                        entry.PausedForGaming = false;
                        entry.Status.Status = "queued";
                        entry.Status.Error = null;
                        entry.Status.FailureClass = null;
                        entry.Status.Remediation = null;
                        entry.Status.UpdatedUtc = DateTime.UtcNow;
                        entry.DispatchTask = Task.Run(() => DispatchDownloadAsync(entry, entry.Request, verificationRoster));
                        return true;
                    }, caller.Token);
                }
                return Snapshot(entry);
            }
            finally { slot.Gate.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !internet.IsCurrent)
        { throw new InvalidOperationException(reviewRequired); }
        finally { ReleasePlanStartSlot(key, slot); }
    }

    /// <summary>Internal pinned companion path. The ordinary download API never grants the
    /// unclassified-safetensors exception; the companion fetcher verifies the pinned digest before installation.</summary>
    internal Task<ModelDownloadStatus> CreateCompanionDownloadAsync(MediaCompanionItem item, CancellationToken ct, bool deferGuidedMediaPlacement = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!item.Fetchable || item.PinnedSizeBytes is not > 0
            || item.Sha256 is not { Length: 64 } sha256 || !sha256.All(Uri.IsHexDigit)
            || ModelRevisionIdentity.Normalize(item.Revision) is null)
            throw new InvalidDataException("The companion needs a pinned revision, size, and SHA-256 before download.");

        var request = new ModelDownloadRequest
        {
            RepoId = item.Repository ?? string.Empty,
            Revision = item.Revision,
            FileName = item.FileName,
            DownloadUrl = MediaCompanionFetcher.ResolveUrlFor(item),
            SizeBytes = item.PinnedSizeBytes.Value
        };
        return CreateDownloadCoreAsync(request, ct, triggerCompletionHandler: false,
            candidateKey: null, exactSizeBytes: item.PinnedSizeBytes, requireAuthoritativeSize: false,
            allowUnclassifiedSafetensors: true, requiredSha256: sha256.ToLowerInvariant(), deferGuidedMediaPlacement: deferGuidedMediaPlacement);
    }

    /// <summary>Guided media-setup checkpoint download: pinned size and SHA-256 are verified before the file is published.</summary>
    internal Task<ModelDownloadStatus> CreateMediaCheckpointDownloadAsync(ModelDownloadRequest request, string requiredSha256, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (requiredSha256 is not { Length: 64 } || !requiredSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("The checkpoint needs a pinned SHA-256 before download.");
        return CreateDownloadCoreAsync(request, ct, triggerCompletionHandler: false, candidateKey: null,
            exactSizeBytes: request.SizeBytes > 0 ? request.SizeBytes : null, requireAuthoritativeSize: false,
            allowUnclassifiedSafetensors: false, requiredSha256: requiredSha256.ToLowerInvariant(), deferGuidedMediaPlacement: true);
    }

    internal void NotifyVerifiedMediaCheckpointInstalled(string path)
    {
        try { _completionHandler?.OnMediaCheckpointDownloaded(path, Path.GetFileNameWithoutExtension(path)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.TraceWarning("Media tuning hand-off failed: " + ex.Message); }
    }

    internal Task<ModelDownloadStatus> CreateDiscoveredCandidateDownloadAsync(
        ModelDiscoveryCandidate candidate, ModelDownloadLicenseEvidence licenseEvidence, DateTime metadataObservedUtc,
        ModelDiscoveryService discovery, CancellationToken internetEpoch, CancellationToken ct) =>
        CreateCandidateDownloadAsync(candidate, licenseEvidence, metadataObservedUtc, ct,
            token => discovery.VerifyCurrentDownloadPinAsync(candidate, token, internetEpoch), internetEpoch,
            admitFreshDiscoveredTransfer: enqueue => discovery.AdmitFreshDownload(candidate, metadataObservedUtc, enqueue));

    internal async Task<ModelDownloadStatus> CreateCandidateDownloadAsync(
        ModelDiscoveryCandidate candidate,
        ModelDownloadLicenseEvidence? licenseEvidence,
        DateTime metadataObservedUtc,
        CancellationToken ct,
        Func<CancellationToken, Task>? verifyNewDiscoveredTransfer = null,
        CancellationToken discoveryInternetEpoch = default,
        OfficialGgufAdmission? officialAdmission = null, Func<Func<bool>, bool>? admitFreshDiscoveredTransfer = null)
    {
        if (candidate is null || candidate.Disposition != "active"
            || metadataObservedUtc.Kind != DateTimeKind.Utc)
            throw new InvalidDataException("The Candidate is not available for download.");
        if (admitFreshDiscoveredTransfer is not null && (verifyNewDiscoveredTransfer is null || officialAdmission is not null))
            throw new InvalidOperationException("The discovered Candidate admission is not available on this transfer route.");
        ModelDiscoveryCatalogStore.Validate(new ModelDiscoveryCatalog
        {
            LastSuccessUtc = metadataObservedUtc,
            Candidates = new List<ModelDiscoveryCandidate> { candidate }
        });

        if (candidate.DeclaredSizeBytes is not > 0
            || !VerifiedDownload.IsValidSha256(candidate.DeclaredSha256))
            throw new InvalidDataException("The publisher did not provide an exact Candidate size and SHA-256. Nothing was downloaded.");
        long publisherSize = candidate.DeclaredSizeBytes.Value;
        string publisherSha = candidate.DeclaredSha256!;
        if (publisherSize > _maximumSingleDownloadBytes)
            throw new InvalidDataException("The model exceeds PaRuX's maximum single-download size.");

        ModelDownloadLicenseEvidence capturedLicense = ValidateCandidateLicenseEvidence(
            candidate, licenseEvidence, metadataObservedUtc);
        string key = candidate.Key;
        SemaphoreSlim gate = _candidateDownloadStartSlots.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            officialAdmission?.Check();
            if (_candidateDownloadJobs.TryGetValue(key, out string? existingId)
                && _jobs.TryGetValue(existingId, out Entry? existing))
            {
                ModelDownloadStatus existingStatus = Snapshot(existing);
                bool samePin = existing.ExactSizeBytes == publisherSize
                    && string.Equals(existing.Request.ExpectedSha256, publisherSha, StringComparison.Ordinal);
                if (existingStatus.Status is not ("failed" or "cancelled" or "completed"))
                {
                    if (!samePin)
                        throw new InvalidOperationException("A Candidate transfer with another publisher pin is still active.");
                    return existingStatus;
                }
                if (existingStatus.Status == "completed" && samePin
                    && await IsCurrentCandidateArtifactAsync(candidate, capturedLicense, existingStatus.FileName, ct))
                    return existingStatus;
            }

            string fileName = Path.GetFileName(candidate.RepoFilePath);
            var request = new ModelDownloadRequest
            {
                RepoId = candidate.RepoId,
                Revision = candidate.Revision,
                FileName = fileName,
                DownloadUrl = candidate.PinnedUrl,
                SizeBytes = publisherSize,
                ExpectedSha256 = publisherSha,
                LicenseEvidence = capturedLicense
            };
            string destination = Path.Combine(ModelsDirectory, fileName);
            if (TryReadGuidedPathAttributes(destination) is not null)
            {
                if (!await IsCurrentCandidateArtifactAsync(candidate, capturedLicense, fileName, ct))
                {
                    ModelDownloadFailure refusal = GetCompletedFileReplacementFailure(request) is { } sourceConflict
                        ? new(sourceConflict.FailureClass, sourceConflict.Message, CandidateDestinationOccupied().Remediation)
                        : CandidateDestinationOccupied();
                    return RecordRejectedDownload(request, refusal, triggerCompletionHandler: false,
                        candidateKey: key, exactSizeBytes: publisherSize);
                }
                DateTime now = DateTime.UtcNow;
                var verified = new ModelDownloadStatus
                {
                    Id = Guid.NewGuid().ToString("N"), FileName = fileName, Revision = candidate.Revision,
                    Status = "completed", TotalBytes = publisherSize, BytesDownloaded = publisherSize, LocalPath = destination,
                    Sha256 = publisherSha, VerificationStatus = "verified", CreatedUtc = now, UpdatedUtc = now
                };
                _jobs[verified.Id] = new Entry(verified, request, triggerCompletionHandler: false, key,
                    publisherSize, allowUnclassifiedSafetensors: false) { CreateOnlyPublication = true };
                _candidateDownloadJobs[key] = verified.Id;
                return verified;
            }
            // The Official single-file route verifies its own publisher receipt.
            // A discovery request verifies only here, after exact reuse and
            // occupied-path handling, and before any fresh transfer is queued.
            ModelDownloadStatus started;
            if (verifyNewDiscoveredTransfer is null)
                started = await BeginNewTransferAsync(ct, null).ConfigureAwait(false);
            else
            {
                try
                {
                    await verifyNewDiscoveredTransfer(ct).ConfigureAwait(false);
                    // Only admission owns this linked token. A transfer already
                    // admitted to the job table retains its independent lifecycle.
                    using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, discoveryInternetEpoch);
                    started = await BeginNewTransferAsync(admission.Token, discoveryInternetEpoch).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || discoveryInternetEpoch.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new InvalidDataException("Internet permission changed before the download was admitted. Try again when online.");
                }
            }

            Task<ModelDownloadStatus> BeginNewTransferAsync(CancellationToken token, CancellationToken? discoveryEpoch) =>
                CreateDownloadCoreAsync(request, token, triggerCompletionHandler: false,
                    candidateKey: key, exactSizeBytes: publisherSize, requireAuthoritativeSize: true,
                    createOnlyPublication: true, discoveredCandidateAdmissionEpoch: discoveryEpoch,
                    officialAdmission: officialAdmission, admitFreshDiscoveredTransfer: admitFreshDiscoveredTransfer);
            _candidateDownloadJobs[key] = started.Id;
            return started;
        }
        finally { gate.Release(); }
    }

    private async Task<ModelDownloadStatus> CreateDownloadCoreAsync(
        ModelDownloadRequest request,
        CancellationToken ct,
        bool triggerCompletionHandler,
        string? candidateKey,
        long? exactSizeBytes,
        bool requireAuthoritativeSize,
        SplitSetCompletionTracker? splitSet = null,
        bool allowUnclassifiedSafetensors = false,
        string? requiredSha256 = null,
        bool loraLane = false,
        bool deferGuidedMediaPlacement = false,
        bool createOnlyPublication = false,
        bool plannedHeadPreflight = false, Func<bool>? pairedPermit = null, Func<bool>? pairedContinue = null,
        CancellationToken pairedNetworkCancellation = default,
        CancellationToken? discoveredCandidateAdmissionEpoch = null,
        RuntimeDependencyInternetAdmission? planInternet = null, string? scopedPlanKey = null, ManualReview? manualReview = null,
        OfficialGgufAdmission? officialAdmission = null, Func<Func<bool>, bool>? admitFreshDiscoveredTransfer = null,
        bool guidedAnonymousText = false, OrdinaryGamingResume? gamingResume = null)
    {
        CheckPlanInternet(planInternet, ct);
        discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        CheckPairedPermit(pairedPermit);
        if (CorporateMode.IsActive && (!CorporateMode.ModelDownloadsAllowed
            || loraLane || !CorporateModelDownloadPolicy.IsTextGgufFileName(request.FileName)
            || !string.IsNullOrWhiteSpace(request.MediaCheckpointType)))
            throw new InvalidDataException("Corporate Lite allows only consented text GGUF downloads.");
        request = loraLane
            ? ValidateLoraRequest(request)
            : ValidateDownloadRequest(ResolveDownloadRequest(request, out _), allowUnclassifiedSafetensors);
        if (requiredSha256 != null && request.ExpectedSha256 != null
            && !string.Equals(requiredSha256, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Conflicting pinned SHA-256 values were supplied for this download.");
        requiredSha256 ??= request.ExpectedSha256;
        if (candidateKey is not null && (exactSizeBytes is not > 0 || !VerifiedDownload.IsValidSha256(requiredSha256)
            || !createOnlyPublication || request.DiscardPartial || request.ReplaceExisting))
            throw new InvalidDataException("Candidate downloads require their exact publisher pin and cannot discard or replace existing files.");
        ModelDownloadProvenanceManifestStore.AssertWritable(ModelsDirectory);

        if (!request.ReplaceExisting && GetCompletedFileReplacementFailure(request) is { } replacementFailure)
        {
            // A paired request that fails before its restricted entry exists cannot create
            // an untagged rejected job on the old generic model surfaces.
            if (pairedPermit is not null || planInternet is not null || gamingResume is { Manual: false })
                throw new InvalidOperationException("The selected model destination is occupied and was left unchanged.");
            if (gamingResume is not null)
            {
                ModelDownloadStatus? rejected = null;
                UseOrdinaryGamingResume(gamingResume, ct, () => rejected = RecordRejectedDownload(request,
                    replacementFailure, triggerCompletionHandler, candidateKey, exactSizeBytes), consume: false);
                return rejected!;
            }
            return RecordRejectedDownload(request, replacementFailure, triggerCompletionHandler, candidateKey, exactSizeBytes);
        }

        string? hubToken = !guidedAnonymousText && pairedPermit is null ? ResolveHubToken() : null;
        long knownSize = requireAuthoritativeSize ? 0 : exactSizeBytes ?? request.SizeBytes;
        string? sha256 = null;
        // The size the source itself declares, from the first successful probe. The caller's size only estimates admission,
        // so a stale catalogue size must never be the yardstick a finished transfer is judged against.
        long probedDeclaredSize = 0;
        // The LoRA lane skips the metadata probe: the plan the user confirmed already fixes size and SHA-256,
        // and the transfer is judged against exactly those.
        if (!loraLane && !plannedHeadPreflight)
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, request.DownloadUrl);
            AttachHubAuthorization(head, hubToken);
            CheckPairedPermit(pairedPermit);
            discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
            Task<HttpResponseMessage> SendHead() => _metadataProbe.SendAsync(head, ct);
            using HttpResponseMessage headResponse = await (officialAdmission is null ? SendHead() : officialAdmission.Start(SendHead));
            officialAdmission?.Check();
            discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
            if (requireAuthoritativeSize && (int)headResponse.StatusCode >= 400)
                throw new InvalidOperationException(headResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "Token required or licence not accepted: this Candidate repository is gated or private. Add a Hugging Face access token in Model Hub settings and accept the licence on huggingface.co."
                    : "The repository did not return metadata for the pinned Candidate file.");
            if (candidateKey is not null || createOnlyPublication) ValidatePublisherHeadPin(headResponse, exactSizeBytes!.Value, requiredSha256!);
            sha256 = ExtractSha256FromHeaders(headResponse);
            // Only a 200 names the whole file: a 206 Content-Length is the length of a range, not the total.
            if (headResponse.StatusCode == HttpStatusCode.OK)
            {
                long probedSize = ExtractLinkedSize(headResponse) ?? headResponse.Content.Headers.ContentLength ?? 0;
                probedDeclaredSize = probedSize;
                if (requireAuthoritativeSize) knownSize = probedSize;
                else if (knownSize <= 0) knownSize = probedSize;
            }
            else if (IsRedirect(headResponse.StatusCode)
                && headResponse.Headers.Location is Uri target)
            {
                Uri current = head.RequestUri!;
                Uri location = target.IsAbsoluteUri ? target : new Uri(current, target);
                if (ModelDownloadHostPolicy.IsAllowedTransferHost(location))
                {
                    using var followHead = new HttpRequestMessage(HttpMethod.Head, location);
                    AttachHubAuthorization(followHead, hubToken);
                    CheckPairedPermit(pairedPermit);
                    discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
                    Task<HttpResponseMessage> SendFollowHead() => _metadataProbe.SendAsync(followHead, ct);
                    using HttpResponseMessage followed = await (officialAdmission is null
                        ? SendFollowHead() : officialAdmission.Start(SendFollowHead));
                    officialAdmission?.Check();
                    discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
                    if (requireAuthoritativeSize && !followed.IsSuccessStatusCode)
                        throw new InvalidOperationException("The repository did not return metadata for the pinned Candidate file.");
                    if (candidateKey is not null || createOnlyPublication) ValidatePublisherHeadPin(followed, exactSizeBytes!.Value, requiredSha256!);
                    if (followed.StatusCode == HttpStatusCode.OK)
                    {
                        long followedSize = ExtractLinkedSize(followed) ?? followed.Content.Headers.ContentLength ?? 0;
                        probedDeclaredSize = followedSize;
                        if (requireAuthoritativeSize || knownSize <= 0) knownSize = followedSize;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || discoveredCandidateAdmissionEpoch?.IsCancellationRequested == true) { throw; }
        catch (InvalidDataException) when (candidateKey is not null || createOnlyPublication) { throw; }
        catch (Exception) when (!requireAuthoritativeSize) { }
        catch (Exception exception) when (requireAuthoritativeSize && exception is not InvalidOperationException)
        {
            throw new InvalidOperationException("The pinned Candidate file size could not be verified by the repository.", exception);
        }

        if (requiredSha256 != null)
        {
            if (sha256 != null && !string.Equals(sha256, requiredSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The repository digest does not match the companion's pinned SHA-256.");
            sha256 = requiredSha256;
        }

        if ((candidateKey is not null || pairedPermit is not null) && probedDeclaredSize > 0 && probedDeclaredSize != exactSizeBytes)
            throw new InvalidDataException("The repository size does not match the reviewed publisher pin.");
        if (requireAuthoritativeSize && knownSize <= 0)
            throw new InvalidOperationException("The pinned Candidate file size could not be verified by the repository.");
        if (knownSize > _maximumSingleDownloadBytes)
            throw new InvalidDataException("The model exceeds PaRuX's maximum single-download size.");

        // A manual request for a file already in place is answered without a transfer when its provenance still describes
        // those bytes. Candidate jobs keep their own currency check (IsCurrentCandidateArtifactAsync).
        if (!requireAuthoritativeSize && candidateKey is null && exactSizeBytes is null
            && TryAnswerFromVerifiedFile(request, sha256, probedDeclaredSize, gamingResume, ct) is { } inPlace)
            return inPlace;

        long alreadyOnDisk = GetReusablePartialLength(request, createOnlyPublication, candidateKey, pairedPermit is not null, sha256, guidedAnonymousText);
        long additionalBytes = AdmissionBytes(knownSize, alreadyOnDisk, TransferPolicy);

        // Admission only needs the shared managed-storage quota. Avoid probing physical drive
        // free space in this transfer-critical path; that user-facing snapshot is advisory.
        AiStorageBudgetStatus budget = await ReadBudgetAsync(additionalBytes);
        if (!budget.WithinBudget)
            throw new InvalidOperationException(
                "Downloading " + request.FileName + " (" + AiStorageBudget.FormatBytes(knownSize) + ") would exceed the 700 GB AI storage budget "
                + "(currently using " + AiStorageBudget.FormatBytes(budget.UsedBytes) + "). Free up space or choose a smaller model.");

        // Admission: the bytes this file still needs, plus bytes promised to other transfers, plus a reserve, must fit.
        long promised = PromisedBytesToOtherJobs(null);
        string? admissionShortfall = FreeSpaceShortfall(additionalBytes + promised,
            promised > 0 ? TransferPolicy.FreeSpaceReserveWithOtherTransfersBytes : TransferPolicy.FreeSpaceReserveBytes);
        if (admissionShortfall != null)
        {
            string remediation = admissionShortfall == FreeSpaceUnknownMessage
                ? string.Empty
                : " Free space on the model drive or choose a smaller model, then try again.";
            throw new InvalidOperationException(admissionShortfall + remediation);
        }

        var status = new ModelDownloadStatus
        {
            Id = Guid.NewGuid().ToString("N"),
            FileName = request.FileName,
            Revision = request.Revision,
            TotalBytes = knownSize,
            Sha256 = sha256,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        long? requiredExactSize = exactSizeBytes ?? (requireAuthoritativeSize ? knownSize : null);
        var entry = new Entry(status, request, triggerCompletionHandler, candidateKey, requiredExactSize,
            allowUnclassifiedSafetensors)
        {
            SplitSet = splitSet,
            DeclaredSizeBytes = probedDeclaredSize > 0 ? probedDeclaredSize : null,
            LoraLane = loraLane,
            DeferGuidedMediaPlacement = deferGuidedMediaPlacement,
            CreateOnlyPublication = createOnlyPublication,
            GuidedAnonymousText = guidedAnonymousText,
            PairedPermit = pairedPermit,
            PairedContinue = pairedContinue,
            PairedNetworkCancellation = pairedNetworkCancellation,
            PlanInternet = planInternet,
            ScopedPlanKey = planInternet is null ? null : scopedPlanKey,
            ManualReviewId = manualReview?.Id
        };
        ct.ThrowIfCancellationRequested();
        CheckPairedPermit(pairedPermit);
        discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
        if (planInternet is not null)
        {
            lock (entry.Gate)
                StartPlanOperation(planInternet, () =>
                {
                    CheckManualReviewAtDispatch(manualReview);
                    _jobs[status.Id] = entry;
                    entry.DispatchTask = Task.Run(() => DispatchDownloadAsync(entry, request));
                    return true;
                }, ct);
        }
        else
        {
            bool Enqueue()
            {
                if (officialAdmission is not null || admitFreshDiscoveredTransfer is not null) ct.ThrowIfCancellationRequested();
                discoveredCandidateAdmissionEpoch?.ThrowIfCancellationRequested();
                _jobs[status.Id] = entry;
                if (candidateKey != null) _candidateDownloadJobs[candidateKey] = status.Id;
                if (admitFreshDiscoveredTransfer is null)
                    _ = Task.Run(() => DispatchDownloadAsync(entry, request));
                return true;
            }

            // The official epoch governs this new admission, not an already
            // queued Candidate transfer's existing independent lifecycle.
            if (admitFreshDiscoveredTransfer is not null)
            {
                if (admitFreshDiscoveredTransfer(Enqueue))
                    _ = Task.Run(() => DispatchDownloadAsync(entry, request));
            }
            else if (gamingResume is not null)
                UseOrdinaryGamingResume(gamingResume, ct, () => Enqueue());
            else _ = officialAdmission is null ? Enqueue() : officialAdmission.Start(Enqueue);
        }
        return Snapshot(entry);
    }

    /// <summary>
    /// LoRA lane: starts the transfer of one confirmed, pinned LoRA file. Internal, reachable only from the LoRA installer,
    /// never from the public download API. Size and SHA-256 are mandatory and verified by the transfer.
    /// </summary>
    internal Task<ModelDownloadStatus> CreateLoraDownloadAsync(string url, string stagingFileName, long sizeBytes, string sha256, CancellationToken ct)
    {
        if (sizeBytes <= 0 || sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("A LoRA download needs a pinned size and SHA-256.");
        var request = new ModelDownloadRequest { RepoId = "civitai/lora", FileName = stagingFileName, DownloadUrl = url, SizeBytes = sizeBytes };
        return CreateDownloadCoreAsync(request, ct, triggerCompletionHandler: false, candidateKey: null, exactSizeBytes: sizeBytes,
            requireAuthoritativeSize: false, allowUnclassifiedSafetensors: true, requiredSha256: sha256.ToLowerInvariant(), loraLane: true);
    }

    private static readonly System.Text.RegularExpressions.Regex LoraPath =
        new(@"^/api/download/models/\d{1,12}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static ModelDownloadRequest ValidateLoraRequest(ModelDownloadRequest request)
    {
        if (!Uri.TryCreate(request.DownloadUrl, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)
            || !ModelDownloadHostPolicy.IsLoraSourceHost(uri.Host) || !LoraPath.IsMatch(uri.AbsolutePath)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException("downloadUrl must be an HTTPS civitai.com model download URL.");
        // No query: tokens never travel in a URL, and format selectors are not needed for a pinned file.
        if (!string.IsNullOrEmpty(uri.Query)) throw new InvalidDataException("downloadUrl must not carry a query string.");
        string name = request.FileName ?? string.Empty;
        if (name.Length is 0 or > 120 || name != Path.GetFileName(name) || !name.EndsWith(".safetensors", StringComparison.Ordinal)
            || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
            throw new InvalidDataException("A LoRA download must be a plain .safetensors file name.");
        if (request.SizeBytes <= 0 || request.SizeBytes > MaximumSingleDownloadBytes)
            throw new InvalidDataException("sizeBytes is outside PaRuX's supported AI storage budget.");
        return new ModelDownloadRequest { RepoId = "civitai/lora", FileName = name, DownloadUrl = uri.AbsoluteUri, SizeBytes = request.SizeBytes };
    }

    private ModelDownloadRequest ResolveDownloadRequest(ModelDownloadRequest request, out Entry? resumedEntry)
    {
        ArgumentNullException.ThrowIfNull(request);
        resumedEntry = null;
        if (!string.IsNullOrWhiteSpace(request.ResumeFromDownloadId))
        {
            if (!_jobs.TryGetValue(request.ResumeFromDownloadId, out Entry? previous))
                throw new InvalidDataException("The download to resume was not found in the current PaRuX session.");

            lock (previous.Gate)
            {
                if (previous.Status.Status is not ("cancelled" or "failed" or "paused"))
                    throw new InvalidOperationException("Only a paused, cancelled or failed download can be resumed.");
                resumedEntry = previous;
                ModelDownloadRequest resumedRequest = CloneRequest(previous.Request);
                // Destructive consent applies to this attempt, never to an earlier caller.
                // In particular, a paired client must not inherit desktop-only replacement rights
                // through ResumeFromDownloadId after a failed or paused download.
                resumedRequest.DiscardPartial = request.DiscardPartial;
                resumedRequest.ReplaceExisting = request.ReplaceExisting;
                return resumedRequest;
            }
        }

        return CloneRequest(request);
    }

    /// <summary>
    /// Security boundary for both desktop and paired-device callers. The downloader is not a
    /// generic fetch-to-disk primitive: it accepts only real Hugging Face model resolve URLs and
    /// writes only a simple model filename into PaRuX's flat managed directory.
    /// </summary>
    internal static ModelDownloadRequest ValidateDownloadRequest(ModelDownloadRequest request) =>
        ValidateDownloadRequest(request, allowUnclassifiedSafetensors: false);

    private static ModelDownloadRequest ValidateDownloadRequest(
        ModelDownloadRequest request, bool allowUnclassifiedSafetensors)
    {
        if (string.IsNullOrWhiteSpace(request.RepoId)
            || string.IsNullOrWhiteSpace(request.DownloadUrl)
            || string.IsNullOrWhiteSpace(request.FileName))
            throw new InvalidDataException("repoId, fileName, and downloadUrl are required.");

        string? revision = ModelRevisionIdentity.Normalize(request.Revision);
        if (request.Revision != null && revision == null)
            throw new InvalidDataException("revision must be an immutable 40- or 64-character hexadecimal commit SHA.");
        ModelDownloadLicenseEvidence? licenseEvidence = ValidateLicenseEvidence(request.LicenseEvidence);
        string? expectedSha256 = request.ExpectedSha256?.Trim();
        if (expectedSha256 != null && (expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit)))
            throw new InvalidDataException("expectedSha256 must be a 64-character hexadecimal digest.");
        expectedSha256 = expectedSha256?.ToLowerInvariant();

        string repoId = request.RepoId.Trim();
        string[] repoParts = repoId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (repoParts.Length != 2 || repoParts.Any(part => !IsSafeRepoPart(part)))
            throw new InvalidDataException("repoId must be a simple Hugging Face owner/repository id.");

        string fileName = request.FileName.Trim();
        if (!IsSafeManagedDownloadFileName(fileName))
            throw new InvalidDataException("fileName must be a simple .gguf or .safetensors file name with no path components.");

        string? mediaCheckpointType = string.IsNullOrWhiteSpace(request.MediaCheckpointType)
            ? null
            : request.MediaCheckpointType.Trim();
        if (mediaCheckpointType != null && mediaCheckpointType is not ("image" or "video" or "edit"))
            throw new InvalidDataException("mediaCheckpointType must be \"image\", \"video\", or \"edit\".");

        // Recommended media checkpoints are known at the server boundary. Derive their workflow
        // type when older clients omit it, and reject callers that try to route one into another
        // workflow. Unknown safetensors still need an explicit workflow so a caller cannot omit
        // the family gate by posting directly to the download API.
        RecommendedCheckpoint[] matchingRecommendations = RecommendedCheckpointsService.List
            .Where(checkpoint => string.Equals(checkpoint.HuggingFaceRepoId, repoId, StringComparison.Ordinal)
                && string.Equals(checkpoint.FileName, fileName, StringComparison.Ordinal))
            .ToArray();
        string[] recommendedTypes = matchingRecommendations
            .Select(checkpoint => checkpoint.Type)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (recommendedTypes.Length > 1)
            throw new InvalidDataException("This recommended checkpoint has ambiguous media workflow metadata.");
        string? recommendedType = recommendedTypes.SingleOrDefault();
        if (mediaCheckpointType != null && recommendedType != null
            && !string.Equals(mediaCheckpointType, recommendedType, StringComparison.Ordinal))
            throw new InvalidDataException("mediaCheckpointType does not match the recommended checkpoint workflow.");
        mediaCheckpointType ??= recommendedType;
        if (fileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            && mediaCheckpointType == null && !allowUnclassifiedSafetensors)
            throw new InvalidDataException("Safetensors media checkpoint downloads require mediaCheckpointType (image, video, or edit). The server derives it for recommended checkpoints.");

        if (request.SizeBytes < 0 || request.SizeBytes > MaximumSingleDownloadBytes)
            throw new InvalidDataException("sizeBytes is outside PaRuX's supported AI storage budget.");

        if (!Uri.TryCreate(request.DownloadUrl, UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("downloadUrl must be an HTTPS huggingface.co model resolve URL.");

        // System.Uri itself collapses dot-segments (including percent-encoded "%2e%2e") during
        // parsing per RFC 3986, so by the time uri.AbsolutePath is read a traversal segment may
        // already be silently gone. Checking pathSegments derived from AbsolutePath alone would
        // therefore miss an encoded ".." that Uri quietly folded away. The traversal check instead
        // walks the raw, un-normalized segments from OriginalString - the literal text the caller
        // submitted - and decodes each one independently so no segment-popping across boundaries
        // can hide a ".." from this check. The expected-prefix check below remains a second,
        // independent guard against escaping the declared repository.
        string rawAfterHost = uri.OriginalString[(uri.OriginalString.IndexOf(uri.Host, StringComparison.OrdinalIgnoreCase) + uri.Host.Length)..];
        int queryOrFragment = rawAfterHost.IndexOfAny(new[] { '?', '#' });
        if (queryOrFragment >= 0) rawAfterHost = rawAfterHost[..queryOrFragment];
        foreach (string rawSegment in rawAfterHost.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string decodedSegment;
            try { decodedSegment = Uri.UnescapeDataString(rawSegment); }
            catch (UriFormatException) { throw new InvalidDataException("downloadUrl contains an invalid encoded path."); }
            if (decodedSegment is "." or "..")
                throw new InvalidDataException("downloadUrl contains a traversal path segment.");
        }

        string decodedPath;
        try { decodedPath = Uri.UnescapeDataString(uri.AbsolutePath); }
        catch (UriFormatException) { throw new InvalidDataException("downloadUrl contains an invalid encoded path."); }
        if (decodedPath.Contains('\\'))
            throw new InvalidDataException("downloadUrl contains an invalid path separator.");

        string expectedPrefix = "/" + repoId + "/resolve/";
        if (!decodedPath.StartsWith(expectedPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("downloadUrl does not resolve a file from the declared Hugging Face repository.");
        string sourcePath = decodedPath[expectedPrefix.Length..];
        int revisionSeparator = sourcePath.IndexOf('/');
        if (revisionSeparator <= 0 || revisionSeparator == sourcePath.Length - 1)
            throw new InvalidDataException("downloadUrl must include a repository revision and file path.");
        string urlRevision = sourcePath[..revisionSeparator];
        if (revision != null && !string.Equals(urlRevision, revision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("revision does not match the Hugging Face resolve URL.");
        string sourceFileName = sourcePath[(sourcePath.LastIndexOf('/') + 1)..];
        if (!string.Equals(sourceFileName, fileName, StringComparison.Ordinal))
            throw new InvalidDataException("fileName must match the file resolved by downloadUrl.");

        return new ModelDownloadRequest
        {
            RepoId = repoId,
            Revision = revision,
            FileName = fileName,
            DownloadUrl = uri.AbsoluteUri,
            SizeBytes = request.SizeBytes,
            MediaCheckpointType = mediaCheckpointType,
            DiscardPartial = request.DiscardPartial,
            ReplaceExisting = request.ReplaceExisting,
            LicenseEvidence = licenseEvidence,
            ExpectedSha256 = expectedSha256,
            ResumeFromDownloadId = null
        };
    }

    private static ModelDownloadLicenseEvidence? ValidateLicenseEvidence(ModelDownloadLicenseEvidence? evidence)
    {
        if (evidence == null) return null; // Legacy callers remain explicitly unknown in the manifest.

        string status = evidence.MetadataStatus?.Trim() ?? string.Empty;
        string? license = evidence.PublisherDeclaredLicense;
        bool retrieved = status is ModelLicenseMetadataStatus.Declared or ModelLicenseMetadataStatus.NotDeclared;
        if (status is not (ModelLicenseMetadataStatus.Declared or ModelLicenseMetadataStatus.NotDeclared
            or ModelLicenseMetadataStatus.Unavailable or ModelLicenseMetadataStatus.NotProvided))
            throw new InvalidDataException("licenseEvidence.metadataStatus is not recognized.");

        if (status == ModelLicenseMetadataStatus.Declared)
        {
            if (string.IsNullOrWhiteSpace(license) || license.Length > 200)
                throw new InvalidDataException("A declared license value must be present and no longer than 200 characters.");
        }
        else if (!string.IsNullOrEmpty(license))
        {
            throw new InvalidDataException("A license value is only valid when metadataStatus is declared.");
        }

        bool requiresReview = status == ModelLicenseMetadataStatus.NotProvided
            ? false
            : ModelLicenseReviewRules.RequiresReview(license, retrieved);
        if (evidence.ReviewRequired != requiresReview)
            throw new InvalidDataException("licenseEvidence.reviewRequired does not match the captured metadata policy.");
        if (evidence.ReviewAcknowledged != requiresReview)
            throw new InvalidDataException(requiresReview
                ? "This repository metadata requires an affirmative review before download."
                : "An acknowledgement timestamp cannot be recorded when no review was required.");
        if (evidence.ReviewAcknowledged)
        {
            if (evidence.ReviewAcknowledgedUtc is not DateTime acknowledgedUtc
                || acknowledgedUtc.Kind != DateTimeKind.Utc
                || acknowledgedUtc > DateTime.UtcNow.AddMinutes(5))
                throw new InvalidDataException("A review acknowledgement requires a valid UTC timestamp.");
        }
        else if (evidence.ReviewAcknowledgedUtc.HasValue)
        {
            throw new InvalidDataException("A review timestamp cannot exist without an affirmative acknowledgement.");
        }

        if (status == ModelLicenseMetadataStatus.NotProvided)
        {
            if (evidence.MetadataObservedUtc.HasValue)
                throw new InvalidDataException("Unprovided legacy metadata cannot have an observation timestamp.");
        }
        else if (evidence.MetadataObservedUtc is not DateTime observedUtc
            || observedUtc.Kind != DateTimeKind.Utc
            || observedUtc > DateTime.UtcNow.AddMinutes(5))
        {
            throw new InvalidDataException("Captured license metadata requires a valid UTC observation timestamp.");
        }

        return new ModelDownloadLicenseEvidence
        {
            MetadataStatus = status,
            PublisherDeclaredLicense = license,
            MetadataObservedUtc = evidence.MetadataObservedUtc,
            ReviewRequired = requiresReview,
            ReviewAcknowledged = evidence.ReviewAcknowledged,
            ReviewAcknowledgedUtc = evidence.ReviewAcknowledgedUtc
        };
    }

    private static ModelDownloadLicenseEvidence ValidateCandidateLicenseEvidence(
        ModelDiscoveryCandidate candidate,
        ModelDownloadLicenseEvidence? evidence,
        DateTime metadataObservedUtc)
    {
        ModelDownloadLicenseEvidence captured = ValidateLicenseEvidence(evidence)
            ?? throw new InvalidDataException("Candidate download requires explicit license metadata evidence.");
        string expectedStatus = ModelLicenseReviewRules.GetMetadataStatus(candidate.DeclaredLicense, metadataRetrieved: true);
        string? expectedLicense = string.IsNullOrWhiteSpace(candidate.DeclaredLicense) ? null : candidate.DeclaredLicense;
        bool expectedReview = ModelLicenseReviewRules.RequiresReview(candidate.DeclaredLicense, metadataRetrieved: true);
        if (!string.Equals(captured.MetadataStatus, expectedStatus, StringComparison.Ordinal)
            || !string.Equals(captured.PublisherDeclaredLicense, expectedLicense, StringComparison.Ordinal)
            || captured.MetadataObservedUtc != metadataObservedUtc
            || captured.ReviewRequired != expectedReview)
            throw new InvalidDataException("The license evidence does not match the current Candidate metadata snapshot.");
        return captured;
    }

    private static async Task<bool> IsCurrentCandidateArtifactAsync(
        ModelDiscoveryCandidate candidate, ModelDownloadLicenseEvidence licenseEvidence,
        string fileName, CancellationToken cancellationToken)
    {
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(fileName)
            || !string.Equals(Path.GetFileName(candidate.RepoFilePath), fileName, StringComparison.Ordinal))
            return false;
        try
        {
            ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(ModelsDirectory, fileName);
            if (provenance is null || provenance.SizeBytes <= 0
                || provenance.SizeBytes != candidate.DeclaredSizeBytes || provenance.IntegrityStatus != "verified"
                || !VerifiedDownload.IsValidSha256(candidate.DeclaredSha256)
                || provenance.ExpectedSha256 != candidate.DeclaredSha256
                || provenance.ComputedSha256 != candidate.DeclaredSha256
                || provenance.RepoId != candidate.RepoId || provenance.Revision != candidate.Revision
                || provenance.RepoFilePath != candidate.RepoFilePath
                || provenance.PinnedSourceUrl != candidate.PinnedUrl
                // A completed download may be reused only when its saved licence decision is
                // still consistent with the current Candidate terms. Legacy/missing or changed
                // evidence must take the explicit pinned-download flow again.
                || provenance.LicenseMetadataStatus != licenseEvidence.MetadataStatus
                || provenance.PublisherDeclaredLicense != licenseEvidence.PublisherDeclaredLicense
                || provenance.ReviewRequired != licenseEvidence.ReviewRequired
                || provenance.ReviewAcknowledged != licenseEvidence.ReviewAcknowledged
                || provenance.ReviewAcknowledgedUtc.HasValue != licenseEvidence.ReviewAcknowledgedUtc.HasValue)
                return false;

            string root = Path.GetFullPath(ModelsDirectory);
            string path = Path.GetFullPath(Path.Combine(root, fileName));
            if (!PaRuXPathSafety.IsWithin(root, path) || PaRuXPathSafety.SamePath(root, path)) return false;
            for (DirectoryInfo? parent = new(root); parent is not null; parent = parent.Parent)
                if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;

            var before = new FileInfo(path);
            if (!before.Exists || before.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || before.Length != provenance.SizeBytes || before.LastWriteTimeUtc != provenance.FileLastWriteUtc)
                return false;

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != provenance.SizeBytes) return false;
            string actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false)).ToLowerInvariant();
            var after = new FileInfo(path);
            return after.Exists && !after.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && after.Length == before.Length && after.LastWriteTimeUtc == before.LastWriteTimeUtc
                && string.Equals(actualSha256, provenance.ComputedSha256, StringComparison.Ordinal);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsSafeRepoPart(string part) =>
        part.Length is > 0 and <= 100
        && part is not "." and not ".."
        && part.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.');

    private static bool IsSafeManagedDownloadFileName(string fileName)
        => ModelDownloadProvenanceManifestStore.IsSafeFileName(fileName);

    /// <summary>
    /// A partial is resumable only for the same source identity. Older installations did not keep
    /// this sidecar; their main-branch rows remain resumable for compatibility, but an untracked
    /// partial is never appended to a newly revision-pinned download.
    /// </summary>
    private static long GetReusablePartialLength(ModelDownloadRequest request, bool createOnlyPublication, string? candidateKey, bool paired,
        string? expectedSha256, bool guidedAnonymousText = false)
    {
        string partialPath = ModelPartialPath(Path.Combine(ModelsDirectory, request.FileName), createOnlyPublication, candidateKey, paired, guidedAnonymousText);
        string identityPath = partialPath + ".source.json";
        try
        {
            lock (PartialSourceIdentityLock)
            {
                if (!File.Exists(partialPath)) return 0;
                PartialSourceIdentity? existing = File.Exists(identityPath)
                    ? JsonSerializer.Deserialize<PartialSourceIdentity>(File.ReadAllText(identityPath))
                    : null;
                if (existing == null ? !IsLegacyMainRevisionRequest(request) : !IsSamePartialSource(existing, request)
                    || !PreservesPartialDigest(existing.ExpectedSha256, expectedSha256))
                    return 0;
                return new FileInfo(partialPath).Length;
            }
        }
        catch { return 0; }
    }

    private static long PreparePartialForSource(ModelDownloadRequest request, string partialPath,
        long? expectedSizeBytes, string? expectedSha256, bool createOnlyPublication)
    {
        string identityPath = partialPath + ".source.json";
        var expected = new PartialSourceIdentity
        {
            RepoId = request.RepoId,
            Revision = request.Revision,
            FileName = request.FileName,
            DownloadUrl = request.DownloadUrl,
            // Recorded before any byte is written, so a restarted or resumed job knows what the file must become.
            ExpectedSizeBytes = expectedSizeBytes,
            ExpectedSha256 = expectedSha256
        };

        lock (PartialSourceIdentityLock)
        {
            Directory.CreateDirectory(ModelsDirectory);
            if (createOnlyPublication)
            {
                EnsureGuidedLibraryIsNotLinked();
                foreach (string path in new[] { partialPath, identityPath, identityPath + ".tmp", partialPath + ".validator" })
                {
                    if (TryReadGuidedPathAttributes(path) is { } attributes
                        && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                        throw new InvalidDataException("A linked guided model staging path was left unchanged.");
                }
            }
            if (File.Exists(partialPath))
            {
                bool hasIdentitySidecar = File.Exists(identityPath);
                PartialSourceIdentity? existing = null;
                try
                {
                    if (hasIdentitySidecar)
                        existing = JsonSerializer.Deserialize<PartialSourceIdentity>(File.ReadAllText(identityPath));
                }
                catch { /* An unreadable identity cannot authorize appending old bytes. */ }

                // Legacy main-branch partials may lack a sidecar. A present but unreadable or
                // invalid sidecar is not equivalent to missing metadata and must fail closed.
                bool identityCouldBeVerified = !hasIdentitySidecar || existing != null;
                bool sameSource = identityCouldBeVerified && (existing == null
                    ? IsLegacyMainRevisionRequest(request)
                    : IsSamePartialSource(existing, request)
                        && PreservesPartialDigest(existing.ExpectedSha256, expectedSha256)
                        && (!createOnlyPublication || (existing.ExpectedSha256 == expectedSha256
                            && existing.ExpectedSizeBytes == expectedSizeBytes)));

                if (!sameSource)
                {
                    if (createOnlyPublication || !request.DiscardPartial)
                        throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                            identityCouldBeVerified
                                ? "The existing partial belongs to a different model source and was preserved."
                                : "The existing partial source identity could not be verified, so it was preserved.",
                            createOnlyPublication ? "Review or move the existing staging file yourself, then retry the reviewed download."
                        : "Resume the original source, or explicitly retry with DiscardPartial=true to delete this partial and start over.");

                    try { File.Delete(partialPath); }
                    catch (Exception ex)
                    {
                        throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                            "The existing partial belongs to a different source and could not be discarded safely: " + ex.Message,
                            "Close anything using the partial file, check its permissions, then explicitly retry with DiscardPartial=true.");
                    }
                }
            }

            string temporaryIdentityPath = identityPath + ".tmp";
            File.WriteAllText(temporaryIdentityPath, JsonSerializer.Serialize(expected));
            File.Move(temporaryIdentityPath, identityPath, overwrite: true);
            return File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        }
    }

    private static bool IsLegacyMainRevisionRequest(ModelDownloadRequest request)
    {
        if (request.Revision != null
            || !Uri.TryCreate(request.DownloadUrl, UriKind.Absolute, out Uri? uri))
            return false;
        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 5
            && string.Equals(segments[2], "resolve", StringComparison.Ordinal)
            && string.Equals(segments[3], "main", StringComparison.Ordinal);
    }

    // A legacy unpinned partial may gain a verified expected digest, but a recorded
    // pin must not be erased or changed by re-queuing the same source.
    internal static bool PreservesPartialDigest(string? recorded, string? incoming) =>
        recorded is null || (VerifiedDownload.IsValidSha256(recorded)
            && string.Equals(recorded, incoming, StringComparison.OrdinalIgnoreCase));

    private static bool IsSamePartialSource(PartialSourceIdentity existing, ModelDownloadRequest request) =>
        string.Equals(existing.RepoId, request.RepoId, StringComparison.Ordinal)
        && string.Equals(existing.Revision, request.Revision, StringComparison.Ordinal)
        && string.Equals(existing.FileName, request.FileName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(existing.DownloadUrl, request.DownloadUrl, StringComparison.Ordinal);

    private static ModelDownloadFailure CandidateDestinationOccupied() => new(ModelDownloadFailureClass.Permanent,
        "An existing Candidate destination could not be verified and was left unchanged.",
        "Review or move the existing file yourself, then retry from Model Hub.");

    private static ModelDownloadFailure? GetCompletedFileReplacementFailure(ModelDownloadRequest request)
    {
        string finalPath = Path.Combine(ModelsDirectory, request.FileName);
        if (!File.Exists(finalPath)) return null;

        ModelDownloadProvenance? existing = ModelDownloadProvenanceManifestStore.Get(ModelsDirectory, request.FileName);
        if (existing is null || !IsCurrentFileIdentity(new FileInfo(finalPath), existing)) return null;

        (string? repoFilePath, string? pinnedSourceUrl) = ModelDownloadProvenanceManifestStore.SourceIdentityFromValidatedUrl(
            request.RepoId, request.Revision, request.DownloadUrl);
        bool sameSource = repoFilePath is not null && pinnedSourceUrl is not null
            && existing.RepoFilePath is not null && existing.PinnedSourceUrl is not null
            && string.Equals(existing.RepoId, request.RepoId, StringComparison.Ordinal)
            && string.Equals(existing.Revision, request.Revision, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.RepoFilePath, repoFilePath, StringComparison.Ordinal)
            && string.Equals(existing.PinnedSourceUrl, pinnedSourceUrl, StringComparison.Ordinal);
        return sameSource ? null : new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
            "The completed managed model file belongs to a different source and was left unchanged.",
            "To replace it, explicitly retry with ReplaceExisting=true, or choose a different filename.");
    }

    private ModelDownloadStatus RecordRejectedDownload(
        ModelDownloadRequest request,
        ModelDownloadFailure failure,
        bool triggerCompletionHandler,
        string? candidateKey,
        long? exactSizeBytes)
    {
        DateTime now = DateTime.UtcNow;
        var status = new ModelDownloadStatus
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = "failed",
            FileName = request.FileName,
            Revision = request.Revision,
            TotalBytes = request.SizeBytes,
            Error = failure.Message,
            FailureClass = failure.FailureClass,
            Remediation = failure.Remediation,
            HttpStatusCode = failure.HttpStatusCode,
            CreatedUtc = now,
            UpdatedUtc = now
        };
        var entry = new Entry(status, request, triggerCompletionHandler, candidateKey, exactSizeBytes,
            allowUnclassifiedSafetensors: false) { CreateOnlyPublication = candidateKey is not null };
        _jobs[status.Id] = entry;
        if (candidateKey != null) _candidateDownloadJobs[candidateKey] = status.Id;
        return Snapshot(entry);
    }

    private static bool PartialBelongsToSource(string partialPath, ModelDownloadRequest request)
    {
        if (!File.Exists(partialPath)) return false;
        string identityPath = partialPath + ".source.json";
        if (!File.Exists(identityPath)) return IsLegacyMainRevisionRequest(request);
        try
        {
            PartialSourceIdentity? existing = JsonSerializer.Deserialize<PartialSourceIdentity>(File.ReadAllText(identityPath));
            return existing != null && IsSamePartialSource(existing, request);
        }
        catch { return false; }
    }

    private static SemaphoreSlim GetDestinationDownloadSlot(string fileName)
    {
        string key = Path.GetFullPath(Path.Combine(ModelsDirectory, fileName));
        return DestinationDownloadSlots.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }

    private static void DeletePartialArtifacts(string partialPath)
    {
        if (File.Exists(partialPath)) File.Delete(partialPath);
        string identityPath = partialPath + ".source.json";
        if (File.Exists(identityPath)) File.Delete(identityPath);
        string temporaryIdentityPath = identityPath + ".tmp";
        if (File.Exists(temporaryIdentityPath)) File.Delete(temporaryIdentityPath);
        ResumeValidator.Delete(partialPath);
    }

    private static void TryDeletePartialArtifacts(string partialPath)
    {
        try { DeletePartialArtifacts(partialPath); } catch { }
    }

    private static string BuildHuggingFaceResolveUrl(string repoId, string repoFilePath)
    {
        string[] segments = repoFilePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string escapedPath = string.Join('/', segments.Select(Uri.EscapeDataString));
        return "https://huggingface.co/" + repoId + "/resolve/main/" + escapedPath;
    }

    private static ModelDownloadRequest CloneRequest(ModelDownloadRequest request) => new()
    {
        RepoId = request.RepoId,
        Revision = request.Revision,
        FileName = request.FileName,
        DownloadUrl = request.DownloadUrl,
        SizeBytes = request.SizeBytes,
        MediaCheckpointType = request.MediaCheckpointType,
        DiscardPartial = request.DiscardPartial,
        ReplaceExisting = request.ReplaceExisting,
        LicenseEvidence = request.LicenseEvidence == null ? null : new ModelDownloadLicenseEvidence
        {
            MetadataStatus = request.LicenseEvidence.MetadataStatus,
            PublisherDeclaredLicense = request.LicenseEvidence.PublisherDeclaredLicense,
            MetadataObservedUtc = request.LicenseEvidence.MetadataObservedUtc,
            ReviewRequired = request.LicenseEvidence.ReviewRequired,
            ReviewAcknowledged = request.LicenseEvidence.ReviewAcknowledged,
            ReviewAcknowledgedUtc = request.LicenseEvidence.ReviewAcknowledgedUtc
        },
        ExpectedSha256 = request.ExpectedSha256,
        ResumeFromDownloadId = null
    };

    /// <summary>The bandwidth limit shared by every model transfer (zero means unlimited).</summary>
    public ModelDownloadTransferSettings GetTransferSettings() => new()
    {
        BandwidthLimitMegabytesPerSecond = _bandwidth.MegabytesPerSecond
    };

    /// <summary>Applies a new shared limit at once and remembers it for the next start.</summary>
    public void SetBandwidthLimitMegabytesPerSecond(double megabytesPerSecond)
    {
        if (!double.IsFinite(megabytesPerSecond) || megabytesPerSecond < 0
            || megabytesPerSecond > ModelDownloadSettingsStore.MaximumMegabytesPerSecond)
            throw new ArgumentOutOfRangeException(nameof(megabytesPerSecond),
                "The bandwidth limit must be between 0 (unlimited) and 10000 megabytes per second.");
        _bandwidth.SetMegabytesPerSecond(megabytesPerSecond);
        if (_stateDirectory is not null)
            ModelDownloadSettingsStore.SaveBandwidthLimitMegabytesPerSecond(_stateDirectory, megabytesPerSecond);
    }

    /// <summary>Whether a Hugging Face token is saved and how it is protected. The token itself is never returned.</summary>
    public ModelDownloadCredentialStatus GetHubCredentialStatus() => new()
    {
        TokenConfigured = _hubTokenConfigured,
        Protection = _stateDirectory is null ? "not persisted on this host" : ModelHubTokenStore.Protection(_stateDirectory)
    };

    /// <summary>Saves the hub token, or removes it for an empty value. It is attached only to the official hub host.</summary>
    public void SetHubToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            ClearHubToken();
            return;
        }
        if (_stateDirectory is null)
            throw new InvalidOperationException("This host does not persist credentials, so a Hugging Face token cannot be saved.");
        ModelHubTokenStore.Save(_stateDirectory, token.Trim());
        _hubTokenConfigured = true;
    }

    public bool ClearHubToken()
    {
        if (_stateDirectory is null)
        {
            _hubTokenConfigured = false;
            return false;
        }

        bool cleared = ClearHubTokenStore(_stateDirectory);
        // Clear reports false only when no token file was there to delete; the status must follow what is saved.
        if (cleared || !ModelHubTokenStore.Exists(_stateDirectory)) _hubTokenConfigured = false;
        return cleared;
    }

    /// <summary>Token for one request. Callers attach it only through <see cref="AttachHubAuthorization"/>.</summary>
    /// <summary>Optional CivitAI token from the protected settings store (or the test hook). Never logged or placed in a URL.</summary>
    internal Func<string?>? LoraTokenProvider { get; set; }
    private string? ResolveLoraToken() =>
        LoraTokenProvider is not null ? LoraTokenProvider()
        : _stateDirectory is null ? null
        : LoraTokenStore.Load(_stateDirectory);

    private HttpClient RequireAnonymousGuidedTransport()
    {
        if (_guidedAnonymousHttp.DefaultRequestHeaders.Authorization is not null
            || _guidedAnonymousHttp.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidOperationException("Anonymous guided publisher access could not be established.");
        return _guidedAnonymousHttp;
    }

    private string? ResolveHubToken() =>
        _hubTokenOverride is not null ? _hubTokenOverride()
        : _stateDirectory is null ? null
        : ModelHubTokenStore.Load(_stateDirectory);

    /// <summary>The access token travels only to the official hub host: never in a URL, never to a CDN or another host.</summary>
    private static void AttachHubAuthorization(HttpRequestMessage message, string? hubToken)
    {
        if (hubToken is not null && message.RequestUri is { } uri && ModelDownloadHostPolicy.IsOfficialHubHost(uri.Host))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hubToken);
    }

    public IReadOnlyList<ModelDownloadStatus> List() => _jobs.Values.Select(Snapshot).OrderByDescending(s => s.CreatedUtc).ToList();

    internal bool HasActiveManagedTransferWork => _downloadSlots.CurrentCount != MaxConcurrentDownloads
        || _jobs.Any(job => job.Value.Status.Status is "queued" or "downloading" or "retrying");

    public ModelDownloadStatus? Get(string id) => _jobs.TryGetValue(id, out Entry? entry) ? Snapshot(entry) : null;

    internal IReadOnlyList<ModelDownloadStatus> ListForPrincipal(bool desktopOwner) => _jobs.Values
        .Where(entry => desktopOwner || entry.PairedPermit is null)
        .Select(Snapshot).OrderByDescending(status => status.CreatedUtc).ToList();

    internal bool CanAccessGenericJob(string id, bool desktopOwner) => _jobs.TryGetValue(id, out Entry? entry)
        && (desktopOwner || entry.PairedPermit is null);

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out Entry? entry)) return false;
        lock (entry.Gate)
        {
            if (entry.Status.Status is "completed" or "failed" or "cancelled") return false;
            if (entry.Status.Status == "paused")
            {
                // A paused job has no running transfer to stop, so it is cancelled directly. Its partial stays.
                MarkTerminal(entry, "cancelled", ModelDownloadFailureClass.Cancelled, null, null, null);
                entry.PausedForGaming = false;
                return true;
            }
        }
        entry.Cancellation.Cancel();
        return true;
    }

    /// <summary>
    /// Explicit pause for a queued, downloading or retrying job. The transfer stops at its next await, the
    /// partial file and its identity sidecar are kept, and the job reports "paused" (never "cancelled").
    /// Resume continues from the same partial. Returns false for jobs that are not active.
    /// </summary>
    public bool Pause(string id)
    {
        if (!_jobs.TryGetValue(id, out Entry? entry)) return false;
        lock (entry.Gate)
        {
            if (entry.Status.Status is not ("queued" or "downloading" or "retrying")) return false;
            entry.PauseRequested = true;
            try { entry.RunCancellation?.Cancel(); }
            catch (ObjectDisposedException) { /* the dispatch already finished; the status will settle on its own */ }
            return true;
        }
    }

    /// <summary>
    /// Pause/Resume alone left no way to actually abandon a download: a paused or failed job (and
    /// its .partial bytes on disk) would otherwise sit there forever with only "Resume" offered -
    /// confirmed live as a real gap behind the "can't even cancel a download" report. Restricted to
    /// the same terminal states Cancel already refuses to touch (a "completed" job is an installed
    /// model, not a download to discard) so this can never race a transfer still in flight.
    /// </summary>
    public bool Remove(string id)
    {
        if (!_jobs.TryGetValue(id, out Entry? entry)) return false;
        lock (entry.Gate)
        {
            if (RequiresPlanReview(entry) || entry.Status.Status is not ("cancelled" or "failed" or "paused")) return false;
        }
        SemaphoreSlim destinationSlot = GetDestinationDownloadSlot(entry.Request.FileName);
        // Bounded, so a transfer holding this destination cannot pin the request thread for as long as it runs. A busy
        // destination reports "not removed", and the caller can retry once that transfer has released it.
        if (!destinationSlot.Wait(TimeSpan.FromSeconds(5))) return false;
        try
        {
            string partialPath = ModelPartialPath(Path.Combine(ModelsDirectory, entry.Request.FileName),
                entry.CreateOnlyPublication, entry.CandidateKey, entry.PairedPermit is not null, entry.GuidedAnonymousText);
            // Resume can continue the same exact scoped entry. Recheck under its lock
            // after taking the destination slot, and don't delete a retired plan's reusable input.
            lock (entry.Gate)
            {
                if (entry.PlanInternet is not null && (RequiresPlanReview(entry)
                    || entry.Status.Status is not ("cancelled" or "failed" or "paused"))) return false;
                if (!_jobs.TryRemove(id, out _)) return false;
                if (PartialBelongsToSource(partialPath, entry.Request)) DeletePartialArtifacts(partialPath);
            }
        }
        catch { /* best-effort partial cleanup; the job entry is already gone either way */ }
        finally { destinationSlot.Release(); }
        return true;
    }

    private async Task DispatchDownloadAsync(Entry entry, ModelDownloadRequest request, string[]? verificationRoster = null)
    {
        SemaphoreSlim destinationSlot = GetDestinationDownloadSlot(request.FileName);
        bool destinationAcquired = false;
        bool downloadSlotAcquired = false;
        // One run-scoped token: a pause stops queueing, the transfer and any retry wait; a cancel stops all of them.
        using var run = entry.PlanInternet is { } internet
            ? CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, internet.Epoch)
            : CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, entry.PairedNetworkCancellation);
        using var monitorLifetime = new CancellationTokenSource();
        Task monitor = entry.PairedContinue is { } stillAllowed
            ? WatchPairedAuthorityAsync(stillAllowed, run, monitorLifetime.Token) : Task.CompletedTask;
        lock (entry.Gate)
        {
            entry.RunCancellation = run;
            if (entry.PauseRequested) run.Cancel(); // a pause that arrived before this job was dispatched
        }
        try
        {
            await destinationSlot.WaitAsync(run.Token);
            destinationAcquired = true;
            await _downloadSlots.WaitAsync(run.Token);
            downloadSlotAcquired = true;
            CheckPlanInternet(entry.PlanInternet, run.Token);
            if (verificationRoster is not null)
                await VerifyLandedGuidedSplitAsync(entry, verificationRoster, run.Token).ConfigureAwait(false);
            else
                await RunDownloadAsync(entry, request, run).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (entry.Cancellation.IsCancellationRequested)
                MarkTerminal(entry, "cancelled", ModelDownloadFailureClass.Cancelled, null, null, null);
            else if (PlanInternetRevoked(entry))
                MarkPlanInternetRevoked(entry);
            else if (PairedAuthorityRevoked(entry))
                MarkPairedAuthorityRevoked(entry);
            else
                MarkPaused(entry, null, pausedForGaming: false);
        }
        finally
        {
            // Join the monitor before disposing the token it can cancel.
            await monitorLifetime.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
            lock (entry.Gate) entry.RunCancellation = null;
            if (downloadSlotAcquired) _downloadSlots.Release();
            if (destinationAcquired) destinationSlot.Release();
        }
    }

    private const string SplitVerificationPaused = "The landed split set has not been verified. Resume checks the existing files without downloading.";

    private bool OwnsSplitVerificationRoster(Entry entry, string[] roster)
    {
        if (entry.SplitSet is not { } set || entry.ScopedPlanKey is not { } key
            || !_planDownloadJobs.TryGetValue(key, out string[]? current) || !ReferenceEquals(current, roster))
            return false;
        return roster.Contains(entry.Status.Id) && roster.All(id => _jobs.TryGetValue(id, out Entry? job)
            && ReferenceEquals(job.SplitSet, set) && job.ScopedPlanKey == key
            && ReferenceEquals(job.PlanInternet, entry.PlanInternet));
    }

    private async Task VerifyLandedGuidedSplitAsync(Entry entry, string[] roster, CancellationToken run)
    {
        using var gaming = new GamingHardOffWatch(GamingActive, run);
        CancellationToken ct = gaming.Token;
        string key = entry.ScopedPlanKey!;
        PlanStartSlot slot = AcquirePlanStartSlot(key);
        bool slotEntered = false;
        try
        {
            await slot.Gate.WaitAsync(ct).ConfigureAwait(false);
            slotEntered = true;
            CheckPlanInternet(entry.PlanInternet, ct);
            if (!entry.SplitVerificationPending || GamingActive() || !OwnsSplitVerificationRoster(entry, roster))
            {
                MarkPaused(entry, SplitVerificationPaused, pausedForGaming: false);
                return;
            }

            lock (entry.Gate) entry.SplitVerificationChecking = true;
            BeforeLandedSplitVerificationForTests?.Invoke();
            SplitSetCompletionTracker set = entry.SplitSet!;
            ModelDownloadLicenseEvidence? terms = entry.Request.LicenseEvidence;
            // Keep every read handle across hashing and final proof. No pathname repair, new
            // provenance, transfer, benchmark callback or activation belongs to this branch.
            var result = await ManagedSplitSetAdmission.OpenAsync(ModelsDirectory, set.FirstPartPath, ct)
                .ConfigureAwait(false);
            using ManagedSplitSetAdmission? held = result.Admission;
            if (held?.CaptureUpdateReview(ct) is not { } observed
                || observed.RepoId != entry.Request.RepoId || observed.Revision != entry.Request.Revision
                || terms?.PublisherDeclaredLicense != observed.License || observed.Parts.Length != set.Files.Count
                || !observed.Parts.Zip(set.Files.OrderBy(file => file.Index), (part, pin) => part.FileName == pin.FileName
                    && part.PublisherPath == pin.RepoFilePath && part.Sha256 == pin.Sha256 && part.Size == pin.SizeBytes).All(match => match))
            {
                MarkPaused(entry, SplitVerificationPaused, pausedForGaming: false);
                return;
            }

            lock (entry.Gate)
            {
                if (!StartPlanOperation(entry.PlanInternet, () =>
                {
                    if (GamingActive() || !entry.SplitVerificationPending
                        || entry.PauseRequested || !OwnsSplitVerificationRoster(entry, roster)
                        || held.CaptureUpdateReview(ct) is not { } current || current.RepoId != observed.RepoId
                        || current.Revision != observed.Revision || current.License != observed.License
                        || !current.Parts.SequenceEqual(observed.Parts))
                        return false;
                    ct.ThrowIfCancellationRequested();
                    entry.SplitVerificationPending = false;
                    entry.Status.Status = ModelDownloadStatus.VerifiedExisting;
                    entry.Status.LocalPath = Path.Combine(ModelsDirectory, entry.Request.FileName);
                    entry.Status.VerificationStatus = "verified";
                    entry.Status.Error = null;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                    return true;
                }, ct))
                    MarkPaused(entry, SplitVerificationPaused, pausedForGaming: false);
            }
        }
        catch (OperationCanceledException) when (gaming.Triggered && !run.IsCancellationRequested)
        {
            MarkPaused(entry, SplitVerificationPaused, pausedForGaming: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MarkPaused(entry, SplitVerificationPaused, pausedForGaming: false);
        }
        finally
        {
            lock (entry.Gate) entry.SplitVerificationChecking = false;
            if (slotEntered) slot.Gate.Release();
            ReleasePlanStartSlot(key, slot);
        }
    }

    private static async Task WatchPairedAuthorityAsync(Func<bool> authority, CancellationTokenSource run,
        CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            do
            {
                if (PairedAuthorityIsCurrent(authority)) continue;
                await run.CancelAsync().ConfigureAwait(false);
                return;
            } while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static bool PairedAuthorityIsCurrent(Func<bool> authority)
    {
        try { return authority(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { return false; }
    }

    private static bool PlanInternetRevoked(Entry entry) => entry.PlanInternet?.IsCurrent == false;

    private bool RequiresPlanReview(Entry entry) => entry.PlanInternet is not null
        && entry.Status.Status is "paused" or "failed" or "cancelled"
        && (entry.Status.Status == "cancelled" || entry.Status.FailureClass == ModelDownloadFailureClass.Permanent
            || PlanInternetRevoked(entry)
            || !_planDownloadJobs.TryGetValue(entry.ScopedPlanKey!, out string[]? ids) || !ids.Contains(entry.Status.Id));

    private static void MarkPlanInternetRevoked(Entry entry) => MarkTerminal(entry, "failed",
        ModelDownloadFailureClass.Permanent, "Internet permission ended during the guided GGUF transfer.",
        "Enable Internet and review the complete GGUF download plan again. Any partial bytes were kept.", null);

    private static void CheckPlanInternet(RuntimeDependencyInternetAdmission? admission, CancellationToken ct)
    {
        if (admission is null) return;
        ct.ThrowIfCancellationRequested();
        if (!admission.IsCurrent) throw new OperationCanceledException(admission.Epoch);
    }

    private static T StartPlanOperation<T>(RuntimeDependencyInternetAdmission? admission, Func<T> start, CancellationToken ct)
    {
        if (admission is null) return start();
        try { return admission.Start(() => { ct.ThrowIfCancellationRequested(); return start(); }); }
        catch (InvalidOperationException) when (!admission.IsCurrent)
        { throw new OperationCanceledException(admission.Epoch); }
    }

    private static bool PairedAuthorityRevoked(Entry entry) => entry.PairedContinue is { } check
        && (entry.PairedNetworkCancellation.IsCancellationRequested || !PairedAuthorityIsCurrent(check));

    private static void MarkPairedAuthorityRevoked(Entry entry) => MarkTerminal(entry, "failed",
        ModelDownloadFailureClass.Permanent, "The paired model download authorization ended.",
        "Review a new offer after the desktop owner authorizes it.", null);

    /// <summary>
    /// Runs the job through its attempts. Transient failures wait an exponential, jittered delay and
    /// resume from the partial file; permanent, auth and disk failures stop at once with an explicit
    /// class and remediation. A pause or cancel always ends the wait and the transfer promptly.
    /// </summary>
    private async Task RunDownloadAsync(Entry entry, ModelDownloadRequest request, CancellationTokenSource run)
    {
        if (entry.CreateOnlyPublication)
        {
            try { EnsureGuidedLibraryIsNotLinked(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                MarkTerminal(entry, "failed", ModelDownloadFailureClass.Permanent,
                    "The guided managed library could not be verified.", "Choose an unlinked, writable library.", null);
                return;
            }
        }
        Directory.CreateDirectory(ModelsDirectory);
        string finalPath = Path.Combine(ModelsDirectory, request.FileName);
        string partialPath = ModelPartialPath(finalPath, entry.CreateOnlyPublication, entry.CandidateKey, entry.PairedPermit is not null, entry.GuidedAnonymousText);
        if (entry.CreateOnlyPublication && TryReadGuidedPathAttributes(finalPath) is not null)
        {
            ModelDownloadFailure occupied = entry.CandidateKey is not null ? CandidateDestinationOccupied()
                : new(ModelDownloadFailureClass.Permanent, "A file already occupies the guided model destination and was left unchanged.",
                    "Refresh guided setup to verify the existing file.");
            MarkTerminal(entry, "failed", occupied.FailureClass, occupied.Message, occupied.Remediation, occupied.HttpStatusCode);
            return;
        }
        ModelDownloadTransferPolicy policy = TransferPolicy;

        // Recheck after acquiring the per-destination slot. Another job may have published a
        // different source while this request waited in the queue.
        if (!request.ReplaceExisting && GetCompletedFileReplacementFailure(request) is { } queuedReplacementFailure)
        {
            MarkTerminal(entry, "failed", queuedReplacementFailure.FailureClass, queuedReplacementFailure.Message,
                queuedReplacementFailure.Remediation, queuedReplacementFailure.HttpStatusCode);
            return;
        }

        for (int attempt = 1; ; attempt++)
        {
            CheckPlanInternet(entry.PlanInternet, run.Token);
            // Queued or retrying jobs never start while Gaming Mode holds the gate.
            if (GamingActive())
            {
                if (entry.PairedContinue is not null) MarkPairedAuthorityRevoked(entry);
                else MarkPaused(entry, GamingPauseReason, pausedForGaming: true);
                return;
            }
            // Gaming Mode pauses transfers (network/disk contention): the token is cancelled the moment
            // the marker appears and the .partial is kept, so a later resume continues byte-exactly.
            using var gaming = new GamingHardOffWatch(GamingActive, run.Token);
            CancellationToken ct = gaming.Token;
            lock (entry.Gate)
            {
                entry.Status.Status = "downloading";
                // A new attempt starts clean: the previous attempt's failure is no longer the current state.
                entry.Status.FailureClass = null;
                entry.Status.Error = null;
                entry.Status.ErrorDetail = null;
                entry.Status.Remediation = null;
                entry.Status.HttpStatusCode = null;
                entry.Status.Attempt = attempt;
                entry.Status.MaxAttempts = policy.MaxAttempts;
                entry.Status.NextRetryUtc = null;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }

            ModelDownloadFailure failure;
            try
            {
                string computedSha256 = await RunTransferAttemptAsync(entry, request, partialPath, ct);
                if (request.MediaCheckpointType is { } mediaType
                    && request.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
                {
                    MediaDependencyError? refusal = null;
                    try
                    {
                        MediaCheckpointResolution.EnsureFamilyAllowed(mediaType, partialPath, out refusal);
                    }
                    catch (InvalidDataException exception)
                    {
                        // The staged file cannot become a managed checkpoint. Preserve the typed reason
                        // but discard the bytes so a later retry cannot reuse an incompatible file.
                        lock (entry.Gate) entry.Status.ErrorDetail = refusal;
                        TryDeletePartialArtifacts(partialPath);
                        throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent, exception.Message,
                            refusal?.NextAction ?? "Choose a supported checkpoint for this workflow.");
                    }
                }
                if (!request.ReplaceExisting && GetCompletedFileReplacementFailure(request) is { } replacementFailure)
                    throw replacementFailure;
                await PublishCompletedDownloadAsync(entry, request, finalPath, partialPath, computedSha256, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested)
            {
                MarkTerminal(entry, "cancelled", ModelDownloadFailureClass.Cancelled, null, null, null);
                return;
            }
            catch (OperationCanceledException) when (PlanInternetRevoked(entry))
            {
                MarkPlanInternetRevoked(entry);
                return;
            }
            catch (OperationCanceledException) when (PairedAuthorityRevoked(entry))
            {
                MarkPairedAuthorityRevoked(entry);
                return;
            }
            catch (OperationCanceledException) when (entry.PauseRequested)
            {
                MarkPaused(entry, null, pausedForGaming: false);
                return;
            }
            catch (OperationCanceledException) when (gaming.Triggered)
            {
                if (entry.PairedContinue is not null) MarkPairedAuthorityRevoked(entry);
                else MarkPaused(entry, GamingPauseReason, pausedForGaming: true);
                return;
            }
            catch (OperationCanceledException)
            {
                failure = new ModelDownloadFailure(ModelDownloadFailureClass.Transient,
                    "The transfer was interrupted.", "PaRuX retries automatically and keeps the partial file.");
            }
            catch (ModelDownloadFailure exception)
            {
                failure = exception;
            }
            catch (DownloadByteLimitExceededException exception)
            {
                TryDeletePartialArtifacts(partialPath);
                failure = new ModelDownloadFailure(ModelDownloadFailureClass.Permanent, exception.Message,
                    "Choose a source whose size matches the declared model size.");
            }
            catch (HttpRequestException exception)
            {
                failure = new ModelDownloadFailure(ModelDownloadFailureClass.Transient,
                    "Network error during the transfer: " + exception.Message,
                    "PaRuX retries automatically and keeps the partial file.");
            }
            catch (IOException exception) when (IsDiskFull(exception))
            {
                failure = new ModelDownloadFailure(ModelDownloadFailureClass.Disk, "The model drive is full.",
                    "Free space on the model drive, then press Retry. The partial file is kept.");
            }
            catch (Exception exception)
            {
                failure = new ModelDownloadFailure(ModelDownloadFailureClass.Permanent, exception.Message,
                    "Check the source and the model drive, then press Retry or choose another file.");
            }

            if (failure.Retryable && attempt < policy.MaxAttempts)
            {
                TimeSpan delay = ModelDownloadRetrySchedule.DelayAfter(attempt, policy, failure.RetryAfter, Random.Shared);
                lock (entry.Gate)
                {
                    entry.Status.Status = "retrying";
                    entry.Status.FailureClass = failure.FailureClass;
                    entry.Status.Error = failure.Message;
                    entry.Status.Remediation = failure.Remediation;
                    entry.Status.HttpStatusCode = failure.HttpStatusCode;
                    entry.Status.NextRetryUtc = DateTime.UtcNow + delay;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
                try
                {
                    await Task.Delay(delay, run.Token);
                }
                catch (OperationCanceledException)
                {
                    if (entry.Cancellation.IsCancellationRequested)
                        MarkTerminal(entry, "cancelled", ModelDownloadFailureClass.Cancelled, null, null, null);
                    else if (PlanInternetRevoked(entry))
                        MarkPlanInternetRevoked(entry);
                    else if (PairedAuthorityRevoked(entry))
                        MarkPairedAuthorityRevoked(entry);
                    else
                        MarkPaused(entry, null, pausedForGaming: false);
                    return;
                }
                continue;
            }

            string remediation = failure.Retryable
                ? failure.Remediation + " Automatic retries were exhausted; press Retry when the connection is stable."
                : failure.Remediation;
            MarkTerminal(entry, "failed", failure.FailureClass, failure.Message, remediation, failure.HttpStatusCode);
            return;
        }
    }

    /// <summary>One transfer attempt: resume from the partial when the source identity matches, stream with
    /// stall detection, verify the digest and return the computed SHA-256. The caller publishes the file.</summary>
    private async Task<string> RunTransferAttemptAsync(Entry entry, ModelDownloadRequest request, string partialPath, CancellationToken ct)
    {
        CheckPairedPermit(entry.PairedPermit);
        string? hubToken = !entry.GuidedAnonymousText && entry.PairedPermit is null ? ResolveHubToken() : null;
        bool pinnedStaging = entry.CreateOnlyPublication || entry.CandidateKey is not null;
        long alreadyDownloaded = PreparePartialForSource(request, partialPath,
            entry.ExactSizeBytes ?? entry.DeclaredSizeBytes, entry.Status.Sha256, pinnedStaging);
        if (alreadyDownloaded > _maximumSingleDownloadBytes
            || entry.ExactSizeBytes is long exactPartialSize && alreadyDownloaded > exactPartialSize)
        {
            TryDeletePartialArtifacts(partialPath);
            throw new DownloadByteLimitExceededException("The existing partial download exceeds the verified model size limit.");
        }
        lock (entry.Gate)
        {
            entry.Status.BytesDownloaded = alreadyDownloaded;
            entry.Speed.Record(alreadyDownloaded, DateTime.UtcNow);
        }

        // Re-checked at each start: the queue may have waited while other transfers took space.
        long remainingBytes = entry.Status.TotalBytes > 0 ? Math.Max(0, entry.Status.TotalBytes - alreadyDownloaded) : 0;
        long promised = PromisedBytesToOtherJobs(entry);
        string? shortfall = FreeSpaceShortfall(remainingBytes + promised,
            promised > 0 ? TransferPolicy.FreeSpaceReserveWithOtherTransfersBytes : TransferPolicy.FreeSpaceReserveBytes);
        if (shortfall != null)
            throw new ModelDownloadFailure(ModelDownloadFailureClass.Disk, shortfall,
                shortfall == FreeSpaceUnknownMessage
                    ? "Choose a writable folder, then press Retry. The partial file is kept."
                    : "Free space on the model drive, then press Retry. The partial file is kept.");

        HttpResponseMessage? response = null;
        long? resumedTotal = null;
        try
        {
            if (alreadyDownloaded > 0)
            {
                // If the source file changed since the first attempt, If-Range makes it answer 200 with the
                // whole new file instead of a tail that would be appended to a stale prefix.
                EntityTagHeaderValue? savedValidator = ResumeValidator.Read(partialPath);
                HttpResponseMessage rangeResponse = await SendTransferRequestAsync(request.DownloadUrl, alreadyDownloaded, hubToken, ct, entry.LoraLane,
                    savedValidator, entry.PairedPermit, entry.PlanInternet, entry.GuidedAnonymousText);
                if (rangeResponse.StatusCode == HttpStatusCode.PartialContent &&
                    TryReadCompleteModelTail(rangeResponse, alreadyDownloaded, savedValidator, out long completeRangeTotal))
                {
                    response = rangeResponse;
                    resumedTotal = completeRangeTotal;
                }
                else if (rangeResponse.StatusCode == HttpStatusCode.PartialContent)
                {
                    // A 206 must prove the complete exact byte tail, not an arbitrary slice.
                    rangeResponse.Dispose();
                    try { File.Delete(partialPath); } catch { }
                    ResumeValidator.Delete(partialPath);
                    alreadyDownloaded = 0;
                }
                else if (rangeResponse.IsSuccessStatusCode || rangeResponse.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // The source ignored or refused the range: this file restarts from byte zero.
                    rangeResponse.Dispose();
                    try { File.Delete(partialPath); } catch { }
                    ResumeValidator.Delete(partialPath);
                    alreadyDownloaded = 0;
                }
                else
                {
                    ModelDownloadFailure refusal = StatusFailure(rangeResponse, entry.LoraLane ? ResolveLoraToken() is not null : hubToken is not null, entry.LoraLane);
                    rangeResponse.Dispose();
                    throw refusal;
                }
            }

            response ??= await SendTransferRequestAsync(request.DownloadUrl, 0, hubToken, ct, entry.LoraLane, pairedPermit: entry.PairedPermit, planInternet: entry.PlanInternet,
                guidedAnonymousText: entry.GuidedAnonymousText);
            if (!response.IsSuccessStatusCode)
                throw StatusFailure(response, entry.LoraLane ? ResolveLoraToken() is not null : hubToken is not null, entry.LoraLane);

            bool resumed = resumedTotal is not null;
            if (!resumed && !IsWholeModelResponse(response))
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                    "The repository did not return a complete model response.",
                    "Retry with a source that serves the entire file. No incomplete model was published.");

            // Remember the validator of a fresh transfer so a later resume can prove the file is unchanged.
            if (!resumed) ResumeValidator.Write(partialPath, response.Headers.ETag);
            long? responseTotal = resumedTotal ?? response.Content.Headers.ContentLength;
            long total = responseTotal ?? entry.Status.TotalBytes;
            if (responseTotal is not null)
            {
                if (entry.DeclaredSizeBytes is long declaredSize && total != declaredSize)
                    throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                        "The repository response size does not match its previously declared size.",
                        "Choose another source, then press Retry. The partial file is kept for inspection.");
                entry.DeclaredSizeBytes ??= total;
            }
            if (total > _maximumSingleDownloadBytes
                || entry.ExactSizeBytes is long expectedSize && total != expectedSize)
                throw new DownloadByteLimitExceededException("The repository response size does not match the verified Candidate size limit.");
            lock (entry.Gate)
            {
                entry.Status.TotalBytes = total;
                entry.Status.BytesDownloaded = alreadyDownloaded;
            }

            FileMode fileMode = resumed ? FileMode.Append : FileMode.Create;
            using IncrementalHash contentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (resumed && alreadyDownloaded > 0)
                await AppendFileToHashAsync(partialPath, alreadyDownloaded, contentHash, ct);
            await using Stream source = await response.Content.ReadAsStreamAsync(ct);
            long downloaded = alreadyDownloaded;
            long nextFreeSpaceCheck = downloaded + TransferPolicy.FreeSpaceCheckIntervalBytes;
            long nextBudgetCheck = downloaded + TransferPolicy.BudgetCheckIntervalBytes;
            await using (FileStream target = new(partialPath, fileMode, FileAccess.Write))
            {
                byte[] buffer = new byte[1024 * 1024];
                int read;
                while ((read = await ReadWithStallGuardAsync(source, buffer, ct)) > 0)
                {
                    long nextDownloaded;
                    try { nextDownloaded = checked(downloaded + read); }
                    catch (OverflowException)
                    {
                        throw new DownloadByteLimitExceededException("The model transfer exceeded PaRuX's maximum single-download size.");
                    }
                    if (nextDownloaded > _maximumSingleDownloadBytes
                        || entry.ExactSizeBytes is long expected && nextDownloaded > expected)
                        throw new DownloadByteLimitExceededException("The model transfer exceeded its verified size limit.");
                    if (entry.DeclaredSizeBytes is long declared && nextDownloaded > declared)
                        throw new DownloadByteLimitExceededException("The model transfer exceeded the repository's declared size.");
                    // Every transfer is paced by the one shared schedule before its bytes are hashed and written.
                    // Paced in slices: charging one large read at once would let its whole duration run past the shared limit.
                    for (int slice = 0; slice < read; slice += BandwidthSliceBytes)
                        await _bandwidth.WaitForAsync(Math.Min(BandwidthSliceBytes, read - slice), ct);
                    contentHash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded = nextDownloaded;
                    if (downloaded >= nextBudgetCheck)
                    {
                        // Other jobs and programs may spend the shared budget while this file streams; re-check it.
                        nextBudgetCheck = downloaded + TransferPolicy.BudgetCheckIntervalBytes;
                        long stillToWrite = entry.DeclaredSizeBytes is long declaredNow
                            ? Math.Max(0, declaredNow - downloaded)
                            : Math.Max(0, TransferPolicy.UnknownSizeReserveBytes - downloaded);
                        if (!(await ReadBudgetAsync(stillToWrite)).WithinBudget)
                            throw new ModelDownloadFailure(ModelDownloadFailureClass.Disk,
                                "The managed AI storage budget would be exceeded while this model downloads.",
                                "Free managed AI storage or choose a smaller model, then press Retry. The partial file is kept.");
                    }
                    if (downloaded >= nextFreeSpaceCheck)
                    {
                        // Keep a reserve free while streaming; the drive can fill up under other programs.
                        nextFreeSpaceCheck = downloaded + TransferPolicy.FreeSpaceCheckIntervalBytes;
                        string? nearlyFull = FreeSpaceShortfall(0, TransferPolicy.FreeSpaceReserveBytes, allowUnknown: true);
                        if (nearlyFull != null)
                            throw new ModelDownloadFailure(ModelDownloadFailureClass.Disk,
                                "The model drive is nearly full. " + nearlyFull,
                                "Free space on the model drive, then press Retry. The partial file is kept.");
                    }
                    lock (entry.Gate)
                    {
                        entry.Status.BytesDownloaded = downloaded;
                        entry.Status.UpdatedUtc = DateTime.UtcNow;
                        entry.Speed.Record(downloaded, entry.Status.UpdatedUtc);
                    }
                }
            }
            if (downloaded == 0)
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent, "The repository returned an empty model file.",
                    "Retry with a source that serves the entire file. No empty model was published.");
            if (entry.DeclaredSizeBytes is long declaredTotal && downloaded != declaredTotal)
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                    "The transfer ended before its declared size was received.",
                    "Choose another source, then press Retry. The partial file is kept for inspection.");
            if (entry.ExactSizeBytes is long exactTotal && downloaded != exactTotal)
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                    "The transfer ended before the pinned file size was received.",
                    "Choose another source, then press Retry. The partial file is kept for inspection.");
            string computedSha256 = Convert.ToHexString(contentHash.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrEmpty(entry.Status.Sha256)
                && !string.Equals(computedSha256, entry.Status.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                lock (entry.Gate)
                {
                    entry.Status.VerificationStatus = "failed";
                    entry.Status.LocalPath = null;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
                TryDeletePartialArtifacts(partialPath);
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                    "SHA-256 verification failed for " + request.FileName + "; the downloaded bytes were discarded and were not added to the Managed Model Library.",
                    "The source served different bytes than its published digest. Choose another source, then press Retry.");
            }
            return computedSha256;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static bool HasModelContentRange(HttpResponseMessage response) =>
        response.Headers.NonValidated.Contains("Content-Range")
        || response.Content.Headers.NonValidated.Contains("Content-Range");

    internal static bool IsWholeModelResponse(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.OK && !HasModelContentRange(response);

    internal static bool TryReadCompleteModelTail(HttpResponseMessage response, long alreadyDownloaded,
        EntityTagHeaderValue? savedValidator, out long total)
    {
        total = 0;
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent || alreadyDownloaded <= 0
            || response.Headers.NonValidated.Contains("Content-Range")
            || !headers.NonValidated.TryGetValues("Content-Range", out var ranges) || ranges.Count != 1
            || !ContentRangeHeaderValue.TryParse(ranges.Single(), out var parsed)
            || parsed is not { From: long first, To: long last, Length: long length } range
            || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || first != alreadyDownloaded || length <= first || last != length - 1
            || (headers.ContentLength is long offered && offered != length - first))
            return false;
        // An omitted response validator is permitted by existing resume clients.
        // A present validator may not turn a conflicting or malformed field into "absent".
        if (savedValidator is not null && response.Headers.NonValidated.TryGetValues("ETag", out var tags)
            && (tags.Count != 1 || !EntityTagHeaderValue.TryParse(tags.Single(), out var reported)
                || !savedValidator.Equals(reported)))
            return false;
        total = length;
        return true;
    }

    /// <summary>Opens the transfer response. Only the connect phase is bounded: the timer covers response
    /// headers and is released before the body is read. Redirects are followed by hand so each hop is checked
    /// against the hub allow-list before any connection is made to it.</summary>
    private async Task<HttpResponseMessage> SendTransferRequestAsync(string url, long rangeFrom, string? hubToken, CancellationToken ct, bool loraLane = false,
        EntityTagHeaderValue? ifRangeValidator = null, Func<bool>? pairedPermit = null,
        RuntimeDependencyInternetAdmission? planInternet = null, bool guidedAnonymousText = false)
    {
        // In the LoRA lane the Hugging Face token is never used; the optional CivitAI token goes to the exact source host only.
        string? loraToken = loraLane ? ResolveLoraToken() : null;
        if (loraLane || guidedAnonymousText) hubToken = null;
        Uri current = new(url, UriKind.Absolute);
        for (int hop = 0; ; hop++)
        {
            HttpResponseMessage response;
            using (CancellationTokenSource connectBound = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectBound.CancelAfter(TransferPolicy.ConnectTimeout);
                using var message = new HttpRequestMessage(HttpMethod.Get, current);
                if (rangeFrom > 0)
                {
                    message.Headers.Range = new RangeHeaderValue(rangeFrom, null);
                    if (ifRangeValidator is not null) message.Headers.IfRange = new RangeConditionHeaderValue(ifRangeValidator);
                }
                AttachHubAuthorization(message, hubToken);
                if (loraToken is not null && ModelDownloadHostPolicy.IsLoraTokenHost(current.Host))
                    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", loraToken);
                try
                {
                    CheckPairedPermit(pairedPermit);
                    response = await StartPlanOperation(planInternet,
                        () => (guidedAnonymousText ? RequireAnonymousGuidedTransport() : _http)
                            .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, connectBound.Token), ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && planInternet?.IsCurrent != false)
                {
                    throw new ModelDownloadFailure(ModelDownloadFailureClass.Transient,
                        "Connecting to Hugging Face timed out after " + FormatDuration(TransferPolicy.ConnectTimeout) + ".",
                        "PaRuX retries automatically; check the network connection.");
                }
            }

            if (!IsRedirect(response.StatusCode)) return response;

            Uri? location = response.Headers.Location is Uri target
                ? (target.IsAbsoluteUri ? target : new Uri(current, target))
                : null;
            response.Dispose();
            if (location is null || hop >= MaxRedirects)
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                    "Hugging Face sent a redirect that PaRuX cannot follow.",
                    "Choose another source, or press Retry later.");
            if (loraLane ? !ModelDownloadHostPolicy.IsAllowedLoraTransferHost(location) : !ModelDownloadHostPolicy.IsAllowedTransferHost(location))
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent,
                    "The download was redirected to a host outside the Hugging Face allow-list and was refused.",
                    "PaRuX does not trust that host for model files. Choose another source.");
            current = location;
        }
    }

    private static void CheckPairedPermit(Func<bool>? permit)
    {
        if (permit is not null && !permit())
            throw new InvalidOperationException("The verified paired model grant expired or was revoked before transfer.");
    }

    /// <summary>Reads one chunk. The stall timer restarts on every read; a longer silence is a transient stall.</summary>
    private async Task<int> ReadWithStallGuardAsync(Stream source, byte[] buffer, CancellationToken ct)
    {
        using CancellationTokenSource stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(TransferPolicy.StallTimeout);
        try
        {
            try
            {
                return await source.ReadAsync(buffer, stall.Token);
            }
            catch (IOException exception) when (!IsDiskFull(exception))
            {
                // The response stream failed mid-body. A dropped connection is a network condition: keep the partial and retry.
                throw new ModelDownloadFailure(ModelDownloadFailureClass.Transient,
                    "The connection was lost during the transfer: " + exception.Message,
                    "PaRuX keeps the partial file and retries automatically.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ModelDownloadFailure(ModelDownloadFailureClass.Transient,
                "The transfer stalled: no data arrived for " + FormatDuration(TransferPolicy.StallTimeout) + ".",
                "PaRuX keeps the partial file and retries automatically.");
        }
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        (int)status is 301 or 302 or 303 or 307 or 308;

    private static ModelDownloadFailure StatusFailure(HttpResponseMessage response, bool tokenSent, bool civitAi = false)
    {
        TimeSpan? retryAfter = null;
        var header = response.Headers.RetryAfter;
        if (header?.Delta is TimeSpan delta) retryAfter = delta;
        else if (header?.Date is DateTimeOffset date) retryAfter = date - DateTimeOffset.UtcNow;
        return ModelDownloadFailure.FromHttpStatus(response.StatusCode, tokenSent, retryAfter, civitAi);
    }

    /// <summary>Win32 ERROR_DISK_FULL (112) and ERROR_HANDLE_DISK_FULL (39), or POSIX ENOSPC (28).</summary>
    private static bool IsDiskFull(IOException exception) =>
        (exception.HResult & 0xFFFF) is 112 or 39 or 28;

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalSeconds >= 1 ? ((long)duration.TotalSeconds).ToString() + " s" : ((long)duration.TotalMilliseconds).ToString() + " ms";

    /// <summary>
    /// Answers a manual request from the file already in the managed folder. It qualifies only when the provenance record
    /// is a verified download of the same pinned source, the bytes still have the size and last-write time recorded then,
    /// and any digest the hub reports now is the digest that was verified. The stored digest is trusted without
    /// re-hashing the file, which is the cheap check the record exists for. Anything weaker returns null, and the normal
    /// transfer path decides. Nothing is claimed as verified beyond that stored digest.
    /// </summary>
    private ModelDownloadStatus? TryAnswerFromVerifiedFile(ModelDownloadRequest request, string? hubSha256, long declaredSize,
        OrdinaryGamingResume? gamingResume, CancellationToken ct)
    {
        if (request.Revision is null || !ModelDownloadProvenanceManifestStore.IsSafeFileName(request.FileName)) return null;
        // A job that is still queued, running or paused for this file owns the outcome; the normal path keeps its ordering.
        if (_jobs.Values.Any(job => job.Status.FileName == request.FileName
            && job.Status.Status is "queued" or "downloading" or "retrying" or "paused")) return null;

        ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(ModelsDirectory, request.FileName);
        (string? repoFilePath, string? pinnedSourceUrl) = ModelDownloadProvenanceManifestStore.SourceIdentityFromValidatedUrl(
            request.RepoId, request.Revision, request.DownloadUrl);
        if (provenance is null || repoFilePath is null || pinnedSourceUrl is null
            || provenance.RepoFilePath is null || provenance.PinnedSourceUrl is null
            || provenance.SizeBytes <= 0 || provenance.IntegrityStatus != "verified"
            || provenance.ExpectedSha256 is null || provenance.ComputedSha256 is null
            || !string.Equals(provenance.ExpectedSha256, provenance.ComputedSha256, StringComparison.OrdinalIgnoreCase)
            || provenance.RepoId != request.RepoId || provenance.Revision != request.Revision
            || provenance.RepoFilePath != repoFilePath || provenance.PinnedSourceUrl != pinnedSourceUrl
            || (hubSha256 is not null && !string.Equals(hubSha256, provenance.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            || (declaredSize > 0 && declaredSize != provenance.SizeBytes))
            return null;

        string path = Path.Combine(ModelsDirectory, request.FileName);
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || info.Length != provenance.SizeBytes || info.LastWriteTimeUtc != provenance.FileLastWriteUtc)
            return null;

        DateTime now = DateTime.UtcNow;
        var status = new ModelDownloadStatus
        {
            Id = Guid.NewGuid().ToString("N"),
            FileName = request.FileName,
            Revision = request.Revision,
            Status = "completed",
            BytesDownloaded = info.Length,
            TotalBytes = info.Length,
            LocalPath = path,
            Sha256 = provenance.ComputedSha256,
            VerificationStatus = "verified",
            CreatedUtc = now,
            UpdatedUtc = now
        };
        var entry = new Entry(status, request, triggerCompletionHandler: false, candidateKey: null, exactSizeBytes: null,
            allowUnclassifiedSafetensors: false);
        if (gamingResume is not null)
            UseOrdinaryGamingResume(gamingResume, ct, () => _jobs[status.Id] = entry);
        else _jobs[status.Id] = entry;
        return Snapshot(entry);
    }

    /// <summary>
    /// Bytes a new transfer reserves in the managed budget. A size no source declared reserves the policy's
    /// safe default instead of zero, so an unknown-size start cannot push the quota over while bytes arrive.
    /// </summary>
    internal static long AdmissionBytes(long declaredSizeBytes, long alreadyOnDiskBytes, ModelDownloadTransferPolicy policy) =>
        declaredSizeBytes > 0
            ? Math.Max(0, declaredSizeBytes - alreadyOnDiskBytes)
            : Math.Max(0, policy.UnknownSizeReserveBytes - alreadyOnDiskBytes);

    /// <summary>Bytes that queued, running or retrying transfers other than <paramref name="exclude"/> still have to write.</summary>
    private long PromisedBytesToOtherJobs(Entry? exclude)
    {
        long promised = 0;
        foreach (Entry other in _jobs.Values)
        {
            if (ReferenceEquals(other, exclude)) continue;
            lock (other.Gate)
            {
                if (other.Status.Status is "queued" or "downloading" or "retrying"
                    && other.Status.TotalBytes > other.Status.BytesDownloaded)
                    promised += other.Status.TotalBytes - other.Status.BytesDownloaded;
            }
        }
        return promised;
    }

    /// <summary>
    /// The free-space rule for the model drive: bytes still needed plus a reserve must fit in the free bytes.
    /// Returns a message naming the needed and free sizes, or null when it fits. Unknown space is a
    /// refusal at admission/resume; an in-flight sample can opt to tolerate one unavailable reading.
    /// </summary>
    private string? FreeSpaceShortfall(long bytesNeeded, long reserveBytes, bool allowUnknown = false)
    {
        long? free;
        try { free = _destinationSpaceProvider.GetAvailableBytes(ModelsDirectory); }
        catch { free = null; }
        long needed = bytesNeeded + reserveBytes;
        if (free is not long available)
            return allowUnknown ? null : FreeSpaceUnknownMessage;
        if (available >= needed) return null;
        return "Not enough free space on the model drive: this download needs " + AiStorageBudget.FormatBytes(needed)
            + " (including a " + AiStorageBudget.FormatBytes(reserveBytes) + " reserve) but "
            + AiStorageBudget.FormatBytes(available) + " is free.";
    }

    private static void MarkTerminal(Entry entry, string status, string? failureClass, string? error, string? remediation, int? httpStatus)
    {
        lock (entry.Gate)
        {
            entry.Status.Status = status;
            entry.Status.FailureClass = failureClass;
            entry.Status.Error = error;
            entry.Status.Remediation = remediation;
            entry.Status.HttpStatusCode = httpStatus;
            entry.Status.NextRetryUtc = null;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Paused keeps the partial and its identity sidecar. It is not a failure and never retries by itself.</summary>
    private static void MarkPaused(Entry entry, string? error, bool pausedForGaming)
    {
        lock (entry.Gate)
        {
            entry.Status.Status = "paused";
            entry.Status.Error = error;
            entry.Status.FailureClass = null;
            entry.Status.Remediation = null;
            entry.Status.HttpStatusCode = null;
            entry.Status.NextRetryUtc = null;
            entry.PausedForGaming = pausedForGaming;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    private async Task PublishCompletedDownloadAsync(Entry entry, ModelDownloadRequest request, string finalPath,
        string partialPath, string computedSha256, CancellationToken ct)
    {
        string verificationStatus = string.IsNullOrEmpty(entry.Status.Sha256) ? "unavailable" : "verified";

        // Forget stale evidence before replacing bytes under the same file name. If the process stops
        // between model promotion and the new manifest write, the file remains present but its
        // provenance is conservatively unknown rather than mislabeled.
        if (entry.DeferGuidedMediaPlacement || entry.CreateOnlyPublication)
        {
            // Guided transfers do not overwrite any file that appeared during transfer.
            if (entry.CreateOnlyPublication) EnsureGuidedLibraryIsNotLinked();
            if (entry.PairedContinue is not null)
            {
                ct.ThrowIfCancellationRequested();
                if (PairedAuthorityRevoked(entry))
                    throw new InvalidOperationException("The paired model download authorization ended before publication.");
                ct.ThrowIfCancellationRequested();
            }
            StartPlanOperation(entry.PlanInternet, () =>
            {
                File.Move(partialPath, finalPath, overwrite: false);
                return true;
            }, ct);
            ModelDownloadProvenanceManifestStore.Remove(ModelsDirectory, request.FileName);
        }
        else
        {
            ModelDownloadProvenanceManifestStore.Remove(ModelsDirectory, request.FileName);
            // One replace-move on the same volume: the managed file name is never absent between the old and new bytes.
            File.Move(partialPath, finalPath, overwrite: true);
        }
        TryDeletePartialArtifacts(partialPath);

        // Publish the completion callback before exposing the terminal status.  Consumers
        // (notably the automatic GGUF benchmark scheduler) are then guaranteed to have
        // observed the artifact by the time a caller sees Status="completed"; this also
        // removes a real polling race between Get() and the callback dispatch.
        if (!string.IsNullOrWhiteSpace(request.RepoId))
        {
            Directory.CreateDirectory(ModelsDirectory);
            lock (RepoMetadataLock)
            {
                Dictionary<string, string> repoIds = new(LoadRepoIds()) { [Path.GetFileName(finalPath)] = request.RepoId };
                string temporaryRepoIdsPath = RepoIdsPath + ".tmp";
                File.WriteAllText(temporaryRepoIdsPath, JsonSerializer.Serialize(repoIds));
                File.Move(temporaryRepoIdsPath, RepoIdsPath, overwrite: true);
            }
        }
        bool partOfMultiPartSet = GgufFileNaming.TryParseSplitPart(finalPath, out GgufFileNaming.SplitPart landedPart)
            && landedPart.Total > 1;
        if (entry.TriggerCompletionHandler && !partOfMultiPartSet
            && finalPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            _completionHandler?.OnGgufDownloaded(finalPath, Path.GetFileNameWithoutExtension(finalPath));

        var finalInfo = new FileInfo(finalPath);
        long finalLength = finalInfo.Length;
        DateTime finalWriteUtc = finalInfo.LastWriteTimeUtc;
        string publishedPath = finalPath;
        MediaDependencyError? placementRefusal = null;
        MediaDependencyError DestinationUnverified() => new()
        {
            Reason = "checkpoint_destination_identity_unverified",
            Role = "checkpoint",
            ExpectedFileName = request.FileName,
            Message = "The download is complete, but an installed file with the same name was not verified as the same checkpoint. Neither file was replaced.",
            NextAction = "Resolve the duplicate in the model library before using this checkpoint."
        };
        if (!entry.DeferGuidedMediaPlacement && !string.IsNullOrWhiteSpace(request.MediaCheckpointType))
        {
            // A media checkpoint belongs in ComfyUI's model folder, whichever UI started the download. Place it now, so it is listed as
            // installed and tuning sees the real file. When ComfyUI is missing or the destination is taken, it stays here and the
            // migration/"Install" step reports why; nothing is replaced or deleted.
            try
            {
                MediaPlacementResult placed = MediaCheckpointPlacement.PlaceMainModel(finalPath, forceMediaPlacement: true,
                    beforePublishForTests: BeforeMediaPlacementPublishForTests);
                if (placed.Outcome == MediaPlacementOutcome.AlreadyInPlace)
                {
                    // Equal size is not identity. With the verified new file still staged, do not
                    // attribute the download or enqueue tuning against another file under this name.
                    bool sameBytes;
                    try
                    {
                        sameBytes = await MediaCheckpointPlacement.IsVerifiedFilePresentAsync(placed.Path,
                            finalLength, computedSha256, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                    {
                        sameBytes = false;
                    }
                    if (sameBytes) publishedPath = placed.Path;
                    else placementRefusal = DestinationUnverified();
                }
                else if (placed.Installed && File.Exists(placed.Path)) publishedPath = placed.Path;
                else if (placed.Outcome == MediaPlacementOutcome.RecoveryRequired)
                    throw new ModelDownloadFailure(ModelDownloadFailureClass.Permanent, placed.Message,
                        "Recover the staged file before retrying. No provenance was recorded for a different file.");
                else if (placed.Outcome == MediaPlacementOutcome.Failed)
                {
                    if (File.Exists(finalPath) && File.Exists(LocalAiPaths.MainModelPath(request.FileName)))
                        placementRefusal = DestinationUnverified();
                    System.Diagnostics.Trace.TraceWarning("Media checkpoint placement: " + placed.Message);
                }
            }
            catch (ModelDownloadFailure) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.TraceWarning("Media checkpoint placement failed: " + ex.Message); }
            // A conflicting destination must not be benchmarked as the newly verified model.
            if (placementRefusal is null) NotifyVerifiedMediaCheckpointInstalled(publishedPath);
        }

        ModelDownloadLicenseEvidence capturedLicense = request.LicenseEvidence ?? new ModelDownloadLicenseEvidence();
        var sourceIdentity = ModelDownloadProvenanceManifestStore.SourceIdentityFromValidatedUrl(
            request.RepoId, request.Revision, request.DownloadUrl);
        var provenance = new ModelDownloadProvenance
        {
            RepoId = request.RepoId,
            Revision = request.Revision,
            ModelCardUrl = BuildPinnedModelCardUrl(request.RepoId, request.Revision),
            RepoFilePath = sourceIdentity.RepoFilePath,
            PinnedSourceUrl = sourceIdentity.PinnedSourceUrl,
            LicenseMetadataStatus = capturedLicense.MetadataStatus,
            PublisherDeclaredLicense = capturedLicense.PublisherDeclaredLicense,
            MetadataObservedUtc = capturedLicense.MetadataObservedUtc,
            ReviewRequired = capturedLicense.ReviewRequired,
            ReviewAcknowledged = capturedLicense.ReviewAcknowledged,
            ReviewAcknowledgedUtc = capturedLicense.ReviewAcknowledgedUtc,
            ExpectedSha256 = entry.Status.Sha256,
            ComputedSha256 = computedSha256,
            IntegrityStatus = verificationStatus,
            SizeBytes = finalLength,
            FileLastWriteUtc = finalWriteUtc,
            CompletedUtc = DateTime.UtcNow
        };
        ModelDownloadProvenanceManifestStore.Upsert(ModelsDirectory, request.FileName, provenance);
        // Individual transfers authenticate their own bytes. Only the final group member may
        // report group completion, and then only while exact read leases pin every plan member.
        // On refusal the new bytes are preserved; the final job never reports completed.
        SplitSetCompletionTracker? completeSet = entry.SplitSet is { } group && group.TryMarkLanded(entry.Status.FileName)
            ? group : null;
        bool recoverableProof = completeSet is { Files.Count: > 1 } && entry.GuidedAnonymousText
            && entry.PlanInternet is not null && request.LicenseEvidence is
                { MetadataStatus: ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense: { } license }
            && ModelLicenseReviewRules.IsConservativePermissiveSpdx(license);
        if (recoverableProof)
        {
            lock (entry.Gate) entry.SplitVerificationPending = true;
        }

        // Failed initial proof keeps landed files, but may be checked again only
        // through explicit same-job Resume. Dispatch never reopens the transfer lane.
        PlannedModelReadSet? finalProof = null;
        try
        {
            if (completeSet is not null)
            {
                if (recoverableProof) BeforeLandedSplitVerificationForTests?.Invoke();
                finalProof = await ReadPlannedModelSetAsync(completeSet.Files, allowMissing: false, ct).ConfigureAwait(false);
                finalProof.RequireCurrentPaths();
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (Exception ex) when (recoverableProof
            && ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            finalProof?.Dispose();
            MarkPaused(entry, SplitVerificationPaused, pausedForGaming: false);
            return;
        }
        catch
        {
            finalProof?.Dispose();
            throw;
        }
        using var heldFinalProof = finalProof;
        if (completeSet is not null)
            _completionHandler?.OnGgufDownloaded(completeSet.FirstPartPath, completeSet.Label);
        lock (entry.Gate)
        {
            entry.SplitVerificationPending = false;
            entry.Status.Status = "completed";
            entry.Status.LocalPath = publishedPath;
            entry.Status.ErrorDetail = placementRefusal;
            entry.Status.VerificationStatus = verificationStatus;
            entry.Status.Error = null;
            entry.Status.FailureClass = null;
            entry.Status.Remediation = null;
            entry.Status.HttpStatusCode = null;
            entry.Status.NextRetryUtc = null;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    private static async Task AppendFileToHashAsync(string path, long expectedLength, IncrementalHash hash, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        if (stream.Length != expectedLength)
            throw new InvalidDataException("The resumable model partial changed while the transfer was starting.");
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            hash.AppendData(buffer, 0, read);
    }

    private static string? BuildPinnedModelCardUrl(string repoId, string? revision)
    {
        string? normalizedRevision = ModelRevisionIdentity.Normalize(revision);
        if (normalizedRevision == null) return null;
        string[] parts = repoId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts.Any(part => !IsSafeRepoPart(part))) return null;
        return "https://huggingface.co/" + Uri.EscapeDataString(parts[0]) + "/" + Uri.EscapeDataString(parts[1])
            + "/tree/" + normalizedRevision;
    }

    private static void ValidatePublisherHeadPin(HttpResponseMessage response, long expectedSize, string expectedSha256)
    {
        if (response.StatusCode != HttpStatusCode.OK && !IsRedirect(response.StatusCode)) return;
        // A whole-file HEAD cannot carry range metadata, even if a linked
        // length matches. Check presence so malformed ranges do not count.
        if (response.StatusCode == HttpStatusCode.OK && HasModelContentRange(response))
            throw new InvalidDataException("The repository returned range metadata for the reviewed whole model file.");
        // Linked metadata also describes the artifact on an HF redirect; the redirect's own
        // Content-Length is not a model length. Validate every usable digest/linked-length claim.
        if (response.Headers.TryGetValues("X-Linked-ETag", out IEnumerable<string>? digests)
            && digests.Select(value => value.Trim().Trim('"')).Any(value => VerifiedDownload.IsValidSha256(value)
                && !string.Equals(value, expectedSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The repository digest does not match the reviewed publisher pin.");
        if (response.Headers.TryGetValues("X-Linked-Size", out IEnumerable<string>? sizes)
            && sizes.Any(value => long.TryParse(value, out long size) && size > 0 && size != expectedSize))
            throw new InvalidDataException("The repository size does not match the reviewed publisher pin.");
        if (response.StatusCode == HttpStatusCode.OK
            && response.Content.Headers.ContentLength is > 0 and var contentLength && contentLength != expectedSize)
            throw new InvalidDataException("The repository size does not match the reviewed publisher pin.");
    }

    private static string? ExtractSha256FromHeaders(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Linked-ETag", out IEnumerable<string>? values)) return null;
        string? raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim().Trim('"');
        return trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit) ? trimmed.ToLowerInvariant() : null;
    }

    private static long? ExtractLinkedSize(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Linked-Size", out IEnumerable<string>? values)) return null;
        string? raw = values.FirstOrDefault();
        return long.TryParse(raw, out long size) && size > 0 ? size : null;
    }

    private ModelDownloadStatus Snapshot(Entry entry)
    {
        lock (entry.Gate)
        {
            ModelDownloadStatus s = entry.Status;
            // Speed is reported only while bytes are actually flowing; the ETA is derived from the same value.
            double? speed = s.Status == "downloading" ? entry.Speed.SpeedBytesPerSecond(DateTime.UtcNow) : null;
            return new ModelDownloadStatus
            {
                Id = s.Id, Status = s.Status, FileName = s.FileName,
                VerificationOnly = entry.SplitVerificationPending || s.Status == ModelDownloadStatus.VerifiedExisting,
                SplitVerificationAttempt = entry.SplitVerificationPending ? entry.SplitVerificationAttempt : null,
                SplitVerificationChecking = entry.SplitVerificationPending && entry.SplitVerificationChecking
                    && s.Status is ("queued" or "downloading" or "retrying"),
                Revision = s.Revision,
                BytesDownloaded = s.BytesDownloaded, TotalBytes = s.TotalBytes,
                Error = s.Error, ErrorDetail = s.ErrorDetail, LocalPath = s.LocalPath,
                CreatedUtc = s.CreatedUtc, UpdatedUtc = s.UpdatedUtc,
                Sha256 = s.Sha256, VerificationStatus = s.VerificationStatus,
                FailureClass = s.FailureClass, Remediation = s.Remediation, HttpStatusCode = s.HttpStatusCode,
                Attempt = s.Attempt, MaxAttempts = s.MaxAttempts, NextRetryUtc = s.NextRetryUtc,
                SpeedBytesPerSecond = speed,
                EtaSeconds = ModelDownloadSpeedMeter.EstimateSeconds(Math.Max(0, s.TotalBytes - s.BytesDownloaded), speed),
                // Auth is worth retrying only once a token is saved; disk after freeing space; transient on its own.
                RequiresGgufPlanReview = RequiresPlanReview(entry),
                RetryRecommended = !RequiresPlanReview(entry) && s.Status == "failed"
                    && ((s.FailureClass is ModelDownloadFailureClass.Transient or ModelDownloadFailureClass.Disk)
                        || (s.FailureClass == ModelDownloadFailureClass.Auth && _hubTokenConfigured))
            };
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class HfModel
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("sha")] public string? Sha { get; set; }
        [JsonPropertyName("downloads")] public int Downloads { get; set; }
        [JsonPropertyName("likes")] public int Likes { get; set; }
        [JsonPropertyName("pipeline_tag")] public string? PipelineTag { get; set; }
        [JsonPropertyName("siblings")] public List<HfSibling>? Siblings { get; set; }
        [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
    }

    private sealed class HfSibling
    {
        [JsonPropertyName("rfilename")] public string RFilename { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("lfs")] public HfLfs? Lfs { get; set; }
    }

    private sealed class HfLfs
    {
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        /// <summary>Legacy LFS object id, also a SHA-256 digest when supplied.</summary>
        [JsonPropertyName("oid")] public string? Oid { get; set; }
    }

    private sealed class HfModelDetail
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("sha")] public string? Sha { get; set; }
        [JsonPropertyName("downloads")] public int Downloads { get; set; }
        [JsonPropertyName("likes")] public int Likes { get; set; }
        [JsonPropertyName("pipeline_tag")] public string? PipelineTag { get; set; }
        [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
        [JsonPropertyName("cardData")] public HfCardDataForModel? CardData { get; set; }
        [JsonPropertyName("siblings")] public List<HfSibling>? Siblings { get; set; }
    }

    private sealed class HfCardDataForModel
    {
        [JsonPropertyName("license")] public JsonElement License { get; set; }
        [JsonPropertyName("license_name")] public JsonElement LicenseName { get; set; }
        [JsonPropertyName("license_link")] public JsonElement LicenseLink { get; set; }
    }
}

internal static class StorageQuotaBridge
{
    public static string? TryLocateExternalModelsDir()
    {
        try
        {
            string candidate = LocalAiPaths.ModelsPath;
            return Directory.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? TryLocateDiffusionModelsDir()
    {
        try
        {
            string candidate = LocalAiPaths.DiffusionModelsPath;
            return Directory.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }
}
