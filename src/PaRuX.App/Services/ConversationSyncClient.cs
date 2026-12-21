using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Best-effort sync between the local SQLite conversation store and PaRuX
    /// Server's conversation store, so Windows and any paired Android device
    /// converge on the same logical history. Every call is defensive by design:
    /// HistoryStore's local SQLite remains the reliable, always-available path,
    /// and this is a layer synced on top of it, never a replacement for it. A
    /// server that is unreachable, restarting, or never started must never
    /// block or fail a local save/delete/load.
    /// </summary>
    public sealed class ConversationSyncClient
    {
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(5));
        public static ConversationSyncClient Current { get; } = new ConversationSyncClient();
        private ConversationSyncClient() { }

        public Task PushAsync(Conversation conversation) => PushAsync(conversation, isCurrent: null);

        internal async Task PushAsync(Conversation conversation, Func<bool>? isCurrent)
        {
            if (conversation == null || !DesktopChatWireHistory.IsShareable(conversation) || isCurrent?.Invoke() == false) return;

            // The local HistoryStore write already succeeded before PushAsync is scheduled. Any
            // assistant-owned files in that persisted conversation are therefore safe to catalog
            // as final Artifacts now. ArtifactCaptureService is independently best-effort and
            // deduplicates by real path across restarts; user uploads and Incognito are excluded.
            try
            {
                await ArtifactCaptureService.Current
                    .CaptureConversationAttachmentsAsync(conversation, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Write("ConversationSyncClient artifact capture skipped (non-fatal): " + ex.Message);
            }

            // A reviewed caller can lose exact custody while ordinary artifact
            // capture is suspended. Nothing after that await inherits custody.
            if (isCurrent?.Invoke() == false) return;
            try
            {
                ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
                var request = new ConversationUpsertRequest
                {
                    Title = conversation.Title ?? "New chat",
                    CreatedUtc = conversation.CreatedUtc,
                    UpdatedUtc = conversation.UpdatedUtc,
                    DocumentJson = HistoryStore.SerializeDocument(conversation)
                };
                using var req = new HttpRequestMessage(HttpMethod.Put,
                    server.Endpoint.TrimEnd('/') + "/api/v1/conversations/" + conversation.Id)
                {
                    Content = JsonContent.Create(request)
                };
                req.Headers.Add("X-PaRuX-Token", server.Token);
                if (isCurrent?.Invoke() == false) return;
                using HttpResponseMessage response = await Http.SendAsync(req).ConfigureAwait(false);
                if (isCurrent?.Invoke() == false) return;
                if (!response.IsSuccessStatusCode)
                    Log.Write("ConversationSyncClient.PushAsync: server rejected the push (" + (int)response.StatusCode + ").");
            }
            catch (Exception ex)
            {
                Log.Write("ConversationSyncClient.PushAsync skipped (non-fatal, local save still stands): " + ex.Message);
            }
        }

        public async Task DeleteAsync(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            try
            {
                ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
                using var req = new HttpRequestMessage(HttpMethod.Delete,
                    server.Endpoint.TrimEnd('/') + "/api/v1/conversations/" + id);
                req.Headers.Add("X-PaRuX-Token", server.Token);
                using HttpResponseMessage response = await Http.SendAsync(req).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode && (int)response.StatusCode != 404)
                    Log.Write("ConversationSyncClient.DeleteAsync: server rejected the delete (" + (int)response.StatusCode + ").");
            }
            catch (Exception ex)
            {
                Log.Write("ConversationSyncClient.DeleteAsync skipped (non-fatal): " + ex.Message);
            }
        }

        /// <summary>
        /// Pulls anything from the server that is missing locally or newer than the
        /// local copy, and persists it through the normal local HistoryStore path.
        /// Intended to run once at startup, off the UI thread. Never throws; returns
        /// the number of conversations pulled so the caller can decide whether to
        /// refresh the sidebar.
        /// </summary>
        public async Task<int> PullNewerAsync(CancellationToken ct)
        {
            int pulled = 0;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer) return 0;
                bool OwnsPull() => !ct.IsCancellationRequested
                    && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
                TimeSpan budget = TimeSpan.FromSeconds(5);
                if (!OwnsPull()) return 0;
                IReadOnlyList<ConversationSummary> summaries = await MediaCheckpointsClient.SendReviewedAsync<IReadOnlyList<ConversationSummary>>(
                    peer, "/api/v1/conversations", null, ct, method: HttpMethod.Get, timeout: budget,
                    maximumResponseBytes: DesktopChatWireHistory.MaximumPairedShelfBytes,
                    readResponse: DesktopChatWireHistory.ReadShareablePairedShelfAsync).ConfigureAwait(false);
                if (!OwnsPull()) return 0;

                foreach (ConversationSummary summary in summaries)
                {
                    if (!OwnsPull()) break;
                    DateTime? remoteUpdated = summary.UpdatedUtc == default ? null : summary.UpdatedUtc;
                    if (HistoryStore.CapturePairedImport(summary.Id, remoteUpdated) is not { } local) continue;

                    using var detailDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    detailDeadline.CancelAfter(budget);
                    if (!OwnsPull()) break;
                    PairedDetailReceipt receipt = await MediaCheckpointsClient.SendReviewedAsync<PairedDetailReceipt>(
                        peer, "/api/v1/conversations/" + Uri.EscapeDataString(summary.Id), null, detailDeadline.Token,
                        method: HttpMethod.Get, timeout: budget,
                        maximumResponseBytes: DesktopChatWireHistory.MaximumPairedDetailBytes,
                        readResponse: async (reply, token) => new(OwnsPull()
                            && await DesktopChatWireHistory.TryPersistShareablePairedDetailAsync(reply, summary.Id,
                                HistoryStore.DeserializeDocument,
                                // This document came from that peer. Never echo it as a new sync or artifact operation.
                                conversation => OwnsPull() && !token.IsCancellationRequested
                                    && HistoryStore.TrySavePairedImport(conversation, local,
                                        () => OwnsPull() && !token.IsCancellationRequested), token, remoteUpdated).ConfigureAwait(false)))
                        .ConfigureAwait(false);
                    if (receipt.Saved) pulled++;
                }
            }
            catch (Exception ex)
            {
                Log.Write("ConversationSyncClient.PullNewerAsync skipped (non-fatal): " + ex.GetType().Name);
            }
            return pulled;
        }

        private sealed record PairedDetailReceipt(bool Saved);
    }
}
