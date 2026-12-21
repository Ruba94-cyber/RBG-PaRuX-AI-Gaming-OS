using System.Buffers;
using System.Net;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

internal interface IModelDiscoveryProvider
{
    Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken);
}

internal sealed class BoundedModelDiscoveryBatch(List<ModelDiscoveryCandidate> candidates,
    bool capacityLimited = true, IReadOnlyList<string>? unavailableCohorts = null,
    IReadOnlyList<(string Repository, string Cohort)>? unavailableRepositoryDetails = null)
    : System.Collections.ObjectModel.ReadOnlyCollection<ModelDiscoveryCandidate>(candidates)
{
    internal bool CapacityLimited { get; } = capacityLimited;
    internal IReadOnlyList<string> UnavailableCohorts { get; } =
        Array.AsReadOnly(unavailableCohorts?.ToArray() ?? []);

    internal IReadOnlyList<(string Repository, string Cohort)> UnavailableRepositoryDetails { get; } =
        Array.AsReadOnly(unavailableRepositoryDetails?.ToArray() ?? []);
}

internal interface IExplicitModelDiscoveryProvider
{
    Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
        IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken);
}

internal sealed class ModelDiscoveryFetchException(string code, TimeSpan? retryAfter = null) : Exception(code)
{
    internal string Code { get; } = code;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Version 1 reads the bounded public GGUF feed and individual repository detail documents.
/// It never fetches README, executes repository code, or follows an HTTP redirect.</summary>
internal sealed class HuggingFaceModelDiscoveryProvider : IModelDiscoveryProvider, IExplicitModelDiscoveryProvider
{
    private const int MaxRepositories = 8;
    private const int MaximumBroadDetailRequestsInFlight = 3;
    // The full bounded metadata document can contain assets for unrelated formats.
    // They never consume the independent runnable GGUF inventory budget.
    private const int MaxSiblingMetadataRows = 1024;
    private const int MaxRunnableGgufFilesPerRepository = 120;
    private const int MaxTagsPerRepository = 64;
    // Discovery provenance only. Neither cohort membership nor download counts are quality evidence.
    private static readonly (string Label, string Sort, int Limit)[] Cohorts =
    {
        ("popular", "downloads", MaxRepositories),
        ("new", "createdAt", 6),
        ("recently_updated", "lastModified", 6),
        ("trending", "trendingScore", ModelDiscoveryCandidate.MaximumTrendingFeedPosition)
    };
    private readonly HttpClient _http;

    internal HuggingFaceModelDiscoveryProvider(HttpClient? http = null) =>
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

    public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken) =>
        DiscoverCoreAsync(null, cancellationToken);

