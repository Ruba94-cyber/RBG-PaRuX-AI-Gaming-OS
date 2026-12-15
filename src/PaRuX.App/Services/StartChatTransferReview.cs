using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Exact existing transfer of one reviewed Standard GGUF. Not installed-file or launch evidence.</summary>
internal sealed record StartChatTransferReview(string Id, string FileName, string Revision,
    string Sha256, long TotalBytes, DateTime CreatedUtc)
{
    internal static ModelDownloadStatus? Find(RecommendedModel? offer, IReadOnlyList<ModelDownloadStatus> jobs)
    {
        if (offer is not { SourceKind: "discovered", ContentProfileId: ModelContentProfileIds.Standard,
                PublicUngatedVerified: true, IsGated: false, ProviderFiles: { Count: 1 } files,
                ProviderRevision: { } revision }
            || !ModelRevisionIdentity.IsValid(revision)
            || files[0] is not { Path: { } path, SizeBytes: > 0, Sha256: { Length: 64 } digest }
            || !digest.All(char.IsAsciiHexDigit) || path.Contains('\\') || path.Contains(':'))
            return null;
        string name = path.Split('/')[^1];
        if (name.Length is <= 5 or > 240 || name != name.Trim() || !name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            || name.Any(char.IsControl)) return null;

        // Never choose one row by its index/date when an aliased or duplicate
        // in-flight job can change which transfer the action would open.
        var relevant = jobs.Where(job => string.Equals(job.FileName, name, StringComparison.OrdinalIgnoreCase)
            && job.Status is "queued" or "downloading" or "retrying" or "paused" or "failed").Take(2).ToArray();
        if (relevant.Length != 1) return null;
        ModelDownloadStatus job = relevant[0];
        return job.FileName == name && job.CreatedUtc.Kind == DateTimeKind.Utc && job.CreatedUtc > DateTime.UnixEpoch
            && Guid.TryParseExact(job.Id, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == job.Id
            && jobs.Count(item => item.Id == job.Id) == 1
            && job.Revision == revision && string.Equals(job.Sha256, digest, StringComparison.OrdinalIgnoreCase)
            && job.TotalBytes == files[0].SizeBytes && job.BytesDownloaded >= 0 && job.BytesDownloaded <= job.TotalBytes
            ? job : null;
    }

    internal static StartChatTransferReview From(ModelDownloadStatus job) =>
        new(job.Id, job.FileName, job.Revision!, job.Sha256!.ToLowerInvariant(), job.TotalBytes, job.CreatedUtc);

    internal bool Matches(ModelDownloadStatus job) => this == From(job);

    internal static StartChatTransferState State(ModelDownloadStatus? job) => job?.Status switch
    {
        "queued" => StartChatTransferState.Queued,
        "downloading" => StartChatTransferState.Downloading,
        "retrying" => StartChatTransferState.Retrying,
        "paused" => StartChatTransferState.Paused,
        "failed" => StartChatTransferState.Failed,
        _ => StartChatTransferState.None
    };
}
