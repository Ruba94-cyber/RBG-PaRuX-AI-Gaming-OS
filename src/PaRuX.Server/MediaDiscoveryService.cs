using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Finds media checkpoints on Hugging Face that PaRuX can actually run, the way chat-model discovery finds GGUF candidates.
/// A repository is kept only when it is public, not gated, has a declared redistributable licence, and at least one of its listed
/// .safetensors files has a header that matches a SUPPORTED family of the companion registry (only the header is read, with HTTP
/// Range requests). Results are publisher-declared metadata persisted in a versioned catalogue; the live search downloads no model files.
/// Offline or rate-limited runs keep serving the last catalogue.
/// </summary>
internal sealed class MediaDiscoveryService
{
    internal sealed record LiveSearchResult(string Status, string Message, IReadOnlyList<MediaDiscoveredCandidate> Candidates);
    internal static readonly TimeSpan SuccessCooldown = TimeSpan.FromHours(6);
    internal static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan ManualMinimumInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LiveSearchBudget = TimeSpan.FromSeconds(25);
    internal static readonly TimeSpan LiveResultReuse = TimeSpan.FromMinutes(5);
    // Feed HTTP is bounded to four minutes; allow a little headroom for local work,
    // but do not stamp a result across a large wall-clock change.
    private static readonly TimeSpan MaximumPublicationClockSpan = TimeSpan.FromMinutes(5);
    internal const int MaxLiveInspections = 12;
    internal const int LiveInspectionParallelism = 4;
    internal const int MaxLiveQueryVariants = 4;
    internal static readonly TimeSpan CandidateRetention = TimeSpan.FromDays(30);
    internal static readonly TimeSpan InspectionReuse = TimeSpan.FromDays(7);
    internal const int MaxRepositoryInspections = 40;
    private const string UnavailableModelCard = "model_card_unavailable";
    /// <summary>Baseline repository inspections reserved for each capability before the shared popularity fill.</summary>
    internal const int CapabilityInspectionSlots = 10;

    private const string RecentlyUpdatedSort = "lastModified";
    private static readonly TimeSpan RecentPublisherUpdateAge = TimeSpan.FromDays(30);
    private static readonly string[] VisualPipelines =
        ["text-to-image", "image-to-image", "text-to-video", "image-to-video"];

    internal static readonly MediaSearchQuery[] Queries = BuildQueries();

    private static MediaSearchQuery[] BuildQueries()
    {
        var q = new List<MediaSearchQuery>();
        foreach (string tag in VisualPipelines)
        {
            q.Add(new MediaSearchQuery(tag, "downloads", new[] { "safetensors" }, 2));
            q.Add(new MediaSearchQuery(tag, "trendingScore", new[] { "safetensors" }, 1));
            q.Add(new MediaSearchQuery(tag, "downloads", new[] { "comfyui", "safetensors" }, 1));
            q.Add(new MediaSearchQuery(tag, RecentlyUpdatedSort, new[] { "safetensors" }, 1));
        }
        // A workflow-compatible source verification, not a generic music search.
        q.Add(new MediaSearchQuery("text-to-audio", "downloads", Array.Empty<string>(), 1,
            Search: "ACE-Step-1.5"));
        q.Add(new MediaSearchQuery(CutoutDiscoveryOffer.Pipeline, "downloads", Array.Empty<string>(), 1,
            Search: "BiRefNet_lite-ONNX"));
        return q.ToArray();
    }

    private readonly IMediaDiscoveryProvider _provider;
    private readonly MediaDiscoveryStore _store;
    private readonly MediaCompanionRegistry _registry;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<bool>? _isGamingActive;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;
    private readonly InternetSettingsService? _internetSettings;
    private readonly TimeSpan _liveSearchBudget;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (DateTime At, CancellationToken InternetPeriod, LiveSearchResult Result)> _liveCache = new(StringComparer.Ordinal);

    internal MediaDiscoveryService(IMediaDiscoveryProvider provider, MediaDiscoveryStore store, MediaCompanionRegistry registry,
        Func<DateTime>? utcNow = null, Func<bool>? isGamingActive = null, Func<TimeSpan, CancellationToken, Task>? pause = null,
        InternetSettingsService? internetSettings = null, TimeSpan? liveSearchBudget = null)
    {
        _provider = provider; _store = store; _registry = registry;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _isGamingActive = isGamingActive;
        _pause = pause ?? ((d, ct) => Task.Delay(d, ct));
        _internetSettings = internetSettings;
        _liveSearchBudget = liveSearchBudget ?? LiveSearchBudget;
    }

    internal MediaDiscoveryCatalog GetCatalog() => _store.Load();

    /// <summary>
    /// Live keyword search against Hugging Face for diffusion/image/video checkpoints (.safetensors and .gguf),
    /// bypassing the 40-repository feed cap and 6-hour cooldown.
    /// </summary>
    internal async Task<IReadOnlyList<MediaDiscoveredCandidate>> SearchLiveAsync(string query, CancellationToken ct)
    {
        return (await SearchLiveDetailedAsync(query, ct).ConfigureAwait(false)).Candidates;
    }

