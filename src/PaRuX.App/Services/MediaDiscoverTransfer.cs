using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Discover is not the transfer manager. Only one exact publisher-matching
/// status can drive its card; a receipt is not present-day file or runtime evidence.</summary>
internal static class MediaDiscoverTransfer
{
    internal sealed record Observation(ModelDownloadStatus? Job, bool Unavailable)
    {
        internal bool Authorizes(ModelDownloadStatus? displayed) =>
            !Unavailable && Job is not null && ReferenceEquals(Job, displayed);
    }

    internal static Observation Observe(RecommendedCheckpoint offer, IEnumerable<ModelDownloadStatus> jobs)
    {
        if (string.IsNullOrWhiteSpace(offer.FileName)) return new(null, true);
        ModelDownloadStatus[] sameName = jobs.Where(job =>
            string.Equals(job.FileName, offer.FileName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        // No transfer witness does not prevent the existing current publisher review.
        if (sameName.Length == 0) return new(null, false);
        if (sameName.Length != 1 || offer.Revision is not { } rev || !ModelRevisionIdentity.IsValid(rev)
            || offer.Sha256 is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigit)
            || offer.EstimatedSizeBytes <= 0) return new(null, true);

        ModelDownloadStatus job = sameName[0];
        if (!Guid.TryParseExact(job.Id, "N", out Guid id) || id == Guid.Empty || job.Id != id.ToString("N") || !string.Equals(job.FileName, offer.FileName, StringComparison.Ordinal)
            || !string.Equals(job.Revision, rev, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(job.Sha256, sha, StringComparison.OrdinalIgnoreCase)
            || job.TotalBytes != offer.EstimatedSizeBytes || job.BytesDownloaded < 0
            || job.BytesDownloaded > job.TotalBytes
            || jobs.Where(row => string.Equals(row.Id, job.Id, StringComparison.Ordinal)).Take(2).Count() != 1)
            return new(null, true);
        if (job.Status == "completed" && !offer.MatchesVerifiedTransfer(job.Id, job))
            return new(null, true);

        return new(job, false);
    }

    internal sealed record CatalogueTransfer(ModelDownloadStatus Job, string StatusText, bool HasExistingWork);

    internal static CatalogueTransfer? ForCatalogue(RecommendedCheckpoint offer,
        IEnumerable<ModelDownloadStatus> jobs, bool italian)
    {
        if (Observe(offer, jobs).Job is not { } job) return null;
        string Text(string en, string it) => italian ? it : en;
        string? status = job.Status switch
        {
            "queued" => Text("Last transfer status: queued.", "Ultimo stato del trasferimento: in coda."),
            "downloading" => Text("Last transfer status: downloading.", "Ultimo stato del trasferimento: download in corso."),
            "retrying" => Text("Last transfer status: retry pending.", "Ultimo stato del trasferimento: nuovo tentativo in attesa."),
            "paused" => Text("Last transfer status: paused.", "Ultimo stato del trasferimento: in pausa."),
            "failed" => Text("Last transfer status: failed.", "Ultimo stato del trasferimento: non riuscito."),
            "cancelled" => Text("Last transfer status: cancelled.", "Ultimo stato del trasferimento: annullato."),
            "completed" => Text("Verified past transfer. It does not confirm that the checkpoint is installed or active.",
                "Trasferimento precedente verificato. Non conferma che il checkpoint sia installato o attivo."),
            _ => null
        };
        return status is null ? null : new(job, status,
            job.Status is "queued" or "downloading" or "retrying" or "paused");
    }

    // Keep the ordinary Downloads history bounded and retain its ordering.
    // A pinned-media navigation can put its exact existing row first once.
    internal static IEnumerable<ModelDownloadStatus> DownloadsForReview(
        IReadOnlyList<ModelDownloadStatus> jobs, ModelDownloadStatus? reviewed = null)
    {
        const int displayLimit = 30;
        if (reviewed is null || !jobs.Any(job => ReferenceEquals(job, reviewed))
            || jobs.Count(job => job.Id == reviewed.Id) != 1)
            return jobs.OrderByDescending(job => job.CreatedUtc).Take(displayLimit);
        return jobs.Where(job => !ReferenceEquals(job, reviewed)).OrderByDescending(job => job.CreatedUtc)
            .Take(displayLimit - 1).Prepend(reviewed);
    }

    internal static ModelDiscoverPolicy.CardState? Describe(Observation observation, bool italian)
    {
        if (observation.Unavailable)
            return new(italian ? "Trasferimento non confermato" : "Transfer not confirmed",
                italian ? "Apri Immagini e video per controllare il checkpoint, o Download per gestire i trasferimenti."
                    : "Open Image & video to check the checkpoint, or Downloads to manage transfers.",
                ModelDiscoverPolicy.CardAction.Use, null, true);
        if (observation.Job?.Status == "completed")
            return new(italian ? "Trasferimento verificato" : "Verified transfer",
                italian ? "La ricevuta non conferma che il file sia ancora presente o attivo."
                    : "This receipt does not confirm the file is still present or active.",
                ModelDiscoverPolicy.CardAction.Use, null, false);
        return null;
    }
}