    public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
        IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken)
    {
        if (!ModelDiscoveryService.TryValidateExplicitRepositoryIds(repositoryIds, out string[] ids))
            throw new ModelDiscoveryFetchException("invalid_repository_ids");
        return DiscoverCoreAsync(ids, cancellationToken);
    }

    private async Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverCoreAsync(
        IReadOnlyList<string>? explicitRepositoryIds, CancellationToken cancellationToken)
    {
        var candidates = new List<ModelDiscoveryCandidate>();
        if (explicitRepositoryIds is not null)
        {
            // An exact user-requested repository lookup must not depend on the popularity feed.
            // Resolve only the validated targets: no unrelated models, extra requests or
            // failure because the broad discovery endpoint is unavailable.
            foreach (string repoId in explicitRepositoryIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await AppendDetailsAsync(repoId, true, candidates, cancellationToken); }
                catch (ModelDiscoveryFetchException ex) when (ex.Code == "invalid_unicode")
                {
                    throw new ModelDiscoveryFetchException("invalid_repository_details");
                }
            }
            return candidates;
        }

        // Each cohort is an independent, bounded public feed. A failing cohort never discards the
        // others; each repository's details are fetched once and the resulting candidate keeps ONE
        // identity (repo+revision+file) with every cohort label that listed it.
        var byKey = new Dictionary<string, ModelDiscoveryCandidate>(StringComparer.Ordinal);
        var detailsByRepo = new Dictionary<string, List<ModelDiscoveryCandidate>>(StringComparer.OrdinalIgnoreCase);
        var failedDetailsByRepo = new Dictionary<string, ModelDiscoveryFetchException>(StringComparer.OrdinalIgnoreCase);
        var deferredDetails = new Dictionary<string, BroadDetails>(StringComparer.OrdinalIgnoreCase);
        var incompleteDetailsByRepo = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cohortRepositories = new List<List<string>>(Cohorts.Length);
        ModelDiscoveryFetchException? firstFailure = null;
        var unavailableCohorts = new List<string>(Cohorts.Length);
        var unavailableRepositoryDetails = new List<(string Repository, string Cohort)>();
        int succeededCohorts = 0;
        foreach ((string label, string sort, int limit) in Cohorts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var repositories = new List<string>(limit);
            cohortRepositories.Add(repositories);
            try
            {
                using JsonDocument feed = await FetchAsync(
                    new Uri($"https://huggingface.co/api/models?filter=gguf&sort={sort}&direction=-1&limit={limit}&full=true"),
                    2 * 1024 * 1024, cancellationToken);
                if (feed.RootElement.ValueKind != JsonValueKind.Array)
                    throw new ModelDiscoveryFetchException("invalid_feed");

                var listed = new Dictionary<string, (string? Revision, bool Contradictory, int Position)>(StringComparer.OrdinalIgnoreCase);
                ModelDiscoveryFetchException? firstDetailFailure = null;
                bool incompleteFeed = false;
                int feedPosition = 0;
                foreach (JsonElement item in feed.RootElement.EnumerateArray().Take(limit))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    feedPosition++;
                    if (ModelDiscoveryIdentity.RepeatsAnyMember(item, ["id"]) || HasNoncanonicalField(item, ["id"]))
                    {
                        incompleteFeed = true;
                        continue;
                    }
                    string? repoId;
                    try { repoId = ReadString(item, "id", 193); }
                    catch (ModelDiscoveryFetchException ex) when (ex.Code == "invalid_unicode")
                    {
                        incompleteFeed = true;
                        continue;
                    }
                    if (!ModelDiscoveryIdentity.IsSafeRepoId(repoId))
                    {
                        incompleteFeed = true;
                        continue;
                    }
                    var claim = ReadFeedRevision(item);
                    if (listed.TryGetValue(repoId!, out var earlier))
                    {
                        // A missing projection cannot erase a separate exact
                        // claim, but contradictory claims cannot inherit rank.
                        listed[repoId!] = (earlier.Revision ?? claim.Revision,
                            earlier.Contradictory || claim.Contradictory
                                || earlier.Revision is not null && claim.Revision is not null && earlier.Revision != claim.Revision,
                            earlier.Revision is null && claim.Revision is not null ? feedPosition : earlier.Position);
                    }
                    else listed.Add(repoId!, (claim.Revision, claim.Contradictory, feedPosition));
                }

                foreach (var window in listed.Chunk(MaximumBroadDetailRequestsInFlight))
                {
                    // Feed positions, errors and publication stay ordered. Only already
                    // validated independent metadata GETs overlap; no queued later windows,
                    // extra retries, rank changes or concurrent publisher feed requests.
                    cancellationToken.ThrowIfCancellationRequested();
                    var pending = new Dictionary<string, Task<BroadDetails>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (repoId, _) in window)
                    {
                        if (cancellationToken.IsCancellationRequested) break; // Await admitted reads below.
                        if (detailsByRepo.ContainsKey(repoId)) continue;
                        if (deferredDetails.TryGetValue(repoId, out BroadDetails? existing))
                        {
                            if (existing.WholeCohortFailure) break;
                            continue;
                        }
                        var request = ReadBroadDetailsAsync(repoId, cancellationToken);
                        pending.Add(repoId, request);
                        if (request.IsCompletedSuccessfully && request.Result.WholeCohortFailure)
                            break; // A settled fatal response must not start another detail GET.
                    }
                    await Task.WhenAll(pending.Values).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    // Never let an earlier soft failure hide a backoff from
                    // another admitted request. If several 429s arrived, keep
                    // the most restrictive observed retry before stopping.
                    var terminal = pending.Values.Select(task => task.Result.Failure)
                        .Where(failure => failure is { Code: "rate_limited" or "redirect_rejected" or "unsafe_endpoint" or "timeout" })
                        .OrderByDescending(failure => failure!.Code == "rate_limited")
                        .ThenByDescending(failure => failure!.RetryAfter)
                        .FirstOrDefault();
                    if (terminal is not null) throw terminal;

                    foreach (var (repository, task) in pending)
                    {
                        BroadDetails result = task.Result;
                        // Some later reads may complete before an earlier soft failure
                        // ends this cohort. Keep them for another cohort, without giving
                        // this one additional membership or issuing duplicate GETs.
                        deferredDetails.Add(repository, result);
                    }
                    foreach ((string repoId, var claim) in window)
                    {
                        if (!detailsByRepo.TryGetValue(repoId, out List<ModelDiscoveryCandidate>? repoCandidates))
                        {
                            if (!deferredDetails.Remove(repoId, out BroadDetails? resolved))
                                throw new ModelDiscoveryFetchException("invalid_feed");
                            if (resolved.WholeCohortFailure) throw resolved.Failure!;
                            repoCandidates = resolved.Candidates;
                            if (!resolved.Complete) incompleteDetailsByRepo.Add(repoId);
                            if (resolved.Failure is { } detailFailure)
                                failedDetailsByRepo.Add(repoId, detailFailure);
                            detailsByRepo.Add(repoId, repoCandidates);
                        }
                        bool detailsIncomplete = incompleteDetailsByRepo.Contains(repoId);
                        if (failedDetailsByRepo.TryGetValue(repoId, out ModelDiscoveryFetchException? failure))
                        {
                            firstDetailFailure ??= failure;
                            detailsIncomplete = true;
                        }
                        // Listing membership is not revision provenance. Keep any
                        // independently reviewed files browseable, but never attest
                        // the current cohort against a different or ambiguous ref.
                        bool bound = claim.Revision is not null && !claim.Contradictory
                            && repoCandidates.Count > 0 && repoCandidates.All(candidate => candidate.Revision == claim.Revision);
                        bool canLabel = !claim.Contradictory && (claim.Revision is null || bound);
                        bool canRank = canLabel && (label != "trending" || bound);
                        if (detailsIncomplete || claim.Contradictory
                            || repoCandidates.Count > 0 && !canRank)
                            unavailableRepositoryDetails.Add((repoId, label));
                        if (canRank && repoCandidates.Count > 0) repositories.Add(repoId);

                        foreach (ModelDiscoveryCandidate candidate in repoCandidates)
                        {
                            if (!byKey.TryGetValue(candidate.Key, out ModelDiscoveryCandidate? known))
                                byKey[candidate.Key] = known = candidate;
                            if (!canLabel) continue;
                            if (!known.DiscoveryCohorts.Contains(label)) known.DiscoveryCohorts.Add(label);
                            if (label == "trending" && bound)
                            {
                                known.TrendingFeedPosition = claim.Position;
                                known.TrendingFeedRevision = claim.Revision;
                            }
                        }
                    }
                }
                if (feed.RootElement.GetArrayLength() > 0 && listed.Count == 0)
                    throw new ModelDiscoveryFetchException("invalid_feed");
                // A feed whose candidate details could not be resolved is not evidence
                // of an empty cohort. Independently admitted rows still keep their labels.
                if (repositories.Count == 0 && firstDetailFailure is not null)
                    throw firstDetailFailure;
                // Keep independently verified rows browseable, but a bounded result with
                // unidentified positions cannot attest complete coverage of this feed.
                if (incompleteFeed) unavailableCohorts.Add(label);
                succeededCohorts++;
            }
            catch (ModelDiscoveryFetchException ex) when (ex.Code is not ("rate_limited" or "redirect_rejected"
                or "unsafe_endpoint" or "timeout"))
            {
                unavailableCohorts.Add(label);
                firstFailure ??= ex;
            }
        }
        // Never turn the previously usable catalog stale because every cohort failed, or the public
        // feeds supplied no safe GGUF files or all of their individual detail requests failed.
        if (succeededCohorts == 0 && firstFailure is not null) throw firstFailure;
        if (byKey.Count == 0)
            throw new ModelDiscoveryFetchException("no_safe_gguf_candidate");
        if (byKey.Count <= ModelDiscoveryCatalogStore.MaximumCandidates)
            return new BoundedModelDiscoveryBatch(byKey.Values.ToList(), capacityLimited: false,
                unavailableCohorts, unavailableRepositoryDetails);

        // Take whole observed repositories in round-robin feed rank order. A full
        // downloads feed must not crowd out the first Trending/New/Updated offers,
        // and a capacity boundary must never cut through a repository's shard set.
        int maxRank = cohortRepositories.Max(repos => repos.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int rank = 0; rank < maxRank; rank++)
        foreach (List<string> repositories in cohortRepositories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rank >= repositories.Count || !visited.Add(repositories[rank])) continue;
            List<ModelDiscoveryCandidate> group = detailsByRepo[repositories[rank]];
            if (group.Count <= ModelDiscoveryCatalogStore.MaximumCandidates - candidates.Count)
                candidates.AddRange(group);
        }
        // A repository with independently verified bytes but no valid feed
        // attribution can fill spare ordinary browse space, never displace an
        // exact ranked repo or introduce only part of its verified set.
        foreach (var (repository, group) in detailsByRepo.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (visited.Add(repository) && group.Count <= ModelDiscoveryCatalogStore.MaximumCandidates - candidates.Count)
                candidates.AddRange(group);
        }
        return new BoundedModelDiscoveryBatch(candidates, capacityLimited: true, unavailableCohorts, unavailableRepositoryDetails);
    }

    private sealed record BroadDetails(List<ModelDiscoveryCandidate> Candidates,
        bool Complete, ModelDiscoveryFetchException? Failure)
    {
        internal bool WholeCohortFailure => Failure is { Code: not
            ("http_error" or "invalid_feed" or "invalid_unicode" or "response_too_large") };
    }

    private async Task<BroadDetails> ReadBroadDetailsAsync(string repository, CancellationToken cancellationToken)
    {
        var rows = new List<ModelDiscoveryCandidate>();
        try
        {
            bool complete = await AppendDetailsAsync(repository, false, rows, cancellationToken).ConfigureAwait(false);
            return new(rows, complete, null);
        }
        catch (ModelDiscoveryFetchException ex)
        {
            // A malformed or deleted repository supplies no partial file list.
            // Whether it invalidates a cohort is processed in original feed order.
            return new([], false, ex);
        }
    }

    private static (string? Revision, bool Contradictory) ReadFeedRevision(JsonElement row)
    {
        if (ModelDiscoveryIdentity.RepeatsAnyMember(row, ["sha"]) || HasNoncanonicalField(row, ["sha"]))
            return (null, true);
        if (!row.TryGetProperty("sha", out _)) return (null, false);
        try
        {
            string? revision = ModelRevisionIdentity.Normalize(ReadString(row, "sha", 64));
            return (revision, revision is null);
        }
        catch (ModelDiscoveryFetchException ex) when (ex.Code == "invalid_unicode")
        {
            return (null, true);
        }
    }

    // False means some rows lacked trustworthy metadata. Independently pinned
    // browsing rows can still be shown, but not as a clean current cohort.
    private async Task<bool> AppendDetailsAsync(string repoId, bool required,
        List<ModelDiscoveryCandidate> candidates, CancellationToken cancellationToken)
    {
        Uri detailsUrl = new($"https://huggingface.co/api/models/{repoId}?blobs=true");
        using JsonDocument details = await FetchAsync(detailsUrl, 4 * 1024 * 1024, cancellationToken);
        JsonElement root = details.RootElement;
        if (ModelDiscoveryIdentity.RepeatsAnyMember(root,
                ["id", "sha", "siblings", "private", "gated", "disabled", "cardData",
                 "tags", "pipeline_tag", "gguf"])
            || root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty("cardData", out JsonElement licenseData)
                        && ModelDiscoveryIdentity.RepeatsAnyMember(licenseData, ["license"])
                    || root.TryGetProperty("gguf", out JsonElement architectureData)
                        && (ModelDiscoveryIdentity.RepeatsAnyMember(architectureData, ["architecture"])
                            || HasNoncanonicalField(architectureData, ["architecture"]))))
            throw new ModelDiscoveryFetchException("invalid_feed");

        string? actualId = ReadString(root, "id", 193);
        if (root.ValueKind != JsonValueKind.Object || !ModelDiscoveryIdentity.IsSafeRepoId(actualId)
            || !string.Equals(actualId, repoId, StringComparison.OrdinalIgnoreCase))
            throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");
        // These declarations affect public, lane and General Chat eligibility. A
        // differently cased alias cannot be ignored as unrelated metadata.
        if (HasNoncanonicalField(root, ["id", "sha", "siblings", "private", "gated", "disabled", "tags", "pipeline_tag", "gguf"]))
            throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");

        // The API id is the stable publisher spelling, not a feed or user alias.
        string publisherId = actualId!;
        if (IsBoolTrue(root, "private") || IsBoolTrue(root, "disabled"))
        {
            if (required) throw new ModelDiscoveryFetchException("repository_unavailable");
            return true;
        }
        if (IsGatedRepo(root))
        {
            if (required) throw new ModelDiscoveryFetchException("repository_gated");
            return true;
        }
        // Missing or malformed flags may remain browseable but are not affirmative access evidence.
        bool publicUngatedVerified = HasExplicitFalse(root, "private") && HasExplicitFalse(root, "gated")
            && HasExplicitFalse(root, "disabled", allowMissing: true);
        string? revision = ModelRevisionIdentity.Normalize(ReadString(root, "sha", 64));
        if (revision is null || !root.TryGetProperty("siblings", out JsonElement siblings)
            || siblings.ValueKind != JsonValueKind.Array
            || siblings.GetArrayLength() > MaxSiblingMetadataRows
            || required && siblings.GetArrayLength() == 0)
            throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");

        var tags = new List<string>();
        if (root.TryGetProperty("tags", out JsonElement tagArray)
            && !TryReadCompleteTags(tagArray, tags))
        {
            // Lane classification must not use a prefix of an unproved tag list.
            throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");
        }
        List<string> storedTags = tags.Take(32).ToList();
        if (!TryReadPublisherLicense(root, tags, out string? license))
            throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");
        // Keep the existing on-disk tag bound and original declared evidence. A valid
        // lane marker beyond the storage prefix must never become a Standard offer.
        if (tags.Count > storedTags.Count && ModelLaneClassifier.Assign(null, null, storedTags).Lane == ModelLaneClassifier.Standard)
        {
            string? laneTag = tags.Skip(storedTags.Count).FirstOrDefault(tag =>
                ModelLaneClassifier.Assign(null, null, [tag]).Lane != ModelLaneClassifier.Standard);
            if (laneTag is not null) storedTags[^1] = laneTag;
        }
        string? pipeline = ReadString(root, "pipeline_tag", 128);
        if (root.TryGetProperty("pipeline_tag", out JsonElement pipelineValue)
            && (required || pipelineValue.ValueKind != JsonValueKind.Null)
            && (pipeline is null || !GeneralChatPublisherPipeline.IsCanonical(pipeline)))
            throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");
        // Ambiguous optional ranks are unknown, not publisher evidence. Unlike
        // a case-alias of an identity or architecture member, they do not
        // invalidate the independently reviewed file identity.
        string? publishedDate = HasNoncanonicalField(root, ["lastModified"])
            || ModelDiscoveryIdentity.RepeatsAnyMember(root, ["lastModified"])
            ? null : ReadString(root, "lastModified", 64);
        DateTime? publisherUpdated = publishedDate is not null
            && (publishedDate.EndsWith("Z", StringComparison.Ordinal) || publishedDate.EndsWith("+00:00", StringComparison.Ordinal))
            && root.GetProperty("lastModified").TryGetDateTimeOffset(out DateTimeOffset timestamp)
            && timestamp.Offset == TimeSpan.Zero && timestamp.UtcDateTime <= DateTime.UtcNow.AddMinutes(5)
            && timestamp.Year >= 2000 ? timestamp.UtcDateTime : null;
        long? publisherDownloads = !HasNoncanonicalField(root, ["downloads"])
            && !ModelDiscoveryIdentity.RepeatsAnyMember(root, ["downloads"])
            && root.TryGetProperty("downloads", out JsonElement downloads)
            && downloads.ValueKind == JsonValueKind.Number && downloads.TryGetInt64(out long downloadCount)
            && downloadCount >= 0 ? downloadCount : null;
        string? architecture = root.TryGetProperty("gguf", out JsonElement ggufMeta) && ggufMeta.ValueKind == JsonValueKind.Object
            ? ReadString(ggufMeta, "architecture", 64) : null;
        if (architecture is not null && !System.Text.RegularExpressions.Regex.IsMatch(architecture, @"\A[a-z0-9][a-z0-9._-]{1,63}\z")) architecture = null;
        int before = candidates.Count;
        int runnableCount = 0;
        bool complete = true;
        // Candidate download re-attestation already refuses case-ambiguous paths
        // before selecting the exact publisher spelling. Do not list otherwise
        // unreviewable offers or allow a case variant to hide behind malformed LFS.
        var seenGgufPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Never publish a prefix: a later sibling could repeat an admitted path
        // or complete a split model whose observed file set would be incomplete.
        foreach (JsonElement sibling in siblings.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ModelDiscoveryIdentity.RepeatsAnyMember(sibling, ["rfilename"])
                || HasNoncanonicalField(sibling, ["rfilename"]))
                throw new ModelDiscoveryFetchException("invalid_feed");
            string? path = ReadString(sibling, "rfilename", 512);
            if (!ModelDiscoveryIdentity.IsSafeRepoFilePath(path))
            {
                if (required) throw new ModelDiscoveryFetchException("invalid_repository_details");
                complete = false;
                continue;
            }
            // Require one case-insensitively unique runnable publisher path. Do this before
            // parsing file metadata: an invalid duplicate must not leave the other row trusted.
            bool runnableGguf = path!.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                && !IsCompanionOrDraftGguf(path);
            // Optional metadata on assets outside this provider's runnable model lane
            // cannot invalidate an independently pinned GGUF in an exact repository lookup.
            if (!runnableGguf) continue;
            if (++runnableCount > MaxRunnableGgufFilesPerRepository)
                throw new ModelDiscoveryFetchException(required ? "invalid_repository_details" : "invalid_feed");
            if (!seenGgufPaths.Add(path))
                throw new ModelDiscoveryFetchException("invalid_feed");

            JsonElement lfs = sibling.TryGetProperty("lfs", out JsonElement value) ? value : default;
            if (ModelDiscoveryIdentity.RepeatsAnyMember(sibling, ["size", "lfs"])
                || ModelDiscoveryIdentity.RepeatsAnyMember(lfs, ["sha256", "oid", "size"])
                || HasNoncanonicalField(sibling, ["size", "lfs"])
                || HasNoncanonicalField(lfs, ["sha256", "oid", "size"]))
                throw new ModelDiscoveryFetchException("invalid_feed");
            string? sha256 = ModelDiscoveryIdentity.NormalizeSha256(ReadString(lfs, "sha256", 72));
            string? oid = ModelDiscoveryIdentity.NormalizeSha256(ReadString(lfs, "oid", 72));
            long? entrySize = ReadPositiveInt64(sibling, "size");
            long? lfsSize = ReadPositiveInt64(lfs, "size");
            if (lfs.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object)
                || !IsOptionalPositiveInt64(sibling, "size") || !IsOptionalPositiveInt64(lfs, "size")
                || !IsOptionalSha256(lfs, "sha256") || !IsOptionalSha256(lfs, "oid")
                || sha256 != null && oid != null && sha256 != oid
                || entrySize.HasValue && lfsSize.HasValue && entrySize != lfsSize)
            {
                if (required) throw new ModelDiscoveryFetchException("invalid_repository_details");
                complete = false;
                continue;
            }

            long? size = entrySize ?? lfsSize;
            candidates.Add(new ModelDiscoveryCandidate
            {
                Key = ModelDiscoveryIdentity.Key(publisherId, revision, path),
                RepoId = publisherId, Revision = revision, RepoFilePath = path,
                PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(publisherId, revision, path),
                DeclaredLicense = license, DeclaredPipelineTag = pipeline, DeclaredArchitecture = architecture, DeclaredTags = storedTags.ToList(),
                DeclaredSizeBytes = size, DeclaredSha256 = sha256 ?? oid,
                PublisherUpdatedUtc = publisherUpdated, PublisherDownloads = publisherDownloads,
                PublicUngatedVerified = publicUngatedVerified
            });
        }
        if (required && candidates.Count == before)
            throw new ModelDiscoveryFetchException("no_safe_gguf_candidate");
        return complete;
    }

    private static bool TryReadCompleteTags(JsonElement tags, List<string> result)
    {
        if (tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() > MaxTagsPerRepository)
            return false;
        foreach (JsonElement tag in tags.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String) return false;
            string? text;
            try { text = tag.GetString(); }
            catch (InvalidOperationException) { return false; } // Invalid escaped Unicode.
            if (text is not { Length: > 0 and <= 128 }) return false;
            result.Add(text);
        }
        return true;
    }

    private async Task<JsonDocument> FetchAsync(Uri uri, int maxBytes, CancellationToken cancellationToken)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host != "huggingface.co" || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)) throw new ModelDiscoveryFetchException("unsafe_endpoint");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Uri? finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null && finalUri != uri)
                throw new ModelDiscoveryFetchException("redirect_rejected");
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new ModelDiscoveryFetchException("redirect_rejected");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan? retry = response.Headers.RetryAfter?.Delta;
                throw new ModelDiscoveryFetchException("rate_limited", retry);
            }
            if (!response.IsSuccessStatusCode)
                throw new ModelDiscoveryFetchException("http_error");
            // This is a whole metadata GET, not a byte-range transfer. A syntactically
            // complete JSON prefix from an unsolicited partial response is not a publisher pin.
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
                throw new ModelDiscoveryFetchException("invalid_feed");
            long? advertisedLength = response.Content.Headers.ContentLength;
            if (advertisedLength > maxBytes)
                throw new ModelDiscoveryFetchException("response_too_large");
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            byte[] block = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                int read;
                while ((read = await stream.ReadAsync(block.AsMemory(0, Math.Min(block.Length,
                    maxBytes + 1 - (int)buffer.Length)), timeout.Token)) > 0)
                {
                    buffer.Write(block, 0, read);
                    if (buffer.Length > maxBytes) throw new ModelDiscoveryFetchException("response_too_large");
                }
            }
            finally { ArrayPool<byte>.Shared.Return(block); }
            if (advertisedLength.HasValue && buffer.Length != advertisedLength.Value)
                throw new ModelDiscoveryFetchException("invalid_feed");
            buffer.Position = 0;
            return await JsonDocument.ParseAsync(buffer, cancellationToken: timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelDiscoveryFetchException("timeout");
        }
        catch (HttpRequestException)
        {
            throw new ModelDiscoveryFetchException("network_unavailable");
        }
        catch (JsonException)
        {
            throw new ModelDiscoveryFetchException("invalid_feed");
        }
    }

    private static string? ReadString(JsonElement source, string property, int maxLength)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(property, out JsonElement value)
            || value.ValueKind != JsonValueKind.String) return null;
        string? text = DecodePublisherString(value);
        return text is { Length: > 0 } && text.Length <= maxLength ? text : null;
    }

    private static string? DecodePublisherString(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException)
        {
            // JsonDocument defers unescaping string values; an unpaired escaped surrogate
            // can otherwise throw outside the ordinary bounded provider failure path.
            throw new ModelDiscoveryFetchException("invalid_unicode");
        }
    }

    private static bool IsOptionalPositiveInt64(JsonElement source, string property) =>
        source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(property, out _)
        || ReadPositiveInt64(source, property).HasValue;

    private static bool IsOptionalSha256(JsonElement source, string property) =>
        source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(property, out _)
        || ModelDiscoveryIdentity.NormalizeSha256(ReadString(source, property, 72)) is not null;

    private static long? ReadPositiveInt64(JsonElement source, string property)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(property, out JsonElement value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long bytes)) return null;
        return bytes > 0 ? bytes : null;
    }

    private static bool HasNoncanonicalField(JsonElement source, ReadOnlySpan<string> names)
    {
        if (source.ValueKind != JsonValueKind.Object) return false;
        foreach (JsonProperty property in source.EnumerateObject())
        {
            string field;
            try { field = property.Name; }
            catch (InvalidOperationException) { return true; }
            foreach (string name in names)
            {
                if (field != name && string.Equals(field, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static bool IsBoolTrue(JsonElement source, string property) =>
        source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty(property, out JsonElement value)
        && value.ValueKind == JsonValueKind.True;

    private static bool HasExplicitFalse(JsonElement source, string property, bool allowMissing = false)
    {
        bool observed = false;
        foreach (JsonProperty field in source.EnumerateObject())
        {
            if (!field.NameEquals(property)) continue;
            if (observed || field.Value.ValueKind != JsonValueKind.False) return false;
            observed = true;
        }
        return observed || allowMissing;
    }

    private static bool IsGatedRepo(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("gated", out JsonElement value))
            return false;
        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.String)
        {
            string? text = DecodePublisherString(value);
            return !string.IsNullOrWhiteSpace(text) && !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool TryReadPublisherLicense(JsonElement root, IReadOnlyList<string> tags, out string? license)
    {
        license = null;
        var cardTerms = new List<string>();
        var tagTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!TryReadExactLicenseMember(root, "cardData", out JsonElement card)
                || (card.ValueKind != JsonValueKind.Undefined && card.ValueKind != JsonValueKind.Object))
                return false;
            if (card.ValueKind == JsonValueKind.Object)
            {
                if (!TryReadExactLicenseMember(card, "license", out JsonElement declared)) return false;
                if (declared.ValueKind == JsonValueKind.String)
                {
                    if (!AddLicenseTerm(declared.GetString(), 256, cardTerms)) return false;
                }
                else if (declared.ValueKind == JsonValueKind.Array)
                {
                    // Do not turn a suffix we did not inspect into a permissive single declaration.
                    if (declared.GetArrayLength() is < 1 or > 8) return false;
                    foreach (JsonElement item in declared.EnumerateArray())
                        if (item.ValueKind != JsonValueKind.String || !AddLicenseTerm(item.GetString(), 128, cardTerms))
                            return false;
                }
                else if (declared.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    return false;
            }

            // Reconcile against the complete observed list, not the persisted tag prefix.
            foreach (string tag in tags)
            {
                if (!tag.StartsWith("license:", StringComparison.OrdinalIgnoreCase)) continue;
                string term = tag["license:".Length..].Trim();
                if (term.Length == 0 || term.Any(char.IsControl)) return false;
                tagTerms.Add(term);
            }
        }
        catch (InvalidOperationException) { return false; } // Invalid escaped Unicode.

        if (cardTerms.Count == 0)
        {
            if (tagTerms.Count > 1) return false; // No explicit list to distinguish alternatives from a conflict.
            license = tagTerms.SingleOrDefault();
            return true;
        }

        if (tagTerms.Count > 0 && !tagTerms.SetEquals(cardTerms)) return false;
        string joined = string.Join(", ", cardTerms);
        if (joined.Length > 256) return false;
        license = joined;
        return true;
    }

    private static bool TryReadExactLicenseMember(JsonElement source, string name, out JsonElement value)
    {
        value = default;
        foreach (JsonProperty property in source.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (!property.NameEquals(name) || value.ValueKind != JsonValueKind.Undefined) return false;
            value = property.Value;
        }
        return true;
    }

    private static bool AddLicenseTerm(string? raw, int limit, List<string> terms)
    {
        if (raw is null || raw.Length > limit) return false;
        string term = raw.Trim();
        if (term.Length == 0 || term.Any(char.IsControl)) return false;
        if (!terms.Contains(term, StringComparer.OrdinalIgnoreCase)) terms.Add(term);
        return true;
    }

    private static bool IsCompanionOrDraftGguf(string path)
    {
        string file = path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
        return file.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
            || GgufFileNaming.IsAuxiliaryHead(path);
    }
}
