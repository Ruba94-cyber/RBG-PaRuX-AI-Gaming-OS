using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    // Response handling has no dependency on the desktop Core bootstrap.
    // The portable contract tests link this exact production implementation.
    public sealed partial class BackupClient
    {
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
