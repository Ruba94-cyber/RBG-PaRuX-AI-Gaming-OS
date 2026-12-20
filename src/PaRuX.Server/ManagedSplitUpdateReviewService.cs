using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Explicit owner-only metadata comparison. Uses the same held local shards
/// and exact anonymous publisher planning as the managed text lane, but has no write or install path.</summary>
internal sealed class ManagedSplitUpdateReviewService(
    string managedDirectory, InternetSettingsService internet,
    Func<string, string, string, int, RuntimeDependencyInternetAdmission, CancellationToken, Task<ModelDownloadPlan>> readPublisher,
    Func<bool> gamingActive)
{
    internal const string Route = "/api/v1/updates/models/review-split";
    private const long MaximumReviewBytes = 512L << 30;
    private readonly SemaphoreSlim _readGate = new(1, 1);

    internal async Task<ManagedSplitUpdateReview> ReadAsync(ManagedSplitUpdateReviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ManagedSplitUpdateReview Refuse(string status) => new(request, status);
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(request.FileName)
            || !GgufFileNaming.TryParseSplitPart(request.FileName, out var first)
            || first.Index != 1 || first.Total != request.PartCount || first.Total is < 2 or > 120
            || !ModelDiscoveryIdentity.IsSafeRepoId(request.RepoId)
            || ModelRevisionIdentity.Normalize(request.InstalledRevision) is not { } expectedRevision
            || expectedRevision != request.InstalledRevision || request.InstalledTotalBytes > MaximumReviewBytes
            || !CandidateUtilityReviewedPublisherPin.IsCanonical(request.FirstPartSha256, request.InstalledTotalBytes)
            || !ModelDiscoveryIdentity.IsSafeKey(request.InstalledSetFingerprint)
            || request.InstalledLicense is null || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(request.InstalledLicense))
            return Refuse("selection_unavailable");

        if (gamingActive()) return Refuse("gaming");
        RuntimeDependencyInternetAdmission? epoch = RuntimeDependencyInternetAdmission.Capture(internet);
        if (epoch is null) return Refuse("internet_unavailable");
        if (!_readGate.Wait(0, cancellationToken)) return Refuse("busy");
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, epoch.Epoch);
            budget.CancelAfter(TimeSpan.FromMinutes(4));
            using var gaming = new GamingHardOffWatch(gamingActive, budget.Token);
            CancellationToken ct = gaming.Token;
            try
            {
                string path = Path.Combine(managedDirectory, request.FileName);
                ManagedModelUpdateInstallJobService.RequireOrdinaryLocalModelPath(path);
                if (!epoch.IsCurrent) return Refuse("internet_unavailable");
                var opened = await ManagedSplitSetAdmission.OpenAsync(managedDirectory, path, ct,
                    maximumAggregateBytes: MaximumReviewBytes,
                    beforeHash: admission => MatchesSelection(request, admission.CaptureUpdateReview(ct))).ConfigureAwait(false);
                using ManagedSplitSetAdmission? held = opened.Admission;
                var local = held?.CaptureUpdateReview(ct);
                if (local is null || !MatchesSelection(request, local))
                    return Refuse("selection_unavailable");

                string firstPath = local.Parts[0].PublisherPath;
                string folder = firstPath[..Math.Max(0, firstPath.LastIndexOf('/'))];
                ct.ThrowIfCancellationRequested();
                if (gamingActive()) return Refuse("gaming");
                ModelDownloadPlan publisher = await readPublisher(local.RepoId, first.SetKey, folder,
                    local.Parts.Length, epoch, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!epoch.IsCurrent) return Refuse("internet_unavailable");
                if (gamingActive()) return Refuse("gaming");
                if (held!.CaptureUpdateReview(ct) is not { } current || current.RepoId != local.RepoId
                    || current.Revision != local.Revision || current.License != local.License
                    || !current.Parts.SequenceEqual(local.Parts))
                    return Refuse("selection_unavailable");

                return epoch.Start(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return gamingActive() ? Refuse("gaming") : Compare(request, first.SetKey, folder, local, publisher);
                });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return Refuse(gaming.Triggered || gamingActive() ? "gaming" : !epoch.IsCurrent ? "internet_unavailable" : "publisher_unavailable"); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or HttpRequestException or System.Text.Json.JsonException or OverflowException)
            { return Refuse(!epoch.IsCurrent ? "internet_unavailable" : "publisher_unavailable"); }
        }
        finally { _readGate.Release(); }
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
