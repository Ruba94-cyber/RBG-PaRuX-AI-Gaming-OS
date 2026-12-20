using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The exact file and licence observation displayed by a Candidate download card.</summary>
internal sealed record ReviewedCandidateCardTransfer(string Key, string RepoId, string ManagedFileName,
    string PinnedUrl, bool PublicUngatedVerified, ModelSuggestionFile File)
{
    internal static ReviewedCandidateCardTransfer? Capture(
        ModelDiscoveryCatalog? catalog, ModelDiscoveryCandidate selected, string managedFileName, DateTime nowUtc)
    {
        if (catalog is null || ModelRevisionIdentity.Normalize(selected.Revision) != selected.Revision
            || selected.Revision is null || selected.DeclaredSha256 is not { } sha || selected.DeclaredSizeBytes is not long size
            || selected.Lifecycle != "Candidate" || selected.Disposition != "active" || selected.IgnoredUtc is not null
            || !CandidateUtilityReviewedPublisherPin.IsCanonical(selected.Key, 1)
            || !CandidateUtilityReviewedPublisherPin.IsCanonical(sha, size)
            || selected.RepoFilePath.Split('/')[^1] != managedFileName)
            return null;
        var rows = catalog.Candidates.Where(item => item.Key == selected.Key).Take(2).ToArray();
        if (rows is not [var current] || !ReferenceEquals(current, selected)
            || ModelDiscoveryObservation.CandidateMetadataUtc(catalog, current, nowUtc) is not DateTime observed)
            return null;
        return new(selected.Key, selected.RepoId, managedFileName, selected.PinnedUrl, selected.PublicUngatedVerified,
            new(selected.RepoFilePath, selected.Revision, new(sha, size), selected.DeclaredLicense, observed));
    }

    internal string? ReadReceipt(ModelDownloadStatus? receipt)
    {
        if (receipt is null || !Guid.TryParseExact(receipt.Id, "N", out Guid id) || id == Guid.Empty
            || receipt.Id != id.ToString("N") || (receipt.Status is not ("failed" or "cancelled") && receipt.Sha256 != File.Pin.Sha256))
            return null;
        return File.ReadReceipt(receipt, ManagedFileName);
    }

    private static readonly JsonSerializerOptions ReceiptJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };

    internal static async Task<ModelDownloadStatus> ReadReplyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const string message = "Core did not confirm the reviewed Candidate transfer.";
        InvalidDataException Unconfirmed() => new(message);
        using var document = await CandidateManualChatReview.ReadWholeReviewedReplyAsync<JsonDocument>(response,
            16 * 1024, message, ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw Unconfirmed();
        // Missing "status" cannot silently acquire ModelDownloadStatus's queued default.
        foreach (var name in new[] { "id", "status", "fileName", "revision", "totalBytes", "bytesDownloaded", "sha256", "verificationStatus" })
        {
            if (!root.TryGetProperty(name, out _) || root.EnumerateObject().Count(property =>
                string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) != 1)
                throw Unconfirmed();
        }
        ct.ThrowIfCancellationRequested();
        return root.Deserialize<ModelDownloadStatus>(ReceiptJson) ?? throw Unconfirmed();
    }
}
