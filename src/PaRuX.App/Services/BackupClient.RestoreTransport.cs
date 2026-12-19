using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    // Response handling has no dependency on the desktop Core bootstrap.
    // The portable contract tests link this exact production implementation.
    public sealed partial class BackupClient
    {
        internal static async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> SendReviewedImportForReceiptAsync(
            WorkflowQueueIdentity core, Func<WorkflowQueueIdentity?> readIdentity, HttpMessageInvoker transport,
            Func<HttpContent> createContent, CancellationToken ct, ReviewedBackupRestoreRisk? reviewedRisk = null)
        {
            ct.ThrowIfCancellationRequested();
            if (readIdentity() != core) throw new BackupRestoreReviewRetiredException();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint,
                reviewedRisk is null ? "/api/v2/backup/import" : ReviewedBackupRestoreRisk.Route));
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            if (reviewedRisk is not null) request.Headers.Add(ReviewedBackupRestoreRisk.HeaderName, reviewedRisk.Encode());
            request.Content = createContent();
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
            if (readIdentity() != core) throw new BackupRestoreReviewRetiredException();
            try { return await SendImportForReceiptAsync(transport, request, ct, reviewedRisk is not null).ConfigureAwait(false); }
            catch (PaRuX.Server.PeerAttestationException) { throw new BackupRestoreUnconfirmedException(); }
        }

        internal static async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> SendImportForReceiptAsync(
            HttpMessageInvoker transport, HttpRequestMessage request, CancellationToken ct, bool reviewedRisk = false)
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

            if (reviewedRisk && status == HttpStatusCode.PreconditionFailed)
                throw new BackupRestoreRiskChangedException();

            if (!reviewedRisk && status == HttpStatusCode.Conflict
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

        internal const int MaximumSnapshotDeletionReceiptBytes = 4096;

        internal static async Task<int> SendReviewedSnapshotDeletionAsync(
            WorkflowQueueIdentity core, Func<WorkflowQueueIdentity?> readIdentity,
            Func<bool> ownsReview, HttpMessageInvoker transport, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Delete,
                new Uri(core.Endpoint, "/api/v1/backup/safety-snapshots"));
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            if (!ownsReview() || readIdentity() != core || !ownsReview())
                throw new BackupRestoreReviewRetiredException();
            try { return await SendSnapshotDeletionForReceiptAsync(transport, request, ct).ConfigureAwait(false); }
            catch (PaRuX.Server.PeerAttestationException) { throw new BackupSnapshotDeletionUnconfirmedException(); }
        }

        internal static async Task<int> SendSnapshotDeletionForReceiptAsync(
            HttpMessageInvoker transport, HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            HttpClient? client = transport as HttpClient;
            using var deadline = client is not null && client.Timeout != Timeout.InfiniteTimeSpan
                ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            if (deadline is not null) deadline.CancelAfter(client!.Timeout);
            CancellationToken requestToken = deadline?.Token ?? ct;

            try
            {
                using HttpResponseMessage response = await (client is null
                    ? transport.SendAsync(request, requestToken)
                    : client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken)).ConfigureAwait(false);
                requestToken.ThrowIfCancellationRequested();
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new LocalAiException("Core refused access to safety snapshot deletion.");
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null
                    || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                    throw new BackupSnapshotDeletionUnconfirmedException();

                long limit = Math.Min(MaximumSnapshotDeletionReceiptBytes, client?.MaxResponseContentBufferSize ?? long.MaxValue);
                if (response.Content.Headers.ContentLength is long length && (length <= 0 || length > limit))
                    throw new BackupSnapshotDeletionUnconfirmedException();
                await response.Content.LoadIntoBufferAsync(limit, requestToken).ConfigureAwait(false);
                ReadOnlyMemory<byte> bytes = await response.Content.ReadAsByteArrayAsync(requestToken).ConfigureAwait(false);
                requestToken.ThrowIfCancellationRequested();
                if (response.Content.Headers.ContentLength is long advertised && advertised != bytes.Length)
                    throw new BackupSnapshotDeletionUnconfirmedException();
                using JsonDocument document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new BackupSnapshotDeletionUnconfirmedException();
                int? removed = null;
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    if ((property.Name.Equals("error", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind != JsonValueKind.Null)
                        || (property.Name.Equals("success", StringComparison.OrdinalIgnoreCase)
                            && (!property.NameEquals("success") || property.Value.ValueKind != JsonValueKind.True)))
                        throw new BackupSnapshotDeletionUnconfirmedException();
                    if (!property.Name.Equals("removed", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!property.NameEquals("removed") || removed is not null || property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out int count) || count < 0)
                        throw new BackupSnapshotDeletionUnconfirmedException();
                    removed = count;
                }
                requestToken.ThrowIfCancellationRequested();
                return removed ?? throw new BackupSnapshotDeletionUnconfirmedException();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                or JsonException or InvalidOperationException or ArgumentException)
            {
                throw new BackupSnapshotDeletionUnconfirmedException();
            }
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

    /// <summary>The exact reviewed destination is no longer available, before opening the request.</summary>
    internal sealed class BackupRestoreRiskChangedException : LocalAiException
    {
        public BackupRestoreRiskChangedException() : base("The selected backup or rollback snapshot risk changed.") { }
    }

    internal sealed class BackupRestoreReviewRetiredException : LocalAiException
    {
        internal BackupRestoreReviewRetiredException() : base("The reviewed restore destination changed.") { }
    }

    /// <summary>The request may have reached Core, but completion was not confirmed.</summary>
    internal sealed class BackupRestoreUnconfirmedException : LocalAiException
    {
        internal BackupRestoreUnconfirmedException() : base("Restore completion could not be confirmed.") { }
    }

    internal sealed class BackupSnapshotDeletionUnconfirmedException : LocalAiException
    {
        internal BackupSnapshotDeletionUnconfirmedException() : base("Safety snapshot deletion could not be confirmed.") { }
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