    internal async Task<LiveSearchResult> SearchLiveDetailedAsync(string query, CancellationToken ct)
    {
        InternetSettingsService? internet = _internetSettings;
        if (string.IsNullOrWhiteSpace(query)) return new("empty", "Enter a search query.", Array.Empty<MediaDiscoveredCandidate>());
        if (internet is null) return new("internet_disabled", "Internet access is disabled.", []);
        CancellationToken internetSwitchOffToken = internet.SwitchOffToken;
        if (internetSwitchOffToken.IsCancellationRequested)
            return new("internet_disabled", "Internet access is disabled.", []);

        // Compare token identity as well as cancellation: the switch replaces the
        // token when re-enabled, and notifies old callbacks outside its lock.
        bool OriginalInternetPeriodIsCurrent() =>
            !internetSwitchOffToken.IsCancellationRequested && internet.SwitchOffToken == internetSwitchOffToken;
        static LiveSearchResult InternetOff() =>
            new("cancelled_internet_off", "Search cancelled when Internet access was switched off.", []);
        // Keep the first observed local pause for this attempt; a quick resume must not
        // turn a search with withheld requests into a complete, cacheable response.
        LiveSearchResult? observedBlock = null;
        LiveSearchResult? CurrentBlock()
        {
            if (!OriginalInternetPeriodIsCurrent()) return InternetOff();
            if (Volatile.Read(ref observedBlock) is { } prior) return prior;
            LiveSearchResult? blocked = ModelNetworkPolicy.IsOffline() ? new("offline", "Offline mode is active.", [])
                : _isGamingActive?.Invoke() == true ? new("skipped_gaming", "Media discovery is paused during Gaming mode.", [])
                : null;
            return blocked is null ? Volatile.Read(ref observedBlock)
                : Interlocked.CompareExchange(ref observedBlock, blocked, null) ?? blocked;
        }
        if (CurrentBlock() is { } initialBlock) return initialBlock;

        string cacheKey = query.Trim().ToLowerInvariant();
        DateTime now = _utcNow();
        ct.ThrowIfCancellationRequested();
        if (!IsAdmissibleUtc(now)) return UnverifiedSearchClock();
        bool observedClockChange = false;
        LiveSearchResult? PublicationBlock()
        {
            if (CurrentBlock() is { } blocked) return blocked;
            if (!observedClockChange) observedClockChange = !CanPublishAt(now, _utcNow());
            return observedClockChange ? UnverifiedSearchClock() : null;
        }
        lock (_liveCache)
        {
            if (PublicationBlock() is { } cacheBlock) return cacheBlock;
            // Both lanes ask for the same query back to back: reuse a COMPLETE answer only in
            // this Internet permission period. A toggle or rollback retires the old observation.
            if (_liveCache.TryGetValue(cacheKey, out var cached))
            {
                if (cached.InternetPeriod == internetSwitchOffToken && now >= cached.At && now - cached.At < LiveResultReuse)
                    return cached.Result;
                _liveCache.Remove(cacheKey);
            }
        }

        using var permission = CancellationTokenSource.CreateLinkedTokenSource(ct, internetSwitchOffToken);
        using var budget = new CancellationTokenSource(_liveSearchBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(permission.Token, budget.Token);
        bool BudgetExpired() => budget.IsCancellationRequested && !ct.IsCancellationRequested && OriginalInternetPeriodIsCurrent();

        // Phase 1: one search request per query variant (stops as soon as enough repositories are known).
        List<(MediaRepoSummary Repo, string Tag)> eligible;
        int conflicts;
        string? incompleteLookup;
        try { (eligible, conflicts, incompleteLookup) = await CollectLiveRepositoriesAsync(query, linked.Token, () => CurrentBlock() is null).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !OriginalInternetPeriodIsCurrent()) { return InternetOff(); }
        catch (OperationCanceledException) when (BudgetExpired())
        {
            if (CurrentBlock() is { } deadlineBlock) return deadlineBlock;
            return new("search_timeout", "Search incomplete: Hugging Face did not answer within the time limit. This is not a \"no results\" answer; try again.",
                Array.Empty<MediaDiscoveredCandidate>());
        }
        catch (MediaDiscoveryFetchException ex)
        {
            ct.ThrowIfCancellationRequested();
            if (CurrentBlock() is { } lookupErrorBlock) return lookupErrorBlock;
            return new("search_failed", "Search incomplete: Hugging Face could not be queried (" + ex.Code + "). This is not a \"no results\" answer.",
                Array.Empty<MediaDiscoveredCandidate>());
        }

        ct.ThrowIfCancellationRequested();
        if (PublicationBlock() is { } lookupBlock) return lookupBlock;
        if (eligible.Count == 0)
        {
            if (conflicts > 0 || incompleteLookup is not null)
                return new("search_incomplete", IncompleteLookupMessage(conflicts, incompleteLookup),
                    Array.Empty<MediaDiscoveredCandidate>());
            return Remember(cacheKey, now, internetSwitchOffToken, new("empty", "No runnable media checkpoints matched the query.", []),
                PublicationBlock);
        }

        // Phase 2: inspect only the most relevant repositories, a few at a time, all under the same global deadline.
        // The old loop inspected every search hit (up to 50) one after another, so a popular query never finished.
        var toInspect = eligible.Take(MaxLiveInspections).ToList();
        var found = new System.Collections.Concurrent.ConcurrentBag<MediaDiscoveredCandidate>();
        int inspected = 0, failed = 0;
        bool timedOut = false;
        try
        {
            await Parallel.ForEachAsync(toInspect,
                new ParallelOptions { MaxDegreeOfParallelism = LiveInspectionParallelism, CancellationToken = linked.Token },
                async (item, token) =>
                {
                    if (CurrentBlock() is not null) return;
                    try
                    {
                        (List<MediaDiscoveredCandidate> accepted, _) = await InspectAsync(
                            item.Repo, item.Tag, now, token, allowPipelineGenericNames: true,
                            mayContinue: () => CurrentBlock() is null, reportIncompleteListing: true).ConfigureAwait(false);
                        foreach (MediaDiscoveredCandidate c in accepted) found.Add(c);
                    }
                    catch (OperationCanceledException) { throw; }
                    // Any other per-repository failure (bad JSON, I/O, an unexpected HTTP error) costs only that repository:
                    // the results already verified are kept and the answer is reported as incomplete.
                    catch (Exception ex) when (ex is not OutOfMemoryException) { Interlocked.Increment(ref failed); }
                    Interlocked.Increment(ref inspected);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !OriginalInternetPeriodIsCurrent()) { return InternetOff(); }
        catch (OperationCanceledException) when (BudgetExpired()) { timedOut = true; }

        ct.ThrowIfCancellationRequested();
        if (PublicationBlock() is { } inspectionBlock) return inspectionBlock;
        List<MediaDiscoveredCandidate> results = found.OrderByDescending(c => c.Downloads).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
        // The live search can surface GGUF name hints, but the persisted
        // catalogue accepts only header-inspected safetensors (or reviewed
        // dedicated assets). A GGUF hit must not discard the valid siblings.
        MediaDiscoveredCandidate[] persistable = results.Where(c =>
            c.Path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)).ToArray();
        try
        {
            if (persistable.Length > 0)
                await TryPersistLiveResultsAsync(persistable, now, permission.Token, () => PublicationBlock() is null)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !OriginalInternetPeriodIsCurrent())
        {
            return InternetOff();
        }
        ct.ThrowIfCancellationRequested();
        if (PublicationBlock() is { } persistenceBlock) return persistenceBlock;

        int done = Volatile.Read(ref inspected);
        int failures = Volatile.Read(ref failed);
        string scope = done + " of " + toInspect.Count + " repositories checked"
            + (eligible.Count > toInspect.Count ? " (" + eligible.Count + " matched; refine the query to check the others)" : string.Empty);
        if (timedOut)
            return results.Count > 0
                ? new("partial_timeout", "Search incomplete: time limit reached, " + scope + ". The results shown are verified, but others may be missing.", results)
                : new("search_timeout", "Search incomplete: time limit reached, " + scope + ". This is not a \"no results\" answer; try again or refine the query.", results);
        if (failures > 0)
            return results.Count > 0
                ? new("partial", "Search incomplete: " + failures + " repositories could not be read, " + scope + ".", results)
                : new("search_incomplete", "Search incomplete: " + failures + " repositories could not be read, " + scope + ". This is not a \"no results\" answer.", results);
        if (conflicts > 0 || incompleteLookup is not null)
            return new(results.Count > 0 ? "partial" : "search_incomplete",
                IncompleteLookupMessage(conflicts, incompleteLookup) + " " + scope + ".", results);
        if (results.Count == 0 && eligible.Count > toInspect.Count)
            return new("search_incomplete", "Search incomplete: " + scope
                + ". No runnable checkpoints were found in the repositories checked.", results);
        return Remember(cacheKey, now, internetSwitchOffToken, results.Count == 0
            ? new("empty", "No runnable media checkpoints matched the query (" + scope + ").", results)
            : new("ok", scope + ".", results), PublicationBlock);
    }

    private static string IncompleteLookupMessage(int conflicts, string? lookupError)
    {
        var reasons = new List<string>(2);
        if (conflicts > 0)
            reasons.Add("publisher metadata disagreed for " + conflicts +
                (conflicts == 1 ? " repository; it was withheld." : " repositories; they were withheld."));
        if (lookupError is not null)
            reasons.Add("an alternate search term could not be checked (" + lookupError + ").");
        return "Search incomplete: " + string.Join(" ", reasons);
    }

    private static LiveSearchResult UnverifiedSearchClock() =>
        new("search_incomplete", "Search incomplete: the PC clock could not verify when this lookup ran. Recheck the time before trying again.", []);

    private static bool IsAdmissibleUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc && value != default && value <= DateTime.MaxValue - SuccessCooldown;

    private static bool CanPublishAt(DateTime started, DateTime ended) =>
        IsAdmissibleUtc(started) && IsAdmissibleUtc(ended)
        && ended >= started && ended - started <= MaximumPublicationClockSpan;

    private LiveSearchResult Remember(string key, DateTime now, CancellationToken internetPeriod, LiveSearchResult result,
        Func<LiveSearchResult?> currentBlock)
    {
        lock (_liveCache)
        {
            if (currentBlock() is { } blocked) return blocked;
            if (_liveCache.Count >= 16)
                foreach (string stale in _liveCache.OrderBy(kv => kv.Value.At).Take(_liveCache.Count - 15).Select(kv => kv.Key).ToList())
                    _liveCache.Remove(stale);
            _liveCache[key] = (now, internetPeriod, result);
        }
        return result;
    }

    private async Task<(List<(MediaRepoSummary Repo, string Tag)> Eligible, int Conflicts, string? IncompleteLookup)>
        CollectLiveRepositoriesAsync(string query, CancellationToken ct, Func<bool> mayContinue)
    {
        IReadOnlyList<string> queryVariants = ModelDownloadService.BuildSearchQueryVariants(query);
        var byRepo = new Dictionary<string, (MediaRepoSummary Repo, string Tag)>(StringComparer.OrdinalIgnoreCase);
        var conflicting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? incompleteLookup = null;
        foreach (string variant in queryVariants.Take(MaxLiveQueryVariants))
        {
            ct.ThrowIfCancellationRequested();
            if (!mayContinue()) break;
            MediaSearchPage page;
            try
            {
                page = await _provider.SearchAsync(
                    new MediaSearchQuery(string.Empty, "downloads", Array.Empty<string>(), 1, variant), knownETag: null, ct).ConfigureAwait(false);
            }
            // A later spelling variant failing must not throw away what the earlier variants already found.
            catch (MediaDiscoveryFetchException ex) when (byRepo.Count > 0 || conflicting.Count > 0)
            {
                incompleteLookup = ex.Code;
                break;
            }
            foreach (MediaRepoSummary repo in page.Repos)
            {
                if (conflicting.Contains(repo.Id)) continue;
                // Names and tags can assist only when the publisher did not
                // declare a pipeline. An explicit speech, depth or other
                // unsupported task must not be reclassified as visual media.
                string tag = repo.PipelineTag is { } declared && !string.IsNullOrWhiteSpace(declared)
                    ? declared : InferPipelineTagFromRepo(repo) ?? string.Empty;
                if (!byRepo.TryGetValue(repo.Id, out var previous)) byRepo.Add(repo.Id, (repo, tag));
                else if (!SameAdmissionObservation(previous.Repo, previous.Tag, repo, tag))
                {
                    byRepo.Remove(repo.Id);
                    conflicting.Add(repo.Id);
                }
                else if (repo.Downloads > previous.Repo.Downloads) byRepo[repo.Id] = (repo, tag);
            }
            if (byRepo.Count >= 3) break;
        }

        static string Normalize(string s) => System.Text.RegularExpressions.Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9.]+", string.Empty);
        string[] tokens = System.Text.RegularExpressions.Regex.Split(query.ToLowerInvariant(), "[^a-z0-9.]+")
            .Select(Normalize).Where(t => t.Length > 0).Distinct().ToArray();
        string joined = Normalize(query);
        var eligible = new List<(MediaRepoSummary Repo, string Tag, int Score)>();
        foreach (var (repo, tag) in byRepo.Values)
        {
            if (MediaDiscoveryPolicy.RepoRefusal(repo) is not null) continue;
            if (repo.Sha is not { Length: 40 } revision || !ModelRevisionIdentity.IsValid(revision)) continue;
            if (MediaDiscoveryPolicy.CapabilitiesForPipelineTag(tag).Count == 0) continue;
            string id = Normalize(repo.Id);
            int score = (joined.Length > 0 && id.Contains(joined, StringComparison.Ordinal) ? 100 : 0)
                + tokens.Count(t => id.Contains(t, StringComparison.Ordinal));
            eligible.Add((repo, tag, score));
        }
        return (eligible.OrderByDescending(e => e.Score).ThenByDescending(e => e.Repo.Downloads)
            .Select(e => (e.Repo, e.Tag)).ToList(), conflicting.Count, incompleteLookup);
    }

    /// <summary>Saves verified live results into the catalogue when the store is free. A long feed refresh holds the store gate;
    /// the search then returns its results without waiting for it (they are still shown, only not remembered).</summary>
    private async Task TryPersistLiveResultsAsync(IReadOnlyList<MediaDiscoveredCandidate> found, DateTime now,
        CancellationToken ct, Func<bool> mayPersist)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)) return;
        try
        {
            if (!mayPersist()) return;
            MediaDiscoveryCatalog catalog = _store.Load();
            foreach (MediaDiscoveredCandidate c in found)
            {
                bool MatchingLocation(MediaDiscoveredCandidate existing) =>
                    string.Equals(existing.RepoId, c.RepoId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Path, c.Path, StringComparison.OrdinalIgnoreCase);
                MediaDiscoveredCandidate[] matching = catalog.Candidates.Where(MatchingLocation).Take(2).ToArray();
                // Reconfirming an exact feed row through keyword search does not turn it into a
                // search-only row. Keep the original batch evidence and its ranking signals intact.
                if (matching is [var batchRow]
                    && catalog.HasCurrentAccessProof && catalog.LastErrorCode is null
                    && catalog.LastSuccessUtc is { Kind: DateTimeKind.Utc } batch && batch != default
                    && batchRow.LastSeenUtc == batch && SameLiveArtifactAdmission(batchRow, c))
                    continue;

                catalog.Candidates.RemoveAll(MatchingLocation);
                // An independent keyword lookup cannot create a batch witness, even if the
                // clock gave both observations the same timestamp.
                if (c.LastSeenUtc != catalog.LastSuccessUtc)
                    catalog.Candidates.Add(c);
            }
            Prune(catalog, now);
            ct.ThrowIfCancellationRequested();
            if (mayPersist()) _store.Save(catalog);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
        finally { _gate.Release(); }
    }

    private static bool SameLiveArtifactAdmission(MediaDiscoveredCandidate batch, MediaDiscoveredCandidate live) =>
        batch.Key == live.Key && batch.RepoId == live.RepoId && batch.Revision == live.Revision
        && batch.Path == live.Path && batch.FileName == live.FileName
        && batch.Sha256 is not null && batch.Sha256 == live.Sha256 && batch.SizeBytes == live.SizeBytes
        && batch.License == live.License && batch.Lane == live.Lane && batch.LaneEvidence == live.LaneEvidence
        && batch.Capability == live.Capability && batch.RegistryFamilyId == live.RegistryFamilyId
        && batch.Precision == live.Precision && batch.ParametersBillion == live.ParametersBillion
        && batch.Tags.ToHashSet(StringComparer.Ordinal).SetEquals(live.Tags)
        && batch.Strengths.ToHashSet(StringComparer.Ordinal).SetEquals(live.Strengths);

    private static string? InferPipelineTagFromRepo(MediaRepoSummary repo)
    {
        string text = (repo.Id + " " + string.Join(' ', repo.Tags)).ToLowerInvariant();
        if (text.Contains("image-to-image", StringComparison.Ordinal) || text.Contains("image-edit", StringComparison.Ordinal))
            return "image-to-image";
        if (text.Contains("image-to-video", StringComparison.Ordinal) || text.Contains("image-text-to-video", StringComparison.Ordinal))
            return "image-to-video";
        if (text.Contains("text-to-video", StringComparison.Ordinal) || text.Contains("wan2.2", StringComparison.Ordinal) || text.Contains("ltx-video", StringComparison.Ordinal))
            return "text-to-video";
        if (text.Contains("text-to-image", StringComparison.Ordinal) || text.Contains("qwen-image", StringComparison.Ordinal)
            || text.Contains("z-image", StringComparison.Ordinal) || text.Contains("flux", StringComparison.Ordinal)
            || text.Contains("sdxl", StringComparison.Ordinal) || text.Contains("chroma", StringComparison.Ordinal))
            return "text-to-image";
        return null;
    }

    internal Task<MediaDiscoveryRefreshResultDto> RefreshAsync(bool force, CancellationToken ct) =>
        RefreshAsync(force, ct, _internetSettings?.SwitchOffToken ?? CancellationToken.None);

    internal async Task<MediaDiscoveryRefreshResultDto> RefreshAsync(bool force, CancellationToken ct,
        CancellationToken internetSwitchOffToken)
    {
        if (_internetSettings?.GetEnabled() == false)
            return new MediaDiscoveryRefreshResultDto { Outcome = "cancelled_internet_off", ErrorCode = "internet_disabled", Message = "Media discovery requires Internet access to be enabled." };
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, internetSwitchOffToken);
        try { return await RefreshCoreAsync(force, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (internetSwitchOffToken.IsCancellationRequested && !ct.IsCancellationRequested)
        { return new MediaDiscoveryRefreshResultDto { Outcome = "cancelled_internet_off", ErrorCode = "internet_disabled", Message = "Media discovery cancelled when Internet was switched off." }; }
    }

    private async Task<MediaDiscoveryRefreshResultDto> RefreshCoreAsync(bool force, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return new MediaDiscoveryRefreshResultDto { Outcome = "busy", Message = "A media discovery refresh is already running." };
        try
        {
            MediaDiscoveryCatalog catalog = _store.Load();
            if (catalog.AccessProofVersion > MediaDiscoveryCatalog.CurrentAccessProofVersion)
                return Result("failed_cached", catalog, null,
                    "A newer PaRuX version verified this catalogue. This version will not overwrite it.", "newer_access_proof");
            if (_isGamingActive?.Invoke() == true)
                return Result("skipped_gaming", catalog, null, "AI is paused by Gaming mode; media discovery did not run.");
            if (ModelNetworkPolicy.IsOffline())
                return Result("offline_cached", catalog, null, "Offline mode is active; keeping the cached media list.", "offline");
            DateTime now = _utcNow();
            if (!IsAdmissibleUtc(now)) return ClockRefusal(catalog);
            // The wall clock can move backwards. A pending attempt is evidence of a past
            // refresh only when its saved UTC timestamp actually precedes this reading.
            DateTime? observedAttempt = now.Kind == DateTimeKind.Utc
                && catalog.LastAttemptUtc is { Kind: DateTimeKind.Utc } last && last != default && last <= now
                ? last : null;
            if (observedAttempt is { } recent && now - recent < ManualMinimumInterval)
                return Result("cooldown", catalog, null, "Media discovery ran moments ago.");
            bool needsAccessProof = catalog.LastSuccessUtc is not null && catalog.LastErrorCode is null
                && !catalog.HasCurrentAccessProof;
            TimeSpan expectedCooldown = catalog.LastErrorCode is null ? SuccessCooldown : FailureCooldown;
            if (!force && !needsAccessProof && observedAttempt is { } observed
                && catalog.NextRefreshUtc is { Kind: DateTimeKind.Utc } next
                && next > now && next - observed == expectedCooldown)
                return Result("cooldown", catalog, null, "The next automatic media discovery check is later.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            var counters = new Counters();
            string? error = null;
            // Do not carry inspection receipts from an old proof epoch into the new
            // epoch, even for repositories this bounded pass does not visit. Preserve
            // their dated candidates for browsing; an unverified row is not a new offer.
            if (!catalog.HasCurrentAccessProof) catalog.Inspected.Clear();
            try { await RunAsync(catalog, now, counters, timeout.Token).ConfigureAwait(false); }
            catch (MediaDiscoveryFetchException ex) { error = ex.Code; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = "timeout"; }
            catch (HttpRequestException) { error = "offline"; }

            // RunAsync updates candidate and inspection records incrementally. A failed traversal must
            // not change the last successful catalogue or leave the next pass reusing partial evidence.
            if (error is not null) catalog = _store.Load();
            catalog.LastAttemptUtc = now;
            bool incompleteWithoutOffers = error is null && counters.IncompleteCards > 0
                && !catalog.Candidates.Any(c => c.LastSeenUtc == now) && catalog.ReviewedCutout?.LastSeenUtc != now;
            if (incompleteWithoutOffers)
            {
                // No independently admitted current offers: keep the previous batch's
                // date and apply the existing failure retry window, not a new success.
                catalog.LastErrorCode = UnavailableModelCard;
                catalog.NextRefreshUtc = now + FailureCooldown;
            }
            else if (error is null)
            {
                catalog.AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion;
                catalog.LastSuccessUtc = now;
                catalog.LastIncompleteCardBatchUtc = counters.IncompleteCards > 0 ? now : null;
                catalog.LastErrorCode = null;
                catalog.NextRefreshUtc = now + SuccessCooldown;
            }
            else
            {
                catalog.LastErrorCode = error;
                catalog.NextRefreshUtc = now + FailureCooldown;
            }
            if (error is null) Prune(catalog, now);
            ct.ThrowIfCancellationRequested();
            if (!CanPublishAt(now, _utcNow())) return ClockRefusal(_store.Load());
            ct.ThrowIfCancellationRequested();
            _store.Save(catalog);
            if (error is not null)
                return Result(error is "offline" or "timeout" ? "offline_cached" : "failed_cached", catalog, counters,
                    "Hugging Face could not be reached or refused (" + error + "); the last known list is kept.", error);
            if (counters.IncompleteCards > 0)
                return Result("partial", catalog, counters,
                    $"Discovery incomplete: {counters.IncompleteCards} model card(s) could not be verified and did not produce current offers. Other verified offers and dated history remain available.",
                    UnavailableModelCard);
            return Result("ok", catalog, counters, $"Found {catalog.Candidates.Count} media checkpoint(s) PaRuX can run; {counters.Rejected} repositories were rejected.");
        }
        finally { _gate.Release(); }
    }

    private MediaDiscoveryRefreshResultDto ClockRefusal(MediaDiscoveryCatalog catalog) =>
        Result("failed_cached", catalog, null, "The PC clock could not verify when media discovery ran. The saved catalogue and retry schedule are unchanged.", "clock_unverified");

    private sealed class Counters { public int Inspected; public int Rejected; public int IncompleteCards; }

    private MediaDiscoveryRefreshResultDto Result(string outcome, MediaDiscoveryCatalog c, Counters? n, string message, string? error = null) => new()
    {
        Outcome = outcome, CandidateCount = c.Candidates.Count, RepositoriesInspected = n?.Inspected ?? 0, RepositoriesRejected = n?.Rejected ?? 0,
        ErrorCode = error ?? c.LastErrorCode, Message = message, NextRefreshUtc = c.NextRefreshUtc
    };

    private async Task RunAsync(MediaDiscoveryCatalog catalog, DateTime now, Counters counters, CancellationToken ct)
    {
        // 1. Search: conditional requests, bounded pages, a small pause between calls.
        var found = new Dictionary<string, (MediaRepoSummary Repo, string Tag, bool Trending)>(StringComparer.OrdinalIgnoreCase);
        var conflicting = new Dictionary<string, MediaRepoSummary>(StringComparer.OrdinalIgnoreCase);
        var recent = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var recentMetadata = new Dictionary<string, MediaRepoSummary>(StringComparer.OrdinalIgnoreCase);
        var inconsistentRecentMetadata = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordinaryObservations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var observedDates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var inconsistentDates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool first = true;
        foreach (MediaSearchQuery query in Queries)
        {
            if (!first) await _pause(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            first = false;
            // Older pages did not prove complete tags and consistent rights. Do not send
            // their validators or reuse a 304 under the current admission rules.
            string cacheKey = query.CacheKey + "|access-proof-v" + MediaDiscoveryCatalog.CurrentAccessProofVersion;
            MediaSearchCacheEntry? cached = catalog.SearchCache.FirstOrDefault(e => e.Key == cacheKey);
            // The first page's validator cannot renew an aggregate of multiple pages.
            bool singlePage = query.MaxPages <= 1;
            // A clock correction cannot turn a future or undated local page
            // into a verified current observation through HTTP 304 alone.
            string? validator = singlePage && cached is not null
                && IsAdmissibleUtc(cached.FetchedUtc) && cached.FetchedUtc <= now ? cached.ETag : null;
            MediaSearchPage page = await _provider.SearchAsync(query, validator, ct).ConfigureAwait(false);
            IReadOnlyList<MediaRepoSummary> repos;
            if (page.NotModified && validator is null)
                throw new MediaDiscoveryFetchException("unverified_search_not_modified");
            if (page.NotModified && cached is not null) { repos = cached.Repos; cached.FetchedUtc = now; }
            else
            {
                repos = page.Repos;
                catalog.SearchCache.RemoveAll(e => e.Key == query.CacheKey
                    || e.Key.StartsWith(query.CacheKey + "|access-proof-v", StringComparison.Ordinal));
                catalog.SearchCache.Add(new MediaSearchCacheEntry { Key = cacheKey, ETag = singlePage ? page.ETag : null, FetchedUtc = now, Repos = repos.Take(100).ToList() });
            }
            foreach (MediaRepoSummary repo in repos)
            {
                if (conflicting.ContainsKey(repo.Id)) continue;
                if (repo.LastModifiedUtc is { } time && IsAdmissibleUtc(time))
                {
                    if (time > now || observedDates.TryGetValue(repo.Id, out DateTime earlier) && earlier != time)
                        inconsistentDates.Add(repo.Id);
                    else
                        observedDates[repo.Id] = time;
                }
                bool isRecentFeed = query.Sort == RecentlyUpdatedSort;
                string tag = repo.PipelineTag ?? query.PipelineTag;
                if (isRecentFeed)
                {
                    // A feed's sort/filter is not a publisher date or a task declaration.
                    // Do not admit undated/old/future rows from this new lane as generic fallbacks.
                    if (repo.PipelineTag != query.PipelineTag) continue;
                    if (recentMetadata.TryGetValue(repo.Id, out MediaRepoSummary? earlierMetadata)
                        && !SameAdmissionObservation(earlierMetadata, earlierMetadata.PipelineTag!, repo, tag))
                        inconsistentRecentMetadata.Add(repo.Id);
                    else
                        recentMetadata.TryAdd(repo.Id, repo);
                    if (repo.LastModifiedUtc is not { } updated || !IsAdmissibleUtc(updated)
                        || updated > now || now - updated > RecentPublisherUpdateAge)
                        continue;
                    recent.TryAdd(repo.Id, updated);
                }
                else ordinaryObservations.Add(repo.Id);
                bool trending = query.Sort == "trendingScore";
                if (!found.TryGetValue(repo.Id, out var existing)) found[repo.Id] = (repo, tag, trending);
                else if (!SameAdmissionObservation(existing.Repo, existing.Tag, repo, tag))
                {
                    // Popularity cannot settle a disagreement about what bytes or access were observed.
                    found.Remove(repo.Id);
                    conflicting[repo.Id] = repo;
                }
                else found[repo.Id] = (existing.Repo.Downloads >= repo.Downloads ? existing.Repo : repo, tag, existing.Trending || trending);
            }
        }

        // A dated row must not win merely because the same recent feed's
        // contradictory second observation was too old or undated to rank.
        foreach ((string id, MediaRepoSummary metadata) in recentMetadata)
        {
            if (recent.ContainsKey(id) && found.TryGetValue(id, out var current)
                && (inconsistentRecentMetadata.Contains(id)
                    || !SameAdmissionObservation(metadata, metadata.PipelineTag!, current.Repo, current.Tag)))
            {
                found.Remove(id);
                conflicting[id] = metadata;
            }
        }

        foreach (MediaRepoSummary conflict in conflicting.Values)
        {
            counters.Rejected++;
            RetractReviewedOffers(catalog, conflict, "conflicting_repository_metadata", now);
        }

        // 2. Choose whom to inspect: refusals cost nothing; the rest by downloads, plus a few trending ones.
        var eligible = new List<(MediaRepoSummary Repo, string Tag, bool Trending)>();
        foreach (var f in found.Values)
        {
            string? refusal = MediaDiscoveryPolicy.RepoRefusal(f.Repo);
            if (refusal is not null)
            {
                counters.Rejected++;
                RetractReviewedOffers(catalog, f.Repo, refusal, now);
                continue;
            }
            if (ModelRevisionIdentity.Normalize(f.Repo.Sha) is null)
            {
                counters.Rejected++;
                RetractReviewedOffers(catalog, f.Repo, "unverified_repository_revision", now);
                continue;
            }
            if (MediaDiscoveryPolicy.CapabilitiesForPipelineTag(f.Tag).Count == 0
                || IsDedicatedGuidedTag(f.Tag) && !IsDedicatedGuidedPublisher(f.Repo, f.Tag))
            {
                counters.Rejected++;
                RetractReviewedOffers(catalog, f.Repo, "unsupported_repository_pipeline", now);
                continue;
            }
            // Withdraw stale admission metadata before allocating bounded inspection
            // slots. A popular cohort must not hide a changed existing offer.
            var prior = catalog.Inspected.FirstOrDefault(i =>
                string.Equals(i.RepoId, f.Repo.Id, StringComparison.OrdinalIgnoreCase));
            if (prior is { Outcome: "accepted" } && prior.Revision == f.Repo.Sha
                && !ReviewStillMatches(catalog, f.Repo, f.Tag, prior, out _))
                RetractReviewedOffers(catalog, f.Repo, "changed_repository_admission", now);
            eligible.Add(f);
        }
        foreach (string repoId in inconsistentDates) recent.Remove(repoId);
        var candidatesToInspect = SelectFeedInspections(eligible.Where(row =>
            !inconsistentDates.Contains(row.Repo.Id) || ordinaryObservations.Contains(row.Repo.Id)).ToArray(), recent);

        // Timestamps can repeat after wall-clock adjustment or an earlier keyword query.
        // Track the exact rows admitted by this traversal before publishing its batch date.
        var observedThisBatch = new HashSet<MediaDiscoveredCandidate>();

        // 3. Inspect each repository once per commit.
        foreach ((MediaRepoSummary repo, string tag) in candidatesToInspect)
        {
            ct.ThrowIfCancellationRequested();
            MediaInspectedRepo? known = catalog.Inspected.FirstOrDefault(i => string.Equals(i.RepoId, repo.Id, StringComparison.OrdinalIgnoreCase));
            bool guidedCutout = tag == CutoutDiscoveryOffer.Pipeline;
            bool recentOnly = !ordinaryObservations.Contains(repo.Id);
            // A stable commit pins bytes, not search-side admission metadata.
            // Reinspect if newly observed rights or an explicit lane signal changed.
            if (known is not null && known.Revision == repo.Sha
                && known.InspectedUtc.Kind == DateTimeKind.Utc && known.InspectedUtc != default
                && known.InspectedUtc <= now && now - known.InspectedUtc < InspectionReuse
                && ReviewStillMatches(catalog, repo, tag, known, out var observed)
                && (recentOnly ? observed.Count > 0 && observed.All(IsExactRecentOffer) : !known.RecentOnlyRoster))
            {
                foreach (MediaDiscoveredCandidate c in observed)
                {
                    c.Downloads = repo.Downloads;
                    c.Likes = repo.Likes;
                    c.LastModifiedUtc = repo.LastModifiedUtc ?? c.LastModifiedUtc;
                    c.LastSeenUtc = now;
                    observedThisBatch.Add(c);
                }
                if (known.Outcome != "accepted") counters.Rejected++;
                continue;
            }
            await _pause(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
            counters.Inspected++;
            List<MediaDiscoveredCandidate> accepted;
            string outcome;
            try { (accepted, outcome) = await InspectAsync(repo, tag, now, ct).ConfigureAwait(false); }
            catch (MediaDiscoveryFetchException ex) when (ex.Code == UnavailableModelCard)
            {
                // Keep earlier rows as dated history, but neither renew them nor memoize
                // the unreadable card as a completed inspection of this revision.
                catalog.Inspected.RemoveAll(i => string.Equals(i.RepoId, repo.Id, StringComparison.OrdinalIgnoreCase));
                counters.IncompleteCards++;
                continue;
            }
            bool recentOnlyRoster = false;
            if (recentOnly)
            {
                recentOnlyRoster = accepted.RemoveAll(candidate => !IsExactRecentOffer(candidate)) > 0;
                if (accepted.Count == 0)
                {
                    // A narrower recent-only refusal must not suppress a later
                    // inspection through the ordinary explicitly supported feed.
                    counters.Rejected++;
                    continue;
                }
            }
            if (guidedCutout)
            {
                if (accepted.Count == 1) catalog.ReviewedCutout = accepted[0];
            }
            else
            {
                catalog.Candidates.RemoveAll(c => string.Equals(c.RepoId, repo.Id, StringComparison.OrdinalIgnoreCase));
                catalog.Candidates.AddRange(accepted);
            }
            observedThisBatch.UnionWith(accepted);
            if (accepted.Count == 0) counters.Rejected++;
            Remember(catalog, repo, tag, outcome, now, recentOnlyRoster);
        }
        // Keep ordinary earlier rows for offline review. A row already bearing this
        // exact timestamp cannot safely be retained as history without looking current.
        catalog.Candidates.RemoveAll(c => c.LastSeenUtc == now && !observedThisBatch.Contains(c));
        if (catalog.ReviewedCutout is { } cutout && cutout.LastSeenUtc == now && !observedThisBatch.Contains(cutout))
            catalog.ReviewedCutout = null;
    }

    private static bool IsExactRecentOffer(MediaDiscoveredCandidate candidate) =>
        candidate.Lane == "standard" && ModelDiscoveryIdentity.NormalizeSha256(candidate.Sha256) is not null;

    private static bool IsDedicatedGuidedTag(string tag) => tag is "text-to-audio" or CutoutDiscoveryOffer.Pipeline;

    private static bool IsDedicatedGuidedPublisher(MediaRepoSummary repo, string tag) =>
        repo.PipelineTag == tag && (tag switch
        {
            "text-to-audio" => string.Equals(repo.Id, MusicDiscoveryOffer.PublisherRepository, StringComparison.OrdinalIgnoreCase),
            CutoutDiscoveryOffer.Pipeline => string.Equals(repo.Id, CutoutModel.Repository, StringComparison.OrdinalIgnoreCase),
            _ => false
        });

    // A bounded scheduler, not an acceptance decision. InspectAsync still checks the exact
    // workflow, access, revision, licence, Standard lane, size and publisher SHA-256.
    internal static IReadOnlyList<(MediaRepoSummary Repo, string Tag)> SelectFeedInspections(
        IReadOnlyList<(MediaRepoSummary Repo, string Tag, bool Trending)> admitted,
        IReadOnlyDictionary<string, DateTime>? recent = null)
    {
        var candidatesToInspect = new List<(MediaRepoSummary Repo, string Tag)>();
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The broad capability floors can exhaust all slots. Reserve only already supported
        // dedicated publishers first, within the same cap; do not reserve guesses or repacks.
        foreach (var f in admitted.Where(f => IsDedicatedGuidedPublisher(f.Repo, f.Tag))
                     .OrderBy(f => f.Tag, StringComparer.Ordinal))
        {
            if (selected.Add(f.Repo.Id)) candidatesToInspect.Add((f.Repo, f.Tag));
        }
        var eligible = admitted.Where(f => !IsDedicatedGuidedTag(f.Tag)).ToArray();
        // A global popularity sort let image repositories consume the entire inspection budget, so a live refresh could
        // return no video/audio proposals even when Hugging Face had eligible checkpoints for those capabilities. Reserve
        // a small baseline per capability, then use remaining slots for trending/popular repositories.
        foreach (string capability in Queries.SelectMany(q => MediaDiscoveryPolicy.CapabilitiesForPipelineTag(q.PipelineTag))
                     .Distinct(StringComparer.Ordinal))
        {
            var forCapability = ByPopularity(eligible.Where(e =>
                MediaDiscoveryPolicy.CapabilitiesForPipelineTag(e.Tag).Contains(capability, StringComparer.Ordinal)));
            int start = candidatesToInspect.Count;
            if (capability == ModelCapabilityIds.VideoGenerate)
            {
                // Both publisher-declared video pipelines enter the same broad
                // capability. Keep a slot for each before popularity can exhaust
                // it, without assuming that any listed file passes graph admission.
                foreach (string videoPipeline in new[] { "text-to-video", "image-to-video" })
                {
                    if (candidatesToInspect.Count >= MaxRepositoryInspections) break;
                    var lane = forCapability.Where(f => f.Tag == videoPipeline
                        && f.Repo.PipelineTag == videoPipeline && !selected.Contains(f.Repo.Id));
                    var choice = lane.FirstOrDefault(f => f.Trending);
                    if (choice.Repo is null) choice = lane.FirstOrDefault();
                    if (choice.Repo is not null && selected.Add(choice.Repo.Id))
                        candidatesToInspect.Add((choice.Repo, choice.Tag));
                }
            }
            if (recent is not null)
            {
                foreach (string pipeline in VisualPipelines)
                {
                    if (candidatesToInspect.Count >= MaxRepositoryInspections
                        || candidatesToInspect.Count - start >= CapabilityInspectionSlots)
                        break;
                    // If the existing video reserve already picked the newest candidate,
                    // that pipeline has its coverage; leave the next slot to popularity.
                    var newest = forCapability.Where(f => f.Tag == pipeline && recent.ContainsKey(f.Repo.Id))
                        .OrderByDescending(f => recent[f.Repo.Id])
                        .ThenBy(f => f.Repo.Id, StringComparer.Ordinal).FirstOrDefault();
                    if (newest.Repo is not null && selected.Add(newest.Repo.Id))
                        candidatesToInspect.Add((newest.Repo, newest.Tag));
                }
            }
            foreach (var f in forCapability)
            {
                if (candidatesToInspect.Count >= MaxRepositoryInspections
                    || candidatesToInspect.Count - start >= CapabilityInspectionSlots) break;
                if (selected.Add(f.Repo.Id)) candidatesToInspect.Add((f.Repo, f.Tag));
            }
        }
        foreach (var f in ByPopularity(eligible.Where(e => e.Trending)))
        {
            if (candidatesToInspect.Count >= MaxRepositoryInspections) break;
            if (selected.Add(f.Repo.Id)) candidatesToInspect.Add((f.Repo, f.Tag));
        }
        foreach (var f in ByPopularity(eligible))
        {
            if (candidatesToInspect.Count >= MaxRepositoryInspections) break;
            if (selected.Add(f.Repo.Id)) candidatesToInspect.Add((f.Repo, f.Tag));
        }

        return candidatesToInspect;

        static IOrderedEnumerable<(MediaRepoSummary Repo, string Tag, bool Trending)> ByPopularity(
            IEnumerable<(MediaRepoSummary Repo, string Tag, bool Trending)> rows) =>
            rows.OrderByDescending(row => row.Repo.Downloads)
                .ThenByDescending(row => row.Repo.LastModifiedUtc is { Kind: DateTimeKind.Utc } updated ? updated : DateTime.MinValue)
                .ThenBy(row => row.Repo.Id, StringComparer.Ordinal);
    }

    private bool ReviewStillMatches(MediaDiscoveryCatalog catalog, MediaRepoSummary repo,
        string pipelineTag, MediaInspectedRepo known, out IReadOnlyList<MediaDiscoveredCandidate> reviewed)
    {
        reviewed = Array.Empty<MediaDiscoveredCandidate>();
        if (pipelineTag == CutoutDiscoveryOffer.Pipeline)
        {
            if (catalog.ReviewedCutout is not { } saved || !CutoutDiscoveryOffer.CanReuse(saved, repo)) return false;
            reviewed = new[] { saved };
            return true;
        }

        // An immutable revision pins file bytes. It neither pins the search-side
        // pipeline declaration nor makes a rejected review relevant to a new pipeline.
        if (known.PipelineTag != pipelineTag || known.PublisherDeclaredPipeline != (repo.PipelineTag is not null)
            || (pipelineTag == "text-to-audio" && known.MusicSourcePathReviewVersion != MusicDiscoveryOffer.SourcePathReviewVersion))
            return false;

        reviewed = catalog.Candidates.Where(c => string.Equals(c.RepoId, repo.Id, StringComparison.OrdinalIgnoreCase)
            && c.Revision == repo.Sha).ToArray();
        if (reviewed.Count == 0) return known.Outcome != "accepted";
        string license = MediaDiscoveryPolicy.DisplayLicense(repo.License, repo.LicenseName);
        if (license.Length > 256) license = license[..256];
        bool restrictedLane = MediaLaneClassifier.Classify(repo.Tags, null, repo.Id).Lane == "uncensored";
        return reviewed.All(candidate => string.Equals(candidate.License, license, StringComparison.OrdinalIgnoreCase)
            && (!restrictedLane || candidate.Lane == "uncensored")
            && (pipelineTag == "text-to-audio"
                ? MusicDiscoveryOffer.IsEligible(candidate)
                : _registry.FindFamily(candidate.RegistryFamilyId) is { IsSupported: true } family
                    && MediaDiscoveryPolicy.ResolveCapability(family, pipelineTag) == candidate.Capability));
    }

    private static bool SameAdmissionObservation(MediaRepoSummary left, string leftTag, MediaRepoSummary right, string rightTag)
        => string.Equals(left.Id, right.Id, StringComparison.Ordinal)
            && string.Equals(left.Sha, right.Sha, StringComparison.OrdinalIgnoreCase)
            && left.Private == right.Private && left.Disabled == right.Disabled
            && left.TagsUnverified == right.TagsUnverified
            && left.LicenseUnverified == right.LicenseUnverified
            && string.Equals(left.Gated, right.Gated, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.License?.Trim(), right.License?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.LicenseName?.Trim(), right.LicenseName?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(leftTag, rightTag, StringComparison.OrdinalIgnoreCase)
            && MediaLaneClassifier.Classify(left.Tags, null, left.Id).Lane
                == MediaLaneClassifier.Classify(right.Tags, null, right.Id).Lane;

    private static void RetractReviewedOffers(MediaDiscoveryCatalog catalog, MediaRepoSummary repo, string reason, DateTime now)
    {
        bool SameRepo(string candidate) => string.Equals(candidate, repo.Id, StringComparison.OrdinalIgnoreCase);
        catalog.Candidates.RemoveAll(c => SameRepo(c.RepoId));
        if (catalog.ReviewedCutout is { } cutout && SameRepo(cutout.RepoId)) catalog.ReviewedCutout = null;
        // A metadata-only refusal is not an inspection of this revision. If it
        // becomes eligible later, the same revision must be inspected again.
        catalog.Inspected.RemoveAll(i => SameRepo(i.RepoId));
        catalog.Inspected.Add(new MediaInspectedRepo
        {
            RepoId = repo.Id, Revision = string.Empty, InspectedUtc = now, Outcome = "rejected:" + reason
        });
    }

    private static void Remember(MediaDiscoveryCatalog catalog, MediaRepoSummary repo, string pipelineTag, string outcome,
        DateTime now, bool recentOnlyRoster)
    {
        catalog.Inspected.RemoveAll(i => string.Equals(i.RepoId, repo.Id, StringComparison.OrdinalIgnoreCase));
        catalog.Inspected.Add(new MediaInspectedRepo
        {
            RepoId = repo.Id, Revision = repo.Sha ?? string.Empty, PipelineTag = pipelineTag,
            PublisherDeclaredPipeline = repo.PipelineTag is not null, RecentOnlyRoster = recentOnlyRoster,
            MusicSourcePathReviewVersion = pipelineTag == "text-to-audio" ? MusicDiscoveryOffer.SourcePathReviewVersion : 0,
            InspectedUtc = now, Outcome = outcome
        });
    }

    private async Task<(List<MediaDiscoveredCandidate> Accepted, string Outcome)> InspectAsync(
        MediaRepoSummary repo, string pipelineTag, DateTime now, CancellationToken ct, bool allowPipelineGenericNames = false,
        Func<bool>? mayContinue = null, bool reportIncompleteListing = false)
    {
        var accepted = new List<MediaDiscoveredCandidate>();
        string revision = repo.Sha!;
        bool guidedMusic = pipelineTag == "text-to-audio";
        if (guidedMusic && (allowPipelineGenericNames || !string.Equals(repo.Id, MusicDiscoveryOffer.PublisherRepository, StringComparison.OrdinalIgnoreCase)))
            return (accepted, "rejected:no_supported_music_workflow");
        bool guidedCutout = pipelineTag == CutoutDiscoveryOffer.Pipeline;
        if (guidedCutout && (allowPipelineGenericNames || !string.Equals(repo.Id, CutoutModel.Repository, StringComparison.OrdinalIgnoreCase)))
            return (accepted, "rejected:no_supported_cutout_graph");
        if (mayContinue?.Invoke() == false) return (accepted, "interrupted");
        IReadOnlyList<MediaRepoFile> tree;
        try { tree = await _provider.ListFilesAsync(repo.Id, revision, ct).ConfigureAwait(false); }
        // An unreadable listing is not a complete negative live search. Let the live
        // caller count it as incomplete (and retry on the next query).
        catch (MediaDiscoveryFetchException ex) when (!reportIncompleteListing
            && ex.Code is not ("offline" or "rate_limited" or "timeout" or "server_error"))
        { return (accepted, "rejected:listing_" + ex.Code); }

        if (guidedMusic)
        {
            if (MusicDiscoveryOffer.FromListing(repo, tree, now) is { } reviewed) accepted.Add(reviewed);
            return (accepted, accepted.Count == 1 ? "accepted" : "rejected:no_reviewed_music_checkpoint");
        }

        if (guidedCutout)
        {
            if (CutoutDiscoveryOffer.FromListing(repo, tree, now) is { } reviewed) accepted.Add(reviewed);
            return (accepted, accepted.Count == 1 ? "accepted" : "rejected:no_reviewed_cutout_checkpoint");
        }

        // The persisted feed is a safetensors catalogue. GGUF name-hint
        // candidates belong only in the explicit live search, and must not
        // fill the feed's bounded inspection slots or prevent saving it.
        IReadOnlyList<MediaRepoFile> files = MediaDiscoveryPolicy.SelectCheckpointFiles(
            tree, out string? skip, pipelineTag, allowPipelineGenericNames, includeGguf: allowPipelineGenericNames);
        if (files.Count == 0) return (accepted, "rejected:" + (skip ?? "no_checkpoint_file"));

        string lastReason = "no_runnable_family";
        var hits = new List<(MediaRepoFile File, RegistryFamily Family, string Capability, string Precision, double ParametersBillion)>();
        foreach (MediaRepoFile file in files)
        {
            if (hits.Count >= MediaDiscoveryPolicy.MaxCandidatesPerRepo) break;
            if (file.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            {
                MediaFamilyDetection ggufDet = MediaFamilyDetector.DetectByNameHint(repo.Id + " " + file.Path, _registry, pipelineTag);
                if (ggufDet.FamilyId is null) { lastReason = "family_unidentified"; continue; }
                RegistryFamily ggufFamily = _registry.Families.First(f => f.Id == ggufDet.FamilyId);
                if (!ggufFamily.IsSupported) { lastReason = "family_not_supported:" + ggufFamily.Id; continue; }
                string? ggufCap = MediaDiscoveryPolicy.ResolveCapability(ggufFamily, pipelineTag);
                if (ggufCap is null) { lastReason = "family_does_not_run_" + pipelineTag; continue; }
                // This is a label from the filename, not a header inspection.
                // An absent label cannot establish a supported weight format.
                string precision = PaRuX.Intelligence.GgufFileNaming.QuantizationOrUnknown(file.Path).ToLowerInvariant();
                hits.Add((file, ggufFamily, ggufCap, precision, 0));
                continue;
            }

            if (mayContinue?.Invoke() == false) return (accepted, "interrupted");
            SafetensorsHeader header;
            try { header = await _provider.ReadSafetensorsHeaderAsync(repo.Id, revision, file.Path, file.SizeBytes, ct).ConfigureAwait(false); }
            catch (MediaDiscoveryFetchException ex) when (ex.Code is not ("offline" or "rate_limited" or "timeout" or "server_error")) { lastReason = "header_" + ex.Code; continue; }
            catch (InvalidDataException) { lastReason = "header_unreadable"; continue; }
            MediaFamilyDetection det = MediaFamilyDetector.Detect(header, _registry);
            if (det.FamilyId is null) { lastReason = "family_unidentified"; continue; }
            RegistryFamily family = _registry.Families.First(f => f.Id == det.FamilyId);
            if (!family.IsSupported) { lastReason = "family_not_supported:" + family.Id; continue; }
            string? capability = MediaDiscoveryPolicy.ResolveCapability(family, pipelineTag);
            if (capability is null) { lastReason = "family_does_not_run_" + pipelineTag; continue; }
            hits.Add((file, family, capability, DominantPrecision(header), ParameterBillions(header)));
        }
        if (hits.Count == 0) return (accepted, "rejected:" + lastReason);

        if (mayContinue?.Invoke() == false) return (accepted, "interrupted");
        string? card;
        try { card = await _provider.GetModelCardAsync(repo.Id, revision, ct).ConfigureAwait(false); }
        // The provider returns null for an observed missing README. Other errors
        // cannot establish that the exact card contains no declared lane evidence.
        catch (MediaDiscoveryFetchException ex) when (ex.Code is not ("offline" or "rate_limited" or "timeout"))
        { throw new MediaDiscoveryFetchException(UnavailableModelCard); }
        (string lane, string? evidence) = MediaLaneClassifier.Classify(repo.Tags, card, repo.Id);
        string license = MediaDiscoveryPolicy.DisplayLicense(repo.License, repo.LicenseName);
        List<string> strengths = MediaDiscoveryPolicy.InferStrengths(repo.Tags, repo.Id);

        foreach (var h in hits)
        {
            string fileName = h.File.Path[(h.File.Path.LastIndexOf('/') + 1)..];
            accepted.Add(new MediaDiscoveredCandidate
            {
                Key = MediaDiscoveredCandidate.MakeKey(repo.Id, revision, h.File.Path), RepoId = repo.Id, Revision = revision,
                Path = h.File.Path, FileName = fileName, SizeBytes = h.File.SizeBytes, Sha256 = h.File.Sha256,
                Capability = h.Capability, Lane = lane, LaneEvidence = lane == "uncensored" ? evidence : null,
                RegistryFamilyId = h.Family.Id, Precision = h.Precision, ParametersBillion = h.ParametersBillion,
                License = license.Length > 256 ? license[..256] : license, Downloads = repo.Downloads, Likes = repo.Likes,
                LastModifiedUtc = repo.LastModifiedUtc, Tags = repo.Tags.Take(32).ToList(), Strengths = strengths.ToList(),
                FirstSeenUtc = now, LastSeenUtc = now
            });
        }
        return (accepted, "accepted");
    }

    private static void Prune(MediaDiscoveryCatalog catalog, DateTime now)
    {
        catalog.Candidates.RemoveAll(c => now - c.LastSeenUtc > CandidateRetention);
        if (catalog.Candidates.Count > MediaDiscoveryStore.MaximumCandidates)
        {
            // Popular historical rows and unrelated live queries cannot spend
            // the storage slots needed by the exact still-current reviewed batch.
            DateTime? current = catalog.HasCurrentAccessProof
                && MediaDiscoveryLive.IsCurrentDiscovery(catalog.LastSuccessUtc, catalog.LastErrorCode, now)
                ? catalog.LastSuccessUtc : null;
            var keep = catalog.Candidates
                .OrderByDescending(c => current is { } batch && c.LastSeenUtc.Kind == DateTimeKind.Utc
                    && c.LastSeenUtc == batch && c.Sha256 is not null)
                .ThenByDescending(c => c.Downloads)
                .ThenBy(c => c.Key, StringComparer.Ordinal)
                .Take(MediaDiscoveryStore.MaximumCandidates).ToHashSet();
            catalog.Candidates.RemoveAll(c => !keep.Contains(c));
        }
        if (catalog.Inspected.Count > MediaDiscoveryStore.MaximumInspected)
            catalog.Inspected = catalog.Inspected.OrderByDescending(i => i.InspectedUtc).Take(MediaDiscoveryStore.MaximumInspected).ToList();
    }

    /// <summary>The weight dtype that holds most elements, as the precision label the fit estimator knows. Unknown dtypes stay "unknown".</summary>
    internal static string DominantPrecision(SafetensorsHeader header)
    {
        var byDtype = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (SafetensorsTensor t in header.Tensors)
        {
            double n = 1;
            foreach (long d in t.Shape) n *= Math.Max(1, d);
            byDtype[t.Dtype] = byDtype.GetValueOrDefault(t.Dtype) + n;
        }
        if (byDtype.Count == 0) return "unknown";
        string top = byDtype.OrderByDescending(kv => kv.Value).First().Key.ToUpperInvariant();
        bool scaled = header.Tensors.Any(t => t.Name.EndsWith("weight_scale_2", StringComparison.Ordinal));
        return top switch
        {
            "BF16" => "bf16", "F16" => "fp16", "F32" => "fp32",
            "F8_E4M3" or "F8_E5M2" => "fp8", "I8" => "int8",
            "U8" => scaled ? "nvfp4" : "unknown",
            _ => "unknown"
        };
    }

    internal static double ParameterBillions(SafetensorsHeader header)
    {
        double total = 0;
        foreach (SafetensorsTensor t in header.Tensors)
        {
            double n = 1;
            foreach (long d in t.Shape) n *= Math.Max(1, d);
            total += n;
        }
        return Math.Round(total / 1e9, 3);
    }
}
