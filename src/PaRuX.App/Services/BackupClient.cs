using System;
using System.Net.Http;
using System.Collections.Generic;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services
{
    /// <summary>
    /// Talks to PaRuX.Server's Backup &amp; Restore endpoints. Export/import move a whole .zip
    /// archive rather than JSON, so this follows MemoryClient/RagClient's token-header pattern but
    /// with raw byte bodies instead of JsonContent. V2 preserves the legacy archive plus durable
    /// Execution Profiles; format-v1 backups remain import-compatible.
    /// </summary>
    public sealed partial class BackupClient
    {
        public static BackupClient Current { get; } = new BackupClient();

        // Backups are routinely hundreds of MB (context graph, artifacts, history) and Core fully
        // decompresses them to validate before restoring, so two minutes was not enough.
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(30));

        private BackupClient() { }

        /// <summary>Downloads the full backup archive as bytes. The caller is responsible for
        /// writing it to wherever the user picked (see SettingsView.ExportBackup_Click).</summary>
        public async Task<byte[]> ExportAsync(CancellationToken ct)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') + "/api/v2/backup/export");
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            return await SendExportForArchiveAsync(Http, request, ct).ConfigureAwait(false);
        }

        internal async Task<long> ExportToStageAsync(System.IO.Stream destination, CancellationToken ct)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') + "/api/v2/backup/export");
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            return await SendExportToStageAsync(Http, request, destination, ct).ConfigureAwait(false);
        }

        /// <summary>Deletes the automatic pre-restore safety snapshots. Returns how many were removed.</summary>
        internal async Task<int> ClearSafetySnapshotsReviewedAsync(
            WorkflowQueueIdentity core, Func<bool> ownsReview, CancellationToken ct)
        {
            using var client = new HttpClient(CreateReviewedCoreHandler(core, ct))
            {
                Timeout = TimeSpan.FromMinutes(30),
                MaxResponseContentBufferSize = MaximumSnapshotDeletionReceiptBytes
            };
            return await SendReviewedSnapshotDeletionAsync(core, PaRuXServerController.TryReadReviewedCoreIdentity,
                ownsReview, client, ct).ConfigureAwait(false);
        }

        /// <summary>Uploads a backup archive and restores it. Destructive on the server/desktop
        /// side - Core validates the complete archive and the optional Execution Profiles sidecar
        /// before applying the existing atomic per-store swaps.</summary>
        public async Task<BackupImportResult> ImportAsync(byte[] zipBytes, CancellationToken ct, bool allowIncompleteRollbackSnapshot = false) =>
            (await ImportWithReceiptAsync(zipBytes, ct, allowIncompleteRollbackSnapshot).ConfigureAwait(false)).Result;

        internal Task<BackupImportResponsePolicy.RestoreSuccessEvidence> ImportWithReceiptAsync(
            byte[] zipBytes, CancellationToken ct, bool allowIncompleteRollbackSnapshot = false) =>
            ImportWithReceiptAsync(() => new ByteArrayContent(zipBytes), ct, allowIncompleteRollbackSnapshot);

        internal Task<BackupImportResponsePolicy.RestoreSuccessEvidence> ImportWithReceiptAsync(
            BackupRestoreUpload archive, CancellationToken ct, bool allowIncompleteRollbackSnapshot = false) =>
            ImportWithReceiptAsync(archive.CreateContent, ct, allowIncompleteRollbackSnapshot);

        internal async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> ImportReviewedWithReceiptAsync(
            WorkflowQueueIdentity core, BackupRestoreUpload archive, string expectedDigest, Func<bool> ownsReview,
            CancellationToken ct, ReviewedBackupRestoreRisk? reviewedRisk = null)
        {
            if (!ownsReview() || PaRuXServerController.TryReadReviewedCoreIdentity() != core)
                throw new BackupRestoreReviewRetiredException();
            string currentDigest = await archive.ReadDigestAsync(ct);
            if (!ownsReview() || PaRuXServerController.TryReadReviewedCoreIdentity() != core
                || !string.Equals(currentDigest, expectedDigest, StringComparison.Ordinal)
                || (reviewedRisk is not null && reviewedRisk.ArchiveSha256 != expectedDigest))
                throw new BackupRestoreReviewRetiredException();
            using var client = new HttpClient(CreateReviewedCoreHandler(core, ct))
            {
                Timeout = TimeSpan.FromMinutes(30),
                MaxResponseContentBufferSize = MaximumRestoreReceiptBytes
            };
            // Cancelling validation is safe. Once the actual restore starts, do
            // not cancel merely because the Settings view was left.
            ct.ThrowIfCancellationRequested();
            return await SendReviewedImportForReceiptAsync(core, PaRuXServerController.TryReadReviewedCoreIdentity,
                client, () => archive.CreateReviewedContent(expectedDigest), CancellationToken.None,
                reviewedRisk).ConfigureAwait(false);
        }

        private static SocketsHttpHandler CreateReviewedCoreHandler(WorkflowQueueIdentity core, CancellationToken preflight)
        {
            var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            return AttestedLoopbackHttp.CreateHandler(
                endpoint => !preflight.IsCancellationRequested && endpoint.Port == core.Endpoint.Port
                    && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                    ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false);
        }

        internal Task<List<MemoryEntryDto>> ReadReviewedMemoryAsync(WorkflowQueueIdentity core, CancellationToken ct) =>
            ReadReviewedRestoreListAsync<MemoryEntryDto>(core, "/api/v1/memory", ct);

        internal Task<List<RagSourceDto>> ReadReviewedRagSourcesAsync(WorkflowQueueIdentity core, CancellationToken ct) =>
            ReadReviewedRestoreListAsync<RagSourceDto>(core, "/api/v1/rag/sources", ct);

        private static async Task<List<T>> ReadReviewedRestoreListAsync<T>(
            WorkflowQueueIdentity core, string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != core)
                throw new OperationCanceledException("The reviewed Core changed.");
            using var client = new HttpClient(CreateReviewedCoreHandler(core, ct)) { Timeout = TimeSpan.FromSeconds(15) };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(core.Endpoint, path));
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<List<T>>(cancellationToken: ct).ConfigureAwait(false)
                ?? throw new LocalAiException("The reviewed Core returned an empty response.");
        }

        private async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> ImportWithReceiptAsync(
            Func<HttpContent> createContent, CancellationToken ct, bool allowIncompleteRollbackSnapshot)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, bootstrap.Endpoint.TrimEnd('/') + "/api/v2/backup/import"
                + (allowIncompleteRollbackSnapshot ? "?allowIncompleteRollbackSnapshot=true" : string.Empty));
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            request.Content = createContent();
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
            return await SendImportForReceiptAsync(Http, request, ct).ConfigureAwait(false);
        }
    }
}
