using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Explicit owner-only metadata comparison. Uses the same held local shards
/// and exact anonymous publisher planning as the managed text lane, but has no write or install path.</summary>
internal sealed class ManagedSplitUpdateReviewService(
    string managedDirectory, InternetSettingsService internet,
    Func<string, string, string, int, RuntimeDependencyInternetAdmission, CancellationToken, Task<ModelDownloadPlan>> readPublisher,
    Func<bool> gamingActive, Func<bool>? transferBusy = null, GenerationActivityTracker? generation = null)
{
    internal const string Route = "/api/v1/updates/models/review-split";
    private const long MaximumReviewBytes = 512L << 30;
    internal const string LocalRoute = "/api/v1/updates/models/review-split-local";
    private const long MaximumLocalReviewBytes = ManagedSplitLocalReview.MaximumReviewBytes;
    private readonly SemaphoreSlim _readGate = new(1, 1);

    private bool CompetingWork() => transferBusy?.Invoke() == true || generation?.IsIdle(TimeSpan.Zero) == false;

    internal async Task<ManagedSplitUpdateReview> ReadAsync(ManagedSplitUpdateReviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ManagedSplitUpdateReview Refuse(string status) => new(request, status);
        if (!TryValidateSelection(request, out var first))
            return Refuse("selection_unavailable");

        if (gamingActive()) return Refuse("gaming");
        RuntimeDependencyInternetAdmission? epoch = RuntimeDependencyInternetAdmission.Capture(internet);
        if (epoch is null) return Refuse("internet_unavailable");
        if (CompetingWork() || !_readGate.Wait(0, cancellationToken)) return Refuse("busy");
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, epoch.Epoch);
            budget.CancelAfter(TimeSpan.FromMinutes(4));
            using var gaming = new GamingHardOffWatch(gamingActive, budget.Token);
            // Match the existing local review's cooperative foreground policy.
            // Keep a positive witness sticky even if the request finishes briefly in flight.
            int busyObserved = 0;
            bool ObserveBusy()
            {
                if (Volatile.Read(ref busyObserved) != 0) return true;
                if (CompetingWork()) Interlocked.Exchange(ref busyObserved, 1);
                return Volatile.Read(ref busyObserved) != 0;
            }
            using var contention = new GamingHardOffWatch(ObserveBusy, gaming.Token);
            using var generationStop = CancellationTokenSource.CreateLinkedTokenSource(contention.Token);
            void YieldToGeneration()
            {
                Interlocked.Exchange(ref busyObserved, 1);
                try { generationStop.Cancel(); } catch (ObjectDisposedException) { }
            }
            if (generation is not null) generation.Started += YieldToGeneration;
            CancellationToken ct = generationStop.Token;
            string? Interruption()
            {
                cancellationToken.ThrowIfCancellationRequested();
                return gaming.Triggered || gamingActive() ? "gaming" : !epoch.IsCurrent ? "internet_unavailable"
                    : ObserveBusy() ? "busy" : null;
            }
            try
            {
                if (Interruption() is { } beforeOpen) return Refuse(beforeOpen);
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(managedDirectory, request.FileName);
                ManagedModelUpdateInstallJobService.RequireOrdinaryLocalModelPath(path);
                var opened = await ManagedSplitSetAdmission.OpenAsync(managedDirectory, path, ct,
                    maximumAggregateBytes: MaximumReviewBytes,
                    beforeHash: admission => Interruption() is null
                        && MatchesSelection(request, admission.CaptureUpdateReview(ct))).ConfigureAwait(false);
                using ManagedSplitSetAdmission? held = opened.Admission;
                if (Interruption() is { } afterOpen) return Refuse(afterOpen);
                var local = held?.CaptureUpdateReview(ct);
                if (local is null || !MatchesSelection(request, local))
                    return Refuse("selection_unavailable");

                string firstPath = local.Parts[0].PublisherPath;
                string folder = firstPath[..Math.Max(0, firstPath.LastIndexOf('/'))];
                if (Interruption() is { } beforePublisher) return Refuse(beforePublisher);
                ct.ThrowIfCancellationRequested();
                ModelDownloadPlan publisher = await readPublisher(local.RepoId, first.SetKey, folder,
                    local.Parts.Length, epoch, ct).ConfigureAwait(false);
                if (Interruption() is { } afterPublisher) return Refuse(afterPublisher);
                ct.ThrowIfCancellationRequested();
                if (held!.CaptureUpdateReview(ct) is not { } current || current.RepoId != local.RepoId
                    || current.Revision != local.Revision || current.License != local.License
                    || !current.Parts.SequenceEqual(local.Parts))
                    return Refuse("selection_unavailable");

                return epoch.Start(() =>
                {
                    if (Interruption() is { } beforePublication) return Refuse(beforePublication);
                    ct.ThrowIfCancellationRequested();
                    var compared = Compare(request, first.SetKey, folder, local, publisher);
                    if (Interruption() is { } afterComparison) return Refuse(afterComparison);
                    ct.ThrowIfCancellationRequested();
                    return compared;
                });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return Refuse(Interruption() ?? "publisher_unavailable"); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or HttpRequestException or System.Text.Json.JsonException or OverflowException)
            { return Refuse(Interruption() ?? "publisher_unavailable"); }
            finally { if (generation is not null) generation.Started -= YieldToGeneration; }
        }
        finally { _readGate.Release(); }
    }

    /// <summary>Explicit local check only. It never consults Internet settings, contacts a publisher or
    /// releases a held observation for runtime admission.</summary>
    internal async Task<ManagedSplitLocalReview> ReadLocalAsync(ManagedSplitUpdateReviewRequest request, CancellationToken caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        caller.ThrowIfCancellationRequested();
        ManagedSplitLocalReview Refuse(string status) => new(request, status);
        if (!TryValidateSelection(request, out _)) return Refuse("selection_unavailable");
        if (request.InstalledTotalBytes > MaximumLocalReviewBytes) return Refuse("review_budget");
        if (gamingActive()) return Refuse("gaming");
        if (CompetingWork() || !_readGate.Wait(0, caller)) return Refuse("busy");
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
            budget.CancelAfter(TimeSpan.FromSeconds(40));
            using var gaming = new GamingHardOffWatch(gamingActive, budget.Token);
            // Yield to new generation promptly, and to active transfer work on
            // the existing bounded monitor cadence. Never reserve or delay either.
            using var contention = new GamingHardOffWatch(CompetingWork, gaming.Token);
            using var generationStop = CancellationTokenSource.CreateLinkedTokenSource(contention.Token);
            void YieldToGeneration() { try { generationStop.Cancel(); } catch (ObjectDisposedException) { } }
            if (generation is not null) generation.Started += YieldToGeneration;
            CancellationToken ct = generationStop.Token;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (gamingActive()) return Refuse("gaming");
                if (CompetingWork()) return Refuse("busy");
                string path = Path.Combine(managedDirectory, request.FileName);
                ManagedModelUpdateInstallJobService.RequireOrdinaryLocalModelPath(path);
                var result = await ManagedSplitSetAdmission.OpenAsync(managedDirectory, path, ct,
                    maximumAggregateBytes: MaximumLocalReviewBytes,
                    beforeHash: admission => !gamingActive() && !CompetingWork()
                        && MatchesSelection(request, admission.CaptureUpdateReview(ct))).ConfigureAwait(false);
                using ManagedSplitSetAdmission? held = result.Admission;
                ct.ThrowIfCancellationRequested();
                if (gamingActive()) return Refuse("gaming");
                if (CompetingWork()) return Refuse("busy");
                if (held is null || !MatchesSelection(request, held.CaptureUpdateReview(ct)) || !held.RequireCurrent(ct))
                    return Refuse("selection_unavailable");
                ct.ThrowIfCancellationRequested();
                return gamingActive() ? Refuse("gaming") : CompetingWork() ? Refuse("busy")
                    : new(request, "local_verified", DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested)
            {
                return Refuse(gaming.Triggered || gamingActive() ? "gaming"
                    : contention.Triggered || CompetingWork() || !budget.IsCancellationRequested ? "busy" : "review_budget");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException or NotSupportedException or OverflowException)
            { return Refuse("selection_unavailable"); }
            finally { if (generation is not null) generation.Started -= YieldToGeneration; }
        }
        finally { _readGate.Release(); }
    }

    private static bool TryValidateSelection(ManagedSplitUpdateReviewRequest request, out GgufFileNaming.SplitPart first)
    {
        first = default;
        return ModelDownloadProvenanceManifestStore.IsSafeFileName(request.FileName)
        && GgufFileNaming.TryParseSplitPart(request.FileName, out first)
        && first.Index == 1 && first.Total == request.PartCount && first.Total is >= 2 and <= 120
        && ModelDiscoveryIdentity.IsSafeRepoId(request.RepoId)
        && ModelRevisionIdentity.Normalize(request.InstalledRevision) is { } revision && revision == request.InstalledRevision
        && request.InstalledTotalBytes <= MaximumReviewBytes
        && CandidateUtilityReviewedPublisherPin.IsCanonical(request.FirstPartSha256, request.InstalledTotalBytes)
        && ModelDiscoveryIdentity.IsSafeKey(request.InstalledSetFingerprint)
        && request.InstalledLicense is not null && ModelLicenseReviewRules.IsConservativePermissiveSpdx(request.InstalledLicense);
    }

    private static bool MatchesSelection(ManagedSplitUpdateReviewRequest request, ManagedSplitSetAdmission.ReviewSnapshot? local) =>
        local is not null && local.RepoId == request.RepoId && local.Revision == request.InstalledRevision
        && local.License == request.InstalledLicense && local.Parts.Length == request.PartCount
        && local.Parts[0].FileName == request.FileName && local.Parts[0].Sha256 == request.FirstPartSha256
        && local.Parts.Sum(part => part.Size) == request.InstalledTotalBytes
        && local.Fingerprint() == request.InstalledSetFingerprint;

    private static ManagedSplitUpdateReview Compare(ManagedSplitUpdateReviewRequest request, string stem,
        string folder, ManagedSplitSetAdmission.ReviewSnapshot local, ModelDownloadPlan plan)
    {
        ManagedSplitUpdateReview Refuse(string status) => new(request, status);
        if (!plan.TextWeightsOnly || !plan.Complete || plan.Projector is not null || plan.RepoId != local.RepoId
            || plan.Directory != folder || plan.SetName != stem || plan.PartCount != local.Parts.Length
            || plan.Parts.Count != local.Parts.Length)
            return Refuse("publisher_layout_unavailable");
        if (ModelRevisionIdentity.Normalize(plan.Revision) is not { } revision || revision != plan.Revision
            || plan.TextWeightsPublisherDeclaredLicense is not { } license
            || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(license))
            return Refuse("publisher_unavailable");
        long total = 0;
        int changed = 0;
        for (int i = 0; i < local.Parts.Length; ++i)
        {
            ModelDownloadPlanFile part = plan.Parts[i];
            var prior = local.Parts[i];
            if (part.Index != i + 1 || part.FileName != prior.FileName || part.RepoFilePath != prior.PublisherPath)
                return Refuse("publisher_layout_unavailable");
            if (!CandidateUtilityReviewedPublisherPin.IsCanonical(part.Sha256, part.SizeBytes)
                || part.DownloadUrl != ModelDiscoveryIdentity.PinnedUrl(local.RepoId, revision, prior.PublisherPath)
                || part.SizeBytes > long.MaxValue - total
                || (part.Sha256 == prior.Sha256 && part.SizeBytes != prior.Size))
                return Refuse("publisher_unavailable");
            total += part.SizeBytes;
            if (part.Sha256 != prior.Sha256) ++changed;
        }
        // A supposedly immutable revision cannot change its declared bytes or license.
        if (revision == local.Revision && (changed != 0 || license != local.License))
            return Refuse("publisher_unavailable");
        return new(request, changed == 0 ? "unchanged" : "changed", revision, license, total, changed);
    }
}
