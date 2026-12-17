using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services
{
    /// <summary>
    /// Talks to PaRuX Core's desktop-integration routes. Nothing here reads a file itself: Core owns
    /// the readers, so the same connected sources serve the desktop app, the browser client and the
    /// model's own tools rather than three implementations that could disagree about what is
    /// connected.
    /// </summary>
    public sealed class DesktopIntegrationClient
    {
        public static DesktopIntegrationClient Current { get; } = new DesktopIntegrationClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(60));
        private DesktopIntegrationClient() { }

        public Task<List<DesktopIntegrationStatus>> GetStatusesAsync(CancellationToken ct) =>
            SendAsync<List<DesktopIntegrationStatus>>(HttpMethod.Get, "/api/v1/desktop/integrations", null, ct);

        public Task<DesktopIntegrationStatus> ConnectAsync(string id, string? path, CancellationToken ct) =>
            SendAsync<DesktopIntegrationStatus>(
                HttpMethod.Post, "/api/v1/desktop/integrations/" + Uri.EscapeDataString(id) + "/connect",
                new ConnectDesktopIntegrationRequest { Path = path }, ct);

        internal Task<List<DesktopIntegrationStatus>> GetReviewedStatusesAsync(WorkflowQueueIdentity core, CancellationToken ct) =>
            SendReviewedSourceAsync<List<DesktopIntegrationStatus>>(core, HttpMethod.Get, "/api/v1/desktop/integrations",
                body: null, ownsSelection: static () => true, ct);

        internal Task<DesktopIntegrationStatus> ConnectReviewedSourceAsync(WorkflowQueueIdentity core,
            string id, string path, LocalSourceConnectPrecondition expected, Func<bool> ownsSelection, CancellationToken ct)
        {
            if (expected.Revision == Guid.Empty || !LocalSourceViewRevision.IsExplicitLocalSelection(path))
                throw new InvalidOperationException("An explicit reviewed local source path is required.");
            return SendReviewedSourceAsync<DesktopIntegrationStatus>(core, HttpMethod.Post,
                "/api/v1/desktop/integrations/" + Uri.EscapeDataString(id) + "/connect",
                new ConnectDesktopIntegrationRequest { Path = path }, ownsSelection, ct, expected);
        }

        // This owner-only local lane never starts, rediscovers or retries on a
        // replacement Core. The socket callback sees no WinUI objects.
        private static async Task<T> SendReviewedSourceAsync<T>(WorkflowQueueIdentity core, HttpMethod method,
            string route, object? body, Func<bool> ownsSelection, CancellationToken ct,
            LocalSourceConnectPrecondition? expected = null) where T : class
        {
            bool IsCurrent() => !ct.IsCancellationRequested && ownsSelection()
                && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
            if (!IsCurrent()) throw new InvalidOperationException("The reviewed local Core changed.");
            var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            using var client = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == core.Endpoint.Port && IsCurrent()
                    ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false))
            { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 128 * 1024 };
            using var request = new HttpRequestMessage(method, new Uri(core.Endpoint, route));
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            if (expected is { } reviewed)
                request.Headers.Add(LocalSourceConnectPrecondition.Header, reviewed.Encode());
            if (body != null) request.Content = JsonContent.Create(body);
            if (!IsCurrent()) throw new InvalidOperationException("The reviewed local Core changed.");
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || !IsCurrent())
                throw new InvalidOperationException("The reviewed local source request could not be confirmed.");
            T? result = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            if (!IsCurrent() || result is null)
                throw new InvalidOperationException("The reviewed local source request returned no current receipt.");
            return result;
        }

        public Task<LocalSourceRemovalReceipt> RemoveReviewedSelectionAsync(
            string id, Guid revision, CancellationToken ct) =>
            SendAsync<LocalSourceRemovalReceipt>(
                HttpMethod.Post, LocalSourceRemovalRequest.Route.Replace("{id}", Uri.EscapeDataString(id), StringComparison.Ordinal),
                new LocalSourceRemovalRequest(revision), ct);

        public Task<LocalSourceReadPolicyResult> SetReadsPausedAsync(
            string id, Guid revision, bool paused, CancellationToken ct) =>
            SendAsync<LocalSourceReadPolicyResult>(HttpMethod.Put,
                "/api/v1/desktop/integrations/" + Uri.EscapeDataString(id) + "/read-policy",
                new SetLocalSourceReadPolicyRequest { SelectionRevision = revision, ReadsPaused = paused }, ct);

        /// <summary>A bounded look at exactly what PaRuX reads from a source, so trusting it with a
        /// question is a decision made after seeing the data rather than before.</summary>
        public Task<LocalSourcePreviewReceipt> PreviewAsync(string id, Guid revision, int limit, CancellationToken ct) =>
            SendAsync<LocalSourcePreviewReceipt>(HttpMethod.Get,
                LocalSourcePreviewReceipt.Route.Replace("{id}", Uri.EscapeDataString(id), StringComparison.Ordinal)
                    + "?revision=" + revision.ToString("D") + "&limit=" + limit,
                null, ct);

        /// <summary>Where documents PaRuX generates are saved.</summary>
        public Task<DocumentOutputStatus> GetDocumentOutputAsync(CancellationToken ct) =>
            SendAsync<DocumentOutputStatus>(HttpMethod.Get, "/api/v1/desktop/documents/output", null, ct);

        /// <summary>Points generated documents at a folder the user picked; an empty path restores
        /// PaRuX's own default folder rather than leaving the previous choice in place.</summary>
        public Task<DocumentOutputStatus> SetDocumentOutputAsync(string? folder, CancellationToken ct) =>
            SendAsync<DocumentOutputStatus>(
                HttpMethod.Post, "/api/v1/desktop/documents/output",
                new SetDocumentOutputRequest { Folder = folder }, ct);

        public Task<List<WorkbookEditProposal>> GetWorkbookEditsAsync(string conversationId, CancellationToken ct) =>
            SendAsync<List<WorkbookEditProposal>>(HttpMethod.Get,
                "/api/v1/desktop/workbook-edits?conversationId=" + Uri.EscapeDataString(conversationId), null, ct);

        public Task<DocumentWriteResult> SaveWorkbookEditAsync(string id, string conversationId, CancellationToken ct) =>
            SendAsync<DocumentWriteResult>(HttpMethod.Post,
                "/api/v1/desktop/workbook-edits/" + Uri.EscapeDataString(id) + "/save",
                new WorkbookEditSaveRequest { ConversationId = conversationId }, ct);

        public Task DiscardWorkbookEditAsync(string id, string conversationId, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Delete, "/api/v1/desktop/workbook-edits/" + Uri.EscapeDataString(id)
                + "?conversationId=" + Uri.EscapeDataString(conversationId), ct);

        /// <summary>Pending "change a setting" proposals the model made in this chat. They only change anything after the owner presses Apply.</summary>
        public Task<List<ChatSettingProposalDto>> GetChatSettingProposalsAsync(string conversationId, CancellationToken ct) =>
            SendAsync<List<ChatSettingProposalDto>>(HttpMethod.Get,
                "/api/v1/chat/setting-proposals?conversationId=" + Uri.EscapeDataString(conversationId), null, ct);

        public Task DismissChatSettingProposalAsync(string id, string conversationId, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Delete, "/api/v1/chat/setting-proposals/" + Uri.EscapeDataString(id)
                + "?conversationId=" + Uri.EscapeDataString(conversationId), ct);

        private static async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException(Describe(detail, (int)response.StatusCode));
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty response.");
            return value;
        }

        private static async Task SendNoContentAsync(HttpMethod method, string path, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException(Describe(detail, (int)response.StatusCode));
            }
        }

        /// <summary>Core answers a refused connection with a sentence written for the user - "that
        /// path does not exist", "this reads a folder, not a file". Showing the raw JSON instead
        /// would throw that away and leave them guessing.</summary>
        private static string Describe(string body, int statusCode)
        {
            try
            {
                using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("error", out System.Text.Json.JsonElement error)
                    && error.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return error.GetString() ?? body;
                }
            }
            catch (System.Text.Json.JsonException) { }
            return "Desktop integration request failed (" + statusCode + "): " + body;
        }
    }
}
