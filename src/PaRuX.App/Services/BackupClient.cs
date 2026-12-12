using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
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
    public sealed class BackupClient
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
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Backup export failed (" + (int)response.StatusCode + "): " + detail);
            }
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Deletes the automatic pre-restore safety snapshots. Returns how many were removed.</summary>
        public async Task<int> ClearSafetySnapshotsAsync(CancellationToken ct)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Delete, bootstrap.Endpoint.TrimEnd('/') + "/api/v1/backup/safety-snapshots");
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Clearing safety snapshots failed (" + (int)response.StatusCode + "): " + detail);
            }
            System.Text.Json.JsonElement body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: ct).ConfigureAwait(false);
            return body.TryGetProperty("removed", out System.Text.Json.JsonElement removed) ? removed.GetInt32() : 0;
        }

        /// <summary>Uploads a backup archive and restores it. Destructive on the server/desktop
        /// side - Core validates the complete archive and the optional Execution Profiles sidecar
        /// before applying the existing atomic per-store swaps.</summary>
        public async Task<BackupImportResult> ImportAsync(byte[] zipBytes, CancellationToken ct, bool allowIncompleteRollbackSnapshot = false) =>
            (await ImportWithReceiptAsync(zipBytes, ct, allowIncompleteRollbackSnapshot).ConfigureAwait(false)).Result;

        internal async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> ImportWithReceiptAsync(
            byte[] zipBytes, CancellationToken ct, bool allowIncompleteRollbackSnapshot = false)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, bootstrap.Endpoint.TrimEnd('/') + "/api/v2/backup/import"
                + (allowIncompleteRollbackSnapshot ? "?allowIncompleteRollbackSnapshot=true" : string.Empty));
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            request.Content = new ByteArrayContent(zipBytes);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
            return await SendImportForReceiptAsync(Http, request, ct).ConfigureAwait(false);
        }

        internal static async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> SendImportForReceiptAsync(
            HttpMessageInvoker transport, HttpRequestMessage request, CancellationToken ct)
        {
            // Cancellation before dispatch is not a lost receipt. Once a send has
            // started, transport and body-read failures cannot prove no mutation.
            ct.ThrowIfCancellationRequested();
            System.Net.HttpStatusCode status;
            bool success;
            string body;
            try
            {
                using HttpResponseMessage response = await transport.SendAsync(request, ct).ConfigureAwait(false);
                status = response.StatusCode;
                success = response.IsSuccessStatusCode;
                body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Transport diagnostics may contain local paths or response data.
                throw new BackupRestoreUnconfirmedException();
            }

            if (status == System.Net.HttpStatusCode.Conflict
                && BackupImportResponsePolicy.ReadIncompleteSnapshot(body) is { } refusal)
                throw new IncompleteRollbackSnapshotException(refusal.Error, refusal.UnsnapshottableStores);

            if (status == System.Net.HttpStatusCode.InternalServerError)
                throw new BackupRestoreServerFailureException(body);
            if (!success)
            {
                // Only known rejection statuses may produce a rejection message. Raw
                // reply text is neither a safe diagnostic nor a rollback receipt.
                string? rejection = status switch
                {
                    System.Net.HttpStatusCode.BadRequest => "Core rejected the backup archive. Check the file and available disk space.",
                    System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                        "Core refused access to backup restore. Backup restore is available to the desktop owner only.",
                    System.Net.HttpStatusCode.RequestEntityTooLarge =>
                        "Core refused the backup archive because it exceeds the upload limit.",
                    _ => null
                };
                if (rejection is null) throw new BackupRestoreUnconfirmedException();
                throw new LocalAiException(rejection);
            }

            return BackupImportResponsePolicy.ReadSuccessEvidence(body) ?? throw new BackupRestoreUnconfirmedException();
        }
    }

    /// <summary>The request may have reached Core, but completion was not confirmed.</summary>
    internal sealed class BackupRestoreUnconfirmedException : LocalAiException
    {
        internal BackupRestoreUnconfirmedException() : base("Restore completion could not be confirmed.") { }
    }

    /// <summary>Core returned a server error, which may contain a reported rollback outcome.</summary>
    internal sealed class BackupRestoreServerFailureException : LocalAiException
    {
        internal string? ErrorEnvelope { get; }

        internal BackupRestoreServerFailureException(string envelope) : base("Core did not confirm the restore.")
        {
            ErrorEnvelope = envelope.Length <= 32_768 ? envelope : null;
        }
    }

    /// <summary>Core refused a restore because some live stores cannot be snapshotted for rollback; nothing was
    /// changed. The user may confirm explicitly and retry with the opt-in.</summary>
    public sealed class IncompleteRollbackSnapshotException : LocalAiException
    {
        public System.Collections.Generic.IReadOnlyList<string> UnsnapshottableStores { get; }

        public IncompleteRollbackSnapshotException(string message, System.Collections.Generic.IReadOnlyList<string> stores) : base(message)
        {
            UnsnapshottableStores = stores;
        }
    }
}
