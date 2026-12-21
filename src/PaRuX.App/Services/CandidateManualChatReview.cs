using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Explicit Standard manual choice, separate from benchmark or recommendation authority.</summary>
internal static class CandidateManualChatReview
{
    internal static GeneralChatCandidateReview? Eligible(ModelDiscoveryCandidate candidate,
        GeneralChatCandidateReview? stored, DateTime nowUtc)
    {
        if (stored is not { ReviewRequired: false, ReviewAcknowledged: false, ReviewAcknowledgedUtc: null,
                LicenseStatus: ModelLicenseMetadataStatus.Declared, LicenseObservedUtc: { Kind: DateTimeKind.Utc } licenseUtc }
            || nowUtc.Kind != DateTimeKind.Utc || licenseUtc <= DateTime.UnixEpoch || licenseUtc > nowUtc
            || stored.File.CandidateKey != candidate.Key || stored.File.RepoId != candidate.RepoId
            || stored.File.Revision != candidate.Revision || stored.File.RepoFilePath != candidate.RepoFilePath
            || stored.File.Sha256 != candidate.DeclaredSha256 || stored.File.PinnedUrl != candidate.PinnedUrl
            || stored.CandidateObservedUtc != candidate.LastSeenUtc
            || stored.CandidateObservedUtc.Kind != DateTimeKind.Utc || stored.CandidateObservedUtc > nowUtc
            || !GgufFileNaming.IsSinglePrimaryTextWeight(stored.File.LocalFile.FileName)
            || !GgufFileNaming.IsSinglePrimaryTextWeight(candidate.RepoFilePath)
            || CorporateModelImportPolicy.IsFallbackOnlyModelPath(stored.File.LocalFile.FileName)
            || !candidate.PublicUngatedVerified
            || !GeneralChatPublisherPipeline.AllowsGeneralChat(candidate.DeclaredPipelineTag)
            || ModelLaneClassifier.Assign(candidate.RepoId, stored.File.LocalFile.FileName, candidate.DeclaredTags).Lane
                != ModelContentProfileIds.Standard
            || ModelLicenseReviewRules.RequiresReview(candidate.DeclaredLicense, metadataRetrieved: true)
            || !string.Equals(candidate.DeclaredLicense, stored.DeclaredLicense, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.DeclaredLicense, stored.StoredLicense, StringComparison.OrdinalIgnoreCase))
            return null;
        return stored;
    }

    /// <summary>The public publisher digest from the same reviewed receipt, not a new file hash.</summary>
    internal static string? RecordedPublisherChecksum(GeneralChatCandidateReview displayed, GeneralChatCandidateReview? current) =>
        displayed == current && new CandidateUtilityReviewedPublisherPin(displayed.File.Sha256, displayed.File.LocalFile.SizeBytes).IsValid()
            ? displayed.File.Sha256 : null;

    internal static bool Confirms(GeneralChatCandidateReview review, ChatRoutingPreferenceDto? result) =>
        result is { Mode: RouteMode.Manual, Unreadable: false }
        && result.ManualModelFileName == review.File.LocalFile.FileName
        && result.Selector == "parux-manual:" + review.File.LocalFile.FileName;

    private static readonly JsonSerializerOptions IntentWire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal const int MaximumIntentObservationBytes = 512;
    internal const int MaximumIntentWriteReceiptBytes = 2048;

    internal static Task<T> ReadSelectionIntentReplyAsync<T>(HttpResponseMessage response, int maximumBytes,
        CancellationToken ct) where T : class =>
        ReadWholeReviewedReplyAsync<T>(response, maximumBytes, "Core did not confirm the reviewed Chat selection intent.", ct);

    internal static async Task<T> ReadWholeReviewedReplyAsync<T>(HttpResponseMessage response, int maximumBytes,
        string message, CancellationToken ct, HttpStatusCode expectedStatus = HttpStatusCode.OK) where T : class
    {
        InvalidDataException Unconfirmed() => new(message);
        ct.ThrowIfCancellationRequested();
        HttpContent content = response.Content;
        if (response.StatusCode != expectedStatus
            || response.Headers.NonValidated.Contains("Content-Range")
            || response.Headers.NonValidated.Contains("Content-Length")
            || content.Headers.NonValidated.Contains("Content-Range")
            || content.Headers.NonValidated.Contains("Content-Encoding")
            || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw Unconfirmed();

        long? expectedBytes = null;
        if (content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
        {
            if (lengths.Count != 1
                || !long.TryParse(lengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long declared)
                || declared <= 0 || declared > maximumBytes) throw Unconfirmed();
            expectedBytes = declared;
        }

        using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] bytes = new byte[maximumBytes + 1];
        int actual = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (actual == 0 || actual > maximumBytes || (expectedBytes is long length && actual != length))
            throw Unconfirmed();
        T result = JsonSerializer.Deserialize<T>(bytes.AsSpan(0, actual), IntentWire) ?? throw Unconfirmed();
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal static async Task<bool> ReadGuidedQuotaRefusalAsync(HttpResponseMessage response, string revision,
        Guid requestId, CancellationToken ct)
    {
        GuidedTextWeightsQuotaRefusal refusal =
            await ReadWholeReviewedReplyAsync<GuidedTextWeightsQuotaRefusal>(
                response, 512, "Core did not return a whole guided quota refusal.", ct,
                System.Net.HttpStatusCode.UnprocessableEntity).ConfigureAwait(false);
        return requestId != Guid.Empty && refusal.RequestId == requestId
            && ModelRevisionIdentity.Normalize(revision) == revision && refusal.Revision == revision
            && refusal.Code == GuidedTextWeightsQuotaRefusal.QuotaExceeded;
    }

    internal const int MaximumFileCheckResponseBytes = 128;

    internal static async Task<string> ReadFileCheckReplyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // These are fixed refusals, not file evidence, and require no body.
        if (response.StatusCode == HttpStatusCode.Conflict) return "gaming";
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return "busy";
        HttpContent content = response.Content;
        if (response.StatusCode != HttpStatusCode.OK
            || response.Headers.NonValidated.Contains("Content-Range")
            || response.Headers.NonValidated.Contains("Content-Length")
            || content.Headers.NonValidated.Contains("Content-Range")
            || content.Headers.NonValidated.Contains("Content-Encoding")
            || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return "unavailable";

        long? expectedBytes = null;
        if (content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
        {
            if (lengths.Count != 1
                || !long.TryParse(lengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long declared)
                || declared is <= 0 or > MaximumFileCheckResponseBytes) return "unavailable";
            expectedBytes = declared;
        }
        try
        {
            using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] bytes = new byte[MaximumFileCheckResponseBytes + 1];
            int actual = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (actual is 0 or > MaximumFileCheckResponseBytes || (expectedBytes is long length && actual != length))
                return "unavailable";
            using var document = JsonDocument.Parse(bytes.AsMemory(0, actual), new JsonDocumentOptions { MaxDepth = 2 });
            return ReadFileCheckStatus(document.RootElement);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return "unavailable";
        }
    }

    internal static string ReadFileCheckStatus(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object) return "unavailable";
        var fields = response.EnumerateObject();
        if (!fields.MoveNext() || fields.Current.Name != "status" || fields.Current.Value.ValueKind != JsonValueKind.String)
            return "unavailable";
        string? status = fields.Current.Value.GetString();
        return !fields.MoveNext() && status is "matched" or "mismatch" or "timed_out"
            ? status : "unavailable";
    }
}
