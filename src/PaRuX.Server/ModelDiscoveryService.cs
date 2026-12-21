using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Refresh is an explicit, bounded desktop action. Failed probes retain the last catalog.</summary>
internal sealed class ModelDiscoveryService
{
    private static readonly TimeSpan SuccessCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaximumFailureCooldown = TimeSpan.FromHours(1);
    private const string GamingPausedMessage = "AI paused by Gaming - Return to AI.";
    internal static readonly TimeSpan CandidateNoticeDeferral = TimeSpan.FromHours(24);
    private readonly IModelDiscoveryProvider _provider;
    private readonly ModelDiscoveryCatalogStore _store;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<bool>? _isGamingActive;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    internal ModelDiscoveryService(IModelDiscoveryProvider provider, ModelDiscoveryCatalogStore store)
        : this(provider, store, () => DateTime.UtcNow, null) { }

    internal ModelDiscoveryService(IModelDiscoveryProvider provider, ModelDiscoveryCatalogStore store,
        Func<DateTime> utcNow)
        : this(provider, store, utcNow, null) { }

    internal ModelDiscoveryService(IModelDiscoveryProvider provider, ModelDiscoveryCatalogStore store,
        Func<DateTime> utcNow, Func<bool>? isGamingActive)
    {
        _provider = provider;
        _store = store;
        _utcNow = utcNow;
        _isGamingActive = isGamingActive;
    }

    internal ModelDiscoveryCatalog GetCatalog() => _store.Load();

    internal Task<ModelDiscoveryRefreshResult> RefreshAsync(CancellationToken cancellationToken) =>
        RefreshCoreAsync(null, cancellationToken, CancellationToken.None);

    internal Task<ModelDiscoveryRefreshResult> RefreshAsync(CancellationToken cancellationToken,
        CancellationToken internetSwitchOffToken) =>
        RefreshCoreAsync(null, cancellationToken, internetSwitchOffToken);

    internal Task<ModelDiscoveryRefreshResult> RefreshExplicitAsync(
        ModelDiscoveryExplicitRefreshRequest request, CancellationToken cancellationToken,
        CancellationToken internetSwitchOffToken = default)
    {
        if (request is null || !TryValidateExplicitRepositoryIds(request.RepositoryIds, out string[] ids))
            throw new ArgumentException("One or two distinct safe repository IDs are required.", nameof(request));
        return RefreshCoreAsync(ids, cancellationToken, internetSwitchOffToken);
    }

    internal static bool TryValidateExplicitRepositoryIds(IReadOnlyList<string>? input, out string[] ids)
    {
        ids = Array.Empty<string>();
        if (input is null || input.Count is < 1 or > 2) return false;
        // Hugging Face repository IDs resolve case-insensitively, so case variants are duplicates.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in input)
            if (!ModelDiscoveryIdentity.IsSafeRepoId(id) || !seen.Add(id)) return false;
        ids = input.ToArray();
        return true;
    }

