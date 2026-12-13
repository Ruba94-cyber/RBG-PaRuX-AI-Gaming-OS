using System;
using System.IO;
using System.Net;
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
            // HttpClient's built-in timeout stops at the headers with
            // ResponseHeadersRead. Keep its original budget through the receipt.
            HttpClient? client = transport as HttpClient;
            using var deadline = client is not null && client.Timeout != Timeout.InfiniteTimeSpan
                ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            if (deadline is not null) deadline.CancelAfter(client!.Timeout);
            CancellationToken requestToken = deadline?.Token ?? ct;

            HttpStatusCode status;
            string body = string.Empty;
            try
            {
                using HttpResponseMessage response = await (client is null
                    ? transport.SendAsync(request, requestToken)
                    : client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken)).ConfigureAwait(false);
                requestToken.ThrowIfCancellationRequested();
                status = response.StatusCode;
                if (status is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.InternalServerError)
                {
                    long byteLimit = Math.Min(MaximumRestoreReceiptBytes, client?.MaxResponseContentBufferSize ?? long.MaxValue);
                    body = await ReadBoundedReceiptAsync(response.Content, byteLimit, requestToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Transport diagnostics may contain local paths or response data.
                throw new BackupRestoreUnconfirmedException();
            }

            if (status == HttpStatusCode.Conflict
                && BackupImportResponsePolicy.ReadIncompleteSnapshot(body) is { } refusal)
                throw new IncompleteRollbackSnapshotException(refusal.Error, refusal.UnsnapshottableStores);

            if (status == HttpStatusCode.InternalServerError)
                throw new BackupRestoreServerFailureException(body);
            if (status != HttpStatusCode.OK)
            {
                // Only known rejection statuses may produce a rejection message. Raw
                // reply text is neither a safe diagnostic nor a rollback receipt.
                string? rejection = status switch
                {
                    HttpStatusCode.BadRequest => "Core rejected the backup archive. Check the file and available disk space.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        "Core refused access to backup restore. Backup restore is available to the desktop owner only.",
                    HttpStatusCode.RequestEntityTooLarge =>
                        "Core refused the backup archive because it exceeds the upload limit.",
                    _ => null
                };
                if (rejection is null) throw new BackupRestoreUnconfirmedException();
                throw new LocalAiException(rejection);
            }

            return BackupImportResponsePolicy.ReadSuccessEvidence(body) ?? throw new BackupRestoreUnconfirmedException();
        }

        // Preserve the character bound after decoding, with enough space for
        // four bytes per character and a BOM. Enforce actual streamed bytes,
        // not just a declared length, before materializing response text.
        internal const int MaximumRestoreReceiptBytes = BackupImportResponsePolicy.MaximumResponseCharacters * 4 + 4;

        private static async Task<string> ReadBoundedReceiptAsync(HttpContent content, long byteLimit, CancellationToken ct)
        {
            if (content.Headers.ContentLength is long advertised && advertised > byteLimit)
                throw new BackupRestoreUnconfirmedException();
            try
            {
                await content.LoadIntoBufferAsync(byteLimit, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string receipt = await content.ReadAsStringAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return receipt;
            }
            catch (InvalidOperationException) // For example, an invalid declared character encoding.
            {
                throw new BackupRestoreUnconfirmedException();
            }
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
            ErrorEnvelope = envelope.Length <= BackupImportResponsePolicy.MaximumResponseCharacters ? envelope : null;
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
