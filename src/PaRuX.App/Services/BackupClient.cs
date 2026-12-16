using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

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
        public async Task<int> ClearSafetySnapshotsAsync(CancellationToken ct)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Delete, bootstrap.Endpoint.TrimEnd('/') + "/api/v1/backup/safety-snapshots");
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            return await SendSnapshotDeletionForReceiptAsync(Http, request, ct).ConfigureAwait(false);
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