    /// <summary>A reviewed catalog row is historical selection, not current
    /// publisher authority for a new file transfer. This does not update the catalog.</summary>
    internal async Task VerifyCurrentDownloadPinAsync(ModelDiscoveryCandidate reviewed,
        CancellationToken ct, CancellationToken internetEpoch)
    {
        const string failure = "The publisher no longer confirms this exact Candidate. Refresh and review it again. Nothing was downloaded.";
        bool Online() => !internetEpoch.IsCancellationRequested && !ModelNetworkPolicy.IsOffline()
            && _isGamingActive?.Invoke() != true;
        ct.ThrowIfCancellationRequested();
        if (!Online() || !ModelDiscoveryIdentity.IsSafeRepoId(reviewed.RepoId)
            || _provider is not IExplicitModelDiscoveryProvider exact)
            throw new InvalidDataException(failure);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, internetEpoch);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var rows = await exact.DiscoverExplicitAsync([reviewed.RepoId], budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            budget.Token.ThrowIfCancellationRequested();
            var matches = rows.Where(row => string.Equals(row.RepoFilePath, reviewed.RepoFilePath,
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (!Online() || matches is not [var current] || !MatchesReviewedDownloadPin(reviewed, current))
                throw new InvalidDataException(failure);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is
            (OperationCanceledException or ModelDiscoveryFetchException or HttpRequestException))
        {
            throw new InvalidDataException(failure, ex);
        }
    }

    private static bool MatchesReviewedDownloadPin(ModelDiscoveryCandidate reviewed, ModelDiscoveryCandidate current) =>
        current.PublicUngatedVerified && current.Provider == reviewed.Provider
        && current.ProviderAdapterVersion == reviewed.ProviderAdapterVersion && current.Key == reviewed.Key
        && current.RepoId == reviewed.RepoId && current.Revision == reviewed.Revision
        && current.RepoFilePath == reviewed.RepoFilePath && current.PinnedUrl == reviewed.PinnedUrl
        && current.DeclaredSizeBytes == reviewed.DeclaredSizeBytes && current.DeclaredSha256 == reviewed.DeclaredSha256
        && current.DeclaredLicense == reviewed.DeclaredLicense && current.DeclaredPipelineTag == reviewed.DeclaredPipelineTag
        && current.DeclaredArchitecture == reviewed.DeclaredArchitecture
        && ModelLaneClassifier.Assign(current.RepoId, current.RepoFilePath, current.DeclaredTags).Lane
            == ModelLaneClassifier.Assign(reviewed.RepoId, reviewed.RepoFilePath, reviewed.DeclaredTags).Lane;

    // The catalog writer uses this same gate. A network check cannot authorize
    // a queued transfer after the exact local review was withdrawn or replaced.
    // The callback only publishes the entry; neither HEAD nor GET runs under the gate.
    internal bool AdmitFreshDownload(ModelDiscoveryCandidate reviewed, DateTime observedUtc, Func<bool> enqueue)
    {
        const string failure = "The exact Candidate review is no longer active. Review it again. Nothing was downloaded.";
        lock (CandidateEvidenceMetadataGate.SyncRoot)
        {
            ModelDiscoveryCatalog catalog = _store.Load();
            ModelDiscoveryCandidate? current = catalog.Candidates.FirstOrDefault(item => item.Key == reviewed.Key);
            if (current is not { Lifecycle: "Candidate", Disposition: "active", IgnoredUtc: null }
                || ModelDiscoveryObservation.CandidateMetadataUtc(catalog, current, _utcNow()) != observedUtc
                || !MatchesReviewedDownloadPin(reviewed, current))
                throw new InvalidDataException(failure);
            return enqueue();
        }
    }

    private async Task<ModelDiscoveryRefreshResult> RefreshCoreAsync(
        IReadOnlyList<string>? explicitRepositoryIds, CancellationToken cancellationToken,
        CancellationToken internetSwitchOffToken)
    {
        using var gateWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, internetSwitchOffToken);
        try { await _refreshGate.WaitAsync(gateWait.Token); }
        catch (OperationCanceledException) when (internetSwitchOffToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return CancelledByInternet(_store.Load());
        }
        try
        {
            ModelDiscoveryCatalog current = _store.Load();
            if (internetSwitchOffToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                return CancelledByInternet(current);
            ModelDiscoveryRefreshResult PausedByGaming() => explicitRepositoryIds is null
                ? Result("skipped", current, "gaming_active")
                : Result("refused", current, "gaming_active", GamingPausedMessage);
            if (_isGamingActive?.Invoke() == true) return PausedByGaming();
            if (ModelNetworkPolicy.IsOffline())
                return Result("offline", current, "offline_mode", "Offline mode is active; using cached catalog.");

            DateTime now = _utcNow();
            if (!CanScheduleFrom(now)) return UnconfirmedClock(current);
            if (HasCurrentCooldown(current, now))
                return Result("cooldown", current);

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, internetSwitchOffToken, timeout.Token);
                IReadOnlyList<ModelDiscoveryCandidate> discovered = explicitRepositoryIds is null
                    ? await _provider.DiscoverAsync(operation.Token)
                    : _provider is IExplicitModelDiscoveryProvider explicitProvider
                        ? await explicitProvider.DiscoverExplicitAsync(explicitRepositoryIds, operation.Token)
                        : throw new ModelDiscoveryFetchException("explicit_provider_unavailable");
                if (internetSwitchOffToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    return CancelledByInternet(current);
                cancellationToken.ThrowIfCancellationRequested();
                if (_isGamingActive?.Invoke() == true) return PausedByGaming();
                if (timeout.IsCancellationRequested) throw new ModelDiscoveryFetchException("timeout");
                var previous = current.Candidates.ToDictionary(candidate => candidate.Key, StringComparer.Ordinal);
                var nextCandidates = new Dictionary<string, ModelDiscoveryCandidate>(StringComparer.Ordinal);
                foreach (ModelDiscoveryCandidate candidate in discovered)
                {
                    // An adapter response is not authority to replace anything outside
                    // the explicit repository scope reviewed by the owner.
                    if (candidate is null || explicitRepositoryIds is not null
                        && !explicitRepositoryIds.Contains(candidate.RepoId, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidDataException("Discovery returned a Candidate outside the requested repository scope.");
                    // Validate provider output before changing the persisted good catalog.
                    // Notification state belongs to Core, not to remote publisher metadata.
                    candidate.NoticePending = false;
                    candidate.NoticeDeferredUntilUtc = null;
                    candidate.UnavailableCohortHistory = null;
                    candidate.FirstSeenUtc = now;
                    candidate.LastSeenUtc = now;
                    if (explicitRepositoryIds is not null)
                    {
                        candidate.DiscoveryCohorts = new();
                        candidate.TrendingFeedPosition = null;
                        candidate.TrendingFeedRevision = null;
                    }
                    var probe = new ModelDiscoveryCatalog { Candidates = new List<ModelDiscoveryCandidate> { candidate } };
                    ModelDiscoveryCatalogStore.Validate(probe);
                    if (!nextCandidates.TryAdd(candidate.Key, candidate))
                        throw new InvalidDataException("The discovery feed repeats an exact Candidate identity.");
                    if (previous.TryGetValue(candidate.Key, out ModelDiscoveryCandidate? old))
                    {
                        // A Git commit and exact file path identify immutable bytes. Do not silently
                        // replace a complete public Standard proof with a contradictory one at that
                        // same pin. Missing/revoked evidence still follows the normal downgrade path.
                        if (ModelDiscoveryCatalogStore.HasHistoricalPublisherEvidence(old, current.LastSuccessUtc)
                            && ModelDiscoveryCatalogStore.HasHistoricalPublisherEvidence(candidate, now)
                            && (candidate.DeclaredSha256 != old.DeclaredSha256
                                || candidate.DeclaredSizeBytes != old.DeclaredSizeBytes))
                            throw new InvalidDataException("Discovery contradicted the saved immutable Candidate bytes.");
                        // A previous observation from an incorrect future clock is not history.
                        candidate.FirstSeenUtc = old.FirstSeenUtc <= now ? old.FirstSeenUtc : now;
                        candidate.Disposition = old.Disposition == "ignored" ? "ignored" : "active";
                        candidate.IgnoredUtc = old.Disposition == "ignored" ? old.IgnoredUtc : null;
                        if (candidate.Disposition == "active")
                        {
                            candidate.NoticePending = old.NoticePending;
                            candidate.NoticeDeferredUntilUtc = old.NoticeDeferredUntilUtc;
                            if (candidate.NoticeDeferredUntilUtc is { } deferredUntil && deferredUntil <= now)
                            {
                                candidate.NoticePending = true;
                                candidate.NoticeDeferredUntilUtc = null;
                            }
                        }
                    }
                    else
                    {
                        candidate.FirstSeenUtc = now;
                        candidate.NoticePending = true;
                    }
                    if (candidate.Disposition == "ignored")
                    {
                        candidate.NoticePending = false;
                        candidate.NoticeDeferredUntilUtc = null;
                    }
                    ApplyGroupNoticePreference(candidate, now);
                    candidate.LastSeenUtc = now;
                }
                if (nextCandidates.Count > ModelDiscoveryCatalogStore.MaximumCandidates)
                    throw new InvalidDataException("The discovery feed exceeds the Candidate limit.");

                var bounded = explicitRepositoryIds is null ? discovered as BoundedModelDiscoveryBatch : null;
                if (bounded is not null && !ModelDiscoveryObservation.IsValidBroadCohortObservation(bounded.UnavailableCohorts))
                    throw new InvalidDataException("The discovery feed has invalid cohort observations.");
                var unavailableCohorts = (bounded?.UnavailableCohorts ?? Array.Empty<string>())
                    .ToHashSet(StringComparer.Ordinal);

                // A failed repository lookup does not erase the good rows in
                // its feed, nor qualify a fresh comparative Trending cohort.
                // Keep only bounded coverage labels, separate from whole-feed
                // outages and the exact per-repository history attribution.
                List<string>? incompleteRepositoryCohorts = bounded?.UnavailableRepositoryDetails
                    .Select(detail => detail.Cohort)
                    .Where(cohort => !unavailableCohorts.Contains(cohort))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                if (incompleteRepositoryCohorts is not null
                    && !ModelDiscoveryObservation.IsValidBroadCohortObservation(incompleteRepositoryCohorts))
                    throw new InvalidDataException("The discovery feed has invalid repository detail observations.");

                bool IsUnavailable(string repository, string cohort) => unavailableCohorts.Contains(cohort)
                    || bounded?.UnavailableRepositoryDetails.Any(detail => detail.Cohort == cohort
                        && string.Equals(detail.Repository, repository, StringComparison.OrdinalIgnoreCase)) == true;

                // A newly confirmed file at this publisher path supersedes the prior
                // historical display, even when its revision or feed differs.
                static string Source(ModelDiscoveryCandidate item) => item.RepoId + "\n" + item.RepoFilePath;
                var observedSources = nextCandidates.Values.Select(Source).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Retention policy: every item in the current feed wins a slot. Remaining slots
                // retain ignored decisions first (newest decision first), then other prior
                // entries as stale (most recently seen first). Key order breaks timestamp ties.
                // This bounds state while preserving the most useful explicit user decisions.
                int remaining = ModelDiscoveryCatalogStore.MaximumCandidates - nextCandidates.Count;
                bool IsOutsideExplicitScope(ModelDiscoveryCandidate old) => explicitRepositoryIds is not null
                    && !explicitRepositoryIds.Contains(old.RepoId, StringComparer.OrdinalIgnoreCase);
                // An exact lookup cannot evict other repositories or their saved owner
                // decisions. Keep the last valid catalogue if the whole result will not fit.
                if (explicitRepositoryIds is not null && current.Candidates.Count(IsOutsideExplicitScope) > remaining)
                    throw new ModelDiscoveryFetchException("catalogue_capacity_limited");

                IEnumerable<ModelDiscoveryCandidate> retentionOrder = current.Candidates
                    .Where(old => !nextCandidates.ContainsKey(old.Key))
                    .OrderBy(old => IsOutsideExplicitScope(old) ? 0 : 1)
                    .ThenBy(old => old.Disposition == "ignored" ? 0 : 1)
                    .ThenByDescending(old => old.Disposition == "ignored"
                        ? old.IgnoredUtc ?? old.LastSeenUtc : old.LastSeenUtc)
                    .ThenBy(old => old.Key, StringComparer.Ordinal)
                    .Take(remaining);
                foreach (ModelDiscoveryCandidate old in retentionOrder)
                {
                    ModelDiscoveryCandidate retainedCandidate = Clone(old);
                    // A broad refresh reconciles the whole feed. An explicit refresh reconciles only
                    // its requested repositories: keep unrelated active rows, but stale older
                    // revisions of a targeted repository so suggestions resolve to the latest pin.
                    bool wasExplicitlyRefreshed = explicitRepositoryIds?.Contains(
                        retainedCandidate.RepoId, StringComparer.OrdinalIgnoreCase) == true;
                    if ((explicitRepositoryIds is null || wasExplicitlyRefreshed)
                        && retainedCandidate.Disposition != "ignored")
                    {
                        retainedCandidate.UnavailableCohortHistory = wasExplicitlyRefreshed || observedSources.Contains(Source(old))
                            ? null : RetainUnavailableCohorts(current, old, cohort => IsUnavailable(old.RepoId, cohort), now);
                        retainedCandidate.Disposition = "stale";
                        retainedCandidate.NoticePending = false;
                        retainedCandidate.NoticeDeferredUntilUtc = null;
                    }
                    // An unrelated exact lookup can recover after a backward clock correction.
                    // Keep the stale row as stored, but never carry a future observation into historical display.
                    else if (retainedCandidate.UnavailableCohortHistory is not null && retainedCandidate.LastSeenUtc > now)
                        retainedCandidate.UnavailableCohortHistory = null;

                    nextCandidates.Add(retainedCandidate.Key, retainedCandidate);
                }
                bool capacityLimited = bounded?.CapacityLimited == true;
                // An exact lookup never renews broad-feed evidence, and a future observation
                // cannot be kept as a successful broad observation on the recovered clock.
                DateTime? previousBroad = NotInFuture(CandidateTrendingShortlist.ReadBroadObservation(current), now);
                DateTime? previousCapacityLimit = NotInFuture(current.CapacityLimitedBroadRefreshUtc, now);
                DateTime? retainedConfirmedTrending = previousBroad is not null
                    ? ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(current, now) : null;
                bool confirmedTrendingThisBroad = bounded is { CapacityLimited: false }
                    && !unavailableCohorts.Contains("trending")
                    && incompleteRepositoryCohorts is { } details && !details.Contains("trending", StringComparer.Ordinal)
                    && nextCandidates.Values.Any(row => row.Disposition == "active"
                        && ModelDiscoveryObservation.HasRevisionBoundTrending(row)
                        && ModelDiscoveryCatalogStore.HasHistoricalPublisherEvidence(row, now));
                var updated = new ModelDiscoveryCatalog
                {
                    Candidates = nextCandidates.Values.OrderBy(value => value.Key, StringComparer.Ordinal).ToList(),
                    LastAttemptUtc = now,
                    LastSuccessUtc = now,
                    LastBroadSuccessUtc = explicitRepositoryIds is null
                        ? now : previousBroad,
                    LastConfirmedBoundedTrendingUtc = confirmedTrendingThisBroad ? now : retainedConfirmedTrending,
                    UnavailableBroadCohorts = explicitRepositoryIds is null
                        ? bounded is null ? null : unavailableCohorts.Order(StringComparer.Ordinal).ToList()
                        : previousBroad is not null ? current.UnavailableBroadCohorts : null,
                    IncompleteBroadRepositoryCohorts = explicitRepositoryIds is null
                        ? incompleteRepositoryCohorts
                        : previousBroad is not null ? current.IncompleteBroadRepositoryCohorts : null,
                    BroadRefreshFailed = explicitRepositoryIds is not null && (current.BroadRefreshFailed
                        || current.LastBroadSuccessUtc == null && current.LastErrorCode != null),
                    CapacityLimitedBroadRefreshUtc = explicitRepositoryIds is not null
                        ? previousCapacityLimit
                        : capacityLimited ? now : null,
                    NextRefreshUtc = now + SuccessCooldown
                };
                cancellationToken.ThrowIfCancellationRequested();
                if (internetSwitchOffToken.IsCancellationRequested) return CancelledByInternet(current);
                // A response is not a fresh catalogue observation if its clock
                // can no longer attest the start of this exact request.
                if (!CompletionClockConfirms(now)) return UnconfirmedClock(current);
                // An in-flight provider may finish after Gaming starts. Do not
                // publish its results or consume the next refresh window.
                if (_isGamingActive?.Invoke() == true) return PausedByGaming();
                _store.Save(updated);
                if (updated.UnavailableBroadCohorts is { Count: > 0 } missing && explicitRepositoryIds is null)
                {
                    ModelDiscoveryRefreshResult partial = Result("refreshed", updated,
                        capacityLimited ? "catalogue_feeds_and_capacity_limited" : "catalogue_feeds_unavailable",
                        "Only available feeds were refreshed. Previously observed candidates were not reverified by missing feeds.");
                    partial.UnavailableCohorts = missing.ToList();
                    if (incompleteRepositoryCohorts is { Count: > 0 })
                        partial.IncompleteRepositoryCohorts = incompleteRepositoryCohorts.ToList();
                    return partial;
                }
                if (incompleteRepositoryCohorts is { Count: > 0 })
                {
                    ModelDiscoveryRefreshResult partial = Result("refreshed", updated,
                        capacityLimited ? "catalogue_capacity_limited" : "catalogue_repository_checks_incomplete",
                        "Some repository detail checks were incomplete. Verified listings remain available.");
                    partial.IncompleteRepositoryCohorts = incompleteRepositoryCohorts.ToList();
                    return partial;
                }
                return capacityLimited
                    ? Result("refreshed", updated, "catalogue_capacity_limited",
                        "Only whole repositories fitting the candidate limit were refreshed.")
                    : Result("refreshed", updated);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (CompletionClockConfirms(now) && _isGamingActive?.Invoke() != true)
                {
                    current.LastAttemptUtc = now;
                    current.LastErrorCode = "cancelled";
                    if (explicitRepositoryIds is null) current.BroadRefreshFailed = true;
                    current.NextRefreshUtc = now + FailureCooldown;
                    _store.Save(current);
                }
                throw;
            }
            catch (OperationCanceledException) when (internetSwitchOffToken.IsCancellationRequested)
            {
                // A user switch-off is not a failed discovery attempt. Keep all cached catalog
                // metadata, including retry state, unchanged so discovery can resume when re-enabled.
                return CancelledByInternet(current);
            }
            catch (Exception ex) when (ex is ModelDiscoveryFetchException or OperationCanceledException
                or HttpRequestException or InvalidDataException or IOException)
            {
                if (internetSwitchOffToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    return CancelledByInternet(current);
                if (!CompletionClockConfirms(now)) return UnconfirmedClock(current);
                if (_isGamingActive?.Invoke() == true) return PausedByGaming();
                string code = ex is ModelDiscoveryFetchException failure ? failure.Code
                    : ex is OperationCanceledException ? "timeout" : ex is HttpRequestException ? "network_unavailable"
                    : "invalid_feed";
                TimeSpan delay = ex is ModelDiscoveryFetchException { RetryAfter: { } retry }
                    ? TimeSpan.FromSeconds(Math.Clamp(retry.TotalSeconds,
                        FailureCooldown.TotalSeconds, MaximumFailureCooldown.TotalSeconds))
                    : FailureCooldown;
                current.LastAttemptUtc = now;
                current.LastErrorCode = code;
                if (explicitRepositoryIds is null) current.BroadRefreshFailed = true;
                current.NextRefreshUtc = now + delay;
                _store.Save(current);
                return Result("failed", current);
            }
        }
        finally { _refreshGate.Release(); }
    }

    // All attempt paths can add up to the maximum allowed Retry-After delay.
    private static bool CanScheduleFrom(DateTime utc) => utc.Kind == DateTimeKind.Utc && utc != default
        && utc <= DateTime.MaxValue - MaximumFailureCooldown;

    private bool CompletionClockConfirms(DateTime started)
    {
        DateTime completed = _utcNow();
        return completed.Kind == DateTimeKind.Utc && completed >= started;
    }

    private static DateTime? NotInFuture(DateTime? timestamp, DateTime now) => timestamp <= now ? timestamp : null;

    private static bool HasCurrentCooldown(ModelDiscoveryCatalog catalog, DateTime now)
    {
        if (catalog.LastAttemptUtc is not { } attempted || attempted > now
            || catalog.NextRefreshUtc is not { } next || next <= now)
            return false;
        // The schedule is derived from the recorded attempt, not the current wall clock.
        // Keep legitimate Retry-After protection, but do not wait on inconsistent metadata.
        TimeSpan limit = catalog.LastErrorCode is null ? SuccessCooldown : MaximumFailureCooldown;
        return next - attempted <= limit;
    }

    /// <summary>Data root of the grouped notice store; null means the product data root (tests override it).</summary>
    internal string? GroupNoticeRoot { get; set; }

    // Grouped Evaluate / Later / Ignore choice (group = repo id) only suppresses the notification; the
    // per-candidate disposition and catalog contents are untouched. An unreadable group file leaves notices as they are.
    private void ApplyGroupNoticePreference(ModelDiscoveryCandidate candidate, DateTime now)
    {
        if (candidate.Disposition != "active" || !(candidate.NoticePending || candidate.NoticeDeferredUntilUtc is not null))
            return;
        ModelDiscoveryGroupNoticeStore.Row? row;
        try { row = ModelDiscoveryGroupNoticeStore.Get(candidate.RepoId, GroupNoticeRoot); }
        catch (InvalidDataException) { return; }
        if (row is null || row.Choice == "evaluate") return;
        if (row.Choice == "ignore")
        {
            candidate.NoticePending = false;
            candidate.NoticeDeferredUntilUtc = null;
        }
        else if (row.Choice == "later" && row.LaterUntilUtc is { } until && until > now)
        {
            candidate.NoticePending = false;
            candidate.NoticeDeferredUntilUtc = until;
        }
    }

    internal async Task<bool> IgnoreAsync(string key, CancellationToken cancellationToken)
    {
        if (!ModelDiscoveryIdentity.IsSafeKey(key)) return false;
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            ModelDiscoveryCatalog current = _store.Load();
            ModelDiscoveryCandidate? candidate = current.Candidates.FirstOrDefault(entry => entry.Key == key);
            if (candidate is null) return false;
            if (candidate.Disposition == "ignored") return true;
            candidate.Disposition = "ignored";
            candidate.UnavailableCohortHistory = null;
            candidate.IgnoredUtc = _utcNow();
            candidate.NoticePending = false;
            candidate.NoticeDeferredUntilUtc = null;
            _store.Save(current);
            return true;
        }
        finally { _refreshGate.Release(); }
    }

    internal async Task<DateTime?> DeferNoticeAsync(string key, CancellationToken cancellationToken)
    {
        if (!ModelDiscoveryIdentity.IsSafeKey(key)) return null;
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            ModelDiscoveryCatalog current = _store.Load();
            ModelDiscoveryCandidate? candidate = current.Candidates.FirstOrDefault(entry =>
                entry.Key == key && entry.Lifecycle == "Candidate" && entry.Disposition == "active");
            if (candidate is null) return null;
            DateTime deferredUntil = _utcNow() + CandidateNoticeDeferral;
            candidate.NoticePending = false;
            candidate.NoticeDeferredUntilUtc = deferredUntil;
            _store.Save(current);
            return deferredUntil;
        }
        finally { _refreshGate.Release(); }
    }

    /// <summary>Persists the user's Evaluate / Later / Ignore choice for a whole group (repo) and applies it to the
    /// group's candidates at once. It never downloads or evaluates anything itself; null = invalid choice or group.</summary>
    internal async Task<ModelDiscoveryGroupNoticeStore.Row?> SetGroupChoiceAsync(string groupKey, string choice,
        CancellationToken cancellationToken)
    {
        string normalized = (choice ?? string.Empty).Trim().ToLowerInvariant();
        if (!ModelDiscoveryIdentity.IsSafeRepoId(groupKey) || !ModelDiscoveryGroupNoticeStore.Choices.Contains(normalized))
            return null;
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            ModelDiscoveryCatalog current = _store.Load();
            ModelDiscoveryCandidate[] group = current.Candidates.Where(entry =>
                entry.RepoId == groupKey && entry.Lifecycle == "Candidate" && entry.Disposition == "active").ToArray();
            if (group.Length == 0) return null;
            DateTime? until = normalized == "later" ? _utcNow() + CandidateNoticeDeferral : null;
            ModelDiscoveryGroupNoticeStore.Row row = ModelDiscoveryGroupNoticeStore.Set(groupKey, normalized, until, GroupNoticeRoot);
            foreach (ModelDiscoveryCandidate candidate in group)
            {
                candidate.NoticePending = false;
                candidate.NoticeDeferredUntilUtc = until;
            }
            _store.Save(current);
            return row;
        }
        finally { _refreshGate.Release(); }
    }

