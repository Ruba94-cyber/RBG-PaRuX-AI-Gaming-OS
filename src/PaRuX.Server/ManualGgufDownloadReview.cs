using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

public sealed partial class ModelDownloadService
{
    private const int ManualReviewLimit = 32;
    private static readonly TimeSpan ManualReviewLifetime = TimeSpan.FromMinutes(10);
    private const int ManualListingByteLimit = 4 * 1024 * 1024;
    internal TimeSpan ManualPublicListingDeadline { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeProvider ManualReviewClock { get; init; } = TimeProvider.System;
    private const string ManualReviewExpired = "The exact GGUF review is no longer available. Review the current plan again.";
    private const string ManualListingUnavailable = "Current public publisher metadata could not be verified.";

    private readonly object _manualReviewGate = new();
    private readonly Dictionary<Guid, ManualReview> _manualGgufReviews = new();

    private sealed record ManualPublisherLicense(string? Declared, string? Name, string? Link);
    private sealed record ManualReview(Guid Id, string PlanIdentity, string SetName, string Directory, string Quantization,
        int PartCount, ManualPublisherLicense Terms, DateTime ObservedUtc, long ObservedTimestamp,
        RuntimeDependencyInternetAdmission Internet);

    internal async Task<ManualGgufDownloadReview> ReviewManualGgufDownloadAsync(string repoId, string? quantization,
        string? set, string? directory, int? partCount, RuntimeDependencyInternetAdmission internet, CancellationToken ct)
    {
        (ModelDownloadPlan plan, ManualPublisherLicense? terms) = await ReadDownloadPlanObservationAsync(
            repoId, quantization, ct, set, directory, partCount, internet, strictManual: true).ConfigureAwait(false);
        var files = plan.Parts.Concat(plan.Projector is { } projector ? [projector] : Array.Empty<ModelDownloadPlanFile>()).ToList();
        if (terms is null || !plan.Complete || !ModelRevisionIdentity.IsValid(plan.Revision) || files.Count is < 1 or > 121
            || files.Any(file => !ModelDownloadProvenanceManifestStore.IsSafeFileName(file.FileName)
                || file.SizeBytes <= 0 || file.SizeBytes > _maximumSingleDownloadBytes
                || !VerifiedDownload.IsValidSha256(file.Sha256))
            || files.Select(file => file.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidDataException("This publisher listing could not establish one complete exact GGUF review.");
        _ = SnapshotExpectedPublisherPins(files.Select(file => new RecommendedModelPublisherFile
            { Path = file.RepoFilePath, SizeBytes = file.SizeBytes, Sha256 = file.Sha256! }).ToList());

        var review = new ManualReview(Guid.NewGuid(), CreatePlanDownloadKey(plan, files),
            plan.SetName, plan.Directory, plan.Quantization, plan.PartCount, terms, DateTime.UtcNow, ManualReviewClock.GetTimestamp(), internet);
        lock (_manualReviewGate)
        {
            foreach (Guid expired in _manualGgufReviews.Where(item => !IsReviewCurrent(item.Value)).Select(item => item.Key).ToArray())
                _manualGgufReviews.Remove(expired);
            if (_manualGgufReviews.Count >= ManualReviewLimit)
                _manualGgufReviews.Remove(_manualGgufReviews.MinBy(item => item.Value.ObservedTimestamp).Key);
            StartPlanOperation(internet, () => _manualGgufReviews[review.Id] = review, ct);
        }

        return new ManualGgufDownloadReview(review.Id, plan, review.ObservedUtc, terms.Declared, terms.Name, terms.Link);
    }

    internal async Task<ManualGgufDownloadReceipt> StartExactManualGgufDownloadAsync(ModelDownloadPlanRequest request, CancellationToken ct)
    {
        if (request.ManualReviewId is not { } id || id == Guid.Empty)
            throw new InvalidDataException("An exact GGUF review is required.");
        ManualReview review;
        lock (_manualReviewGate)
        {
            if (!_manualGgufReviews.Remove(id, out ManualReview? saved) || !IsReviewCurrent(saved))
                throw new InvalidOperationException(ManualReviewExpired);
            review = saved;
        }
        if (request.ExpectedPublisherFiles is not { Count: > 0 })
            throw new InvalidDataException("The reviewed publisher file inventory is required.");
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, review.Internet.Epoch);
        try
        {
            var jobs = await StartModelDownloadPlanAsync(request.RepoId, request.Quantization, request.LicenseEvidence,
                admission.Token, request.SetName, request.Revision, request.Directory, request.PartCount,
                request.ExpectedPublisherFiles, review.Internet, review).ConfigureAwait(false);
            return new ManualGgufDownloadReceipt(review.Id, jobs);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !review.Internet.IsCurrent)
        { throw new InvalidOperationException(ManualReviewExpired); }
    }

    private bool IsReviewCurrent(ManualReview review) =>
        ManualReviewClock.GetElapsedTime(review.ObservedTimestamp) <= ManualReviewLifetime && review.Internet.IsCurrent;

    private void CheckManualReviewAtDispatch(ManualReview? review)
    {
        if (review is not null && !IsReviewCurrent(review))
            throw new InvalidOperationException(ManualReviewExpired);
    }

    private ModelDownloadLicenseEvidence MatchManualReview(
        ManualReview review, ModelDownloadPlan plan, IReadOnlyList<ModelDownloadPlanFile> files,
        ManualPublisherLicense? currentTerms, ModelDownloadLicenseEvidence? evidence)
    {
        if (!IsReviewCurrent(review))
            throw new InvalidOperationException(ManualReviewExpired);
        if (!string.Equals(review.PlanIdentity, CreatePlanDownloadKey(plan, files), StringComparison.Ordinal)
            || currentTerms != review.Terms || plan.PartCount != review.PartCount
            || !string.Equals(plan.SetName, review.SetName, StringComparison.Ordinal)
            || !string.Equals(plan.Directory, review.Directory, StringComparison.Ordinal)
            || !string.Equals(plan.Quantization, review.Quantization, StringComparison.Ordinal))
            throw new InvalidDataException("The publisher file set or licence observation changed after review. Nothing was downloaded.");

        ModelDownloadLicenseEvidence captured = ValidateLicenseEvidence(evidence)
            ?? throw new InvalidDataException("The reviewed publisher licence observation is required.");
        if (captured.MetadataObservedUtc != review.ObservedUtc
            || !string.Equals(captured.MetadataStatus, ModelLicenseReviewRules.GetMetadataStatus(review.Terms.Declared, metadataRetrieved: true), StringComparison.Ordinal)
            || !string.Equals(captured.PublisherDeclaredLicense, review.Terms.Declared, StringComparison.Ordinal)
            || captured.ReviewAcknowledgedUtc is { } acknowledged && acknowledged < review.ObservedUtc)
            throw new InvalidDataException("The licence acknowledgement does not match the reviewed publisher observation.");
        return captured;
    }

    // Exact review uses one bounded, anonymous observation of the public publisher listing.
    // Unknown fields do not affect admission. Aliases of decision-bearing fields are refused.
    private static async Task<HfModelDetail> ReadStrictManualListingAsync(Stream stream, CancellationToken ct,
        bool requireUngated = false)
    {
        using var bounded = new BoundedReadStream(stream, ManualListingByteLimit);
        try
        {
            using JsonDocument document = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false }, ct).ConfigureAwait(false);
            JsonElement root = document.RootElement;
            RequireCanonicalMetadata(root, requireUngated
                ? ["id", "sha", "private", "disabled", "gated", "pipeline_tag", "tags", "cardData", "siblings"]
                : ["id", "sha", "private", "disabled", "cardData", "siblings"]);
            if (requireUngated && (!root.TryGetProperty("gated", out JsonElement gated)
                || gated.ValueKind != JsonValueKind.False || !root.TryGetProperty("private", out JsonElement isPrivate)
                || isPrivate.ValueKind != JsonValueKind.False))
                throw new InvalidDataException(ManualListingUnavailable);
            foreach (string flag in new[] { "private", "disabled" })
                if (root.TryGetProperty(flag, out JsonElement value) && value.ValueKind != JsonValueKind.False)
                    throw new InvalidDataException(ManualListingUnavailable);
            if (root.TryGetProperty("cardData", out JsonElement card) && card.ValueKind != JsonValueKind.Null)
                RequireCanonicalMetadata(card, ["license", "license_name", "license_link"]);
            if (!root.TryGetProperty("siblings", out JsonElement siblings) || siblings.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException(ManualListingUnavailable);
            foreach (JsonElement sibling in siblings.EnumerateArray())
            {
                RequireCanonicalMetadata(sibling, ["rfilename", "size", "lfs"]);
                if (sibling.TryGetProperty("lfs", out JsonElement lfs) && lfs.ValueKind != JsonValueKind.Null)
                    RequireCanonicalMetadata(lfs, ["size", "sha256", "oid"]);
            }
            return root.Deserialize<HfModelDetail>(JsonOptions) ?? throw new InvalidDataException(ManualListingUnavailable);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
        { throw new InvalidDataException(ManualListingUnavailable); }
    }

    private static void RequireCanonicalMetadata(JsonElement node, IReadOnlyList<string> canonical)
    {
        if (node.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(ManualListingUnavailable);
        foreach (JsonProperty property in node.EnumerateObject())
            if (canonical.Any(name => !string.Equals(name, property.Name, StringComparison.Ordinal)
                && string.Equals(name, property.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(ManualListingUnavailable);
    }

    private static ManualPublisherLicense ReadManualPublisherTerms(HfCardDataForModel? card)
    {
        if (card is null) return new(null, null, null);
        string? declared;
        if (card.License.ValueKind == JsonValueKind.Array)
        {
            if (card.License.GetArrayLength() is < 1 or > 8)
                throw new InvalidDataException(ManualListingUnavailable);
            declared = string.Join(", ", card.License.EnumerateArray().Select(value =>
                ReadText(value, required: true) ?? throw new InvalidDataException(ManualListingUnavailable)));
        }
        else declared = ReadText(card.License);
        if (declared is { Length: > 200 }) throw new InvalidDataException(ManualListingUnavailable);
        return new(declared, ReadText(card.LicenseName, maximum: 200), ReadText(card.LicenseLink, maximum: 512));

        static string? ReadText(JsonElement value, bool required = false, int maximum = 200)
        {
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null && !required) return null;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text
                || text.Length > maximum || text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                throw new InvalidDataException(ManualListingUnavailable);
            try
            {
                string normalized = text.Trim().Normalize(NormalizationForm.FormC);
                if (normalized.Length > 0 && normalized.Length <= maximum && (!required || !normalized.Contains(',')))
                    return normalized;
            }
            catch (ArgumentException) { }
            throw new InvalidDataException(ManualListingUnavailable);
        }
    }
}