    internal async Task<bool> MarkNoticeHandledAsync(string key, CancellationToken cancellationToken)
    {
        if (!ModelDiscoveryIdentity.IsSafeKey(key)) return false;
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            ModelDiscoveryCatalog current = _store.Load();
            ModelDiscoveryCandidate? candidate = current.Candidates.FirstOrDefault(entry =>
                entry.Key == key && entry.Lifecycle == "Candidate" && entry.Disposition == "active");
            if (candidate is null) return false;
            candidate.NoticePending = false;
            candidate.NoticeDeferredUntilUtc = null;
            _store.Save(current);
            return true;
        }
        finally { _refreshGate.Release(); }
    }

    private static ModelDiscoveryRefreshResult Result(string outcome, ModelDiscoveryCatalog catalog,
        string? reasonCode = null, string? message = null) => new()
    {
        Outcome = outcome, CandidateCount = catalog.Candidates.Count,
        ObservedUtc = outcome == "refreshed" ? catalog.LastSuccessUtc : null,
        NextRefreshUtc = catalog.NextRefreshUtc, ErrorCode = catalog.LastErrorCode,
        ReasonCode = reasonCode, Message = message
    };

    private static ModelDiscoveryRefreshResult UnconfirmedClock(ModelDiscoveryCatalog catalog) => new()
    {
        Outcome = "failed", CandidateCount = catalog.Candidates.Count,
        ErrorCode = "observation_clock_unconfirmed",
        Message = "The observation time could not be confirmed. Existing catalogue metadata was retained."
    };

    private static ModelDiscoveryRefreshResult CancelledByInternet(ModelDiscoveryCatalog catalog) => new()
    {
        Outcome = "cancelled_internet_off", CandidateCount = catalog.Candidates.Count,
        NextRefreshUtc = catalog.NextRefreshUtc, ReasonCode = "internet_disabled",
        Message = "Refresh cancelled when Internet was switched off; cached catalog retained."
    };

    internal static List<string>? RetainUnavailableCohorts(ModelDiscoveryCatalog stored,
        ModelDiscoveryCandidate previous, Func<string, bool> unavailable, DateTime now)
    {
        if (!ModelDiscoveryCatalogStore.HasHistoricalPublisherEvidence(previous, stored.LastSuccessUtc)
            || ModelDiscoveryObservation.CandidateMetadataUtc(stored, previous, now) is null)
            return null;
        IEnumerable<string>? priorLabels = previous.Disposition == "active" ? previous.DiscoveryCohorts
            : ModelDiscoveryObservation.HasUnavailableCohortHistory(previous) ? previous.UnavailableCohortHistory : null;
        if (priorLabels is null) return null;
        var labels = priorLabels.Where(label => ModelDiscoveryObservation.IsKnownBroadCohort(label) && unavailable(label))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return labels.Count == 0 ? null : labels;
    }

    private static ModelDiscoveryCandidate Clone(ModelDiscoveryCandidate source) => new()
    {
        Key = source.Key, Provider = source.Provider, ProviderAdapterVersion = source.ProviderAdapterVersion,
        RepoId = source.RepoId, Revision = source.Revision, RepoFilePath = source.RepoFilePath,
        PinnedUrl = source.PinnedUrl, Lifecycle = source.Lifecycle, Disposition = source.Disposition,
        DeclaredLicense = source.DeclaredLicense, DeclaredPipelineTag = source.DeclaredPipelineTag,
        DeclaredArchitecture = source.DeclaredArchitecture,
        DeclaredTags = source.DeclaredTags.ToList(), DeclaredSizeBytes = source.DeclaredSizeBytes,
        DeclaredSha256 = source.DeclaredSha256,
        UnavailableCohortHistory = source.UnavailableCohortHistory?.ToList(),
        TrendingFeedPosition = source.TrendingFeedPosition,
        TrendingFeedRevision = source.TrendingFeedRevision,
        PublisherUpdatedUtc = source.PublisherUpdatedUtc, PublisherDownloads = source.PublisherDownloads,
        PublicUngatedVerified = source.PublicUngatedVerified,
        DiscoveryCohorts = (source.DiscoveryCohorts ?? new List<string>()).ToList(), IntegrityStatus = source.IntegrityStatus,
        FirstSeenUtc = source.FirstSeenUtc, LastSeenUtc = source.LastSeenUtc,
        IgnoredUtc = source.IgnoredUtc, NoticePending = source.NoticePending,
        NoticeDeferredUntilUtc = source.NoticeDeferredUntilUtc
    };
}
