using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>Desktop-owner calls for installed plugins, the activity (audit) log, webhooks and sampling presets. Core stays authoritative.</summary>
    public sealed class OwnerRecordsClient
    {
        public static OwnerRecordsClient Current { get; } = new OwnerRecordsClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(20));
        private OwnerRecordsClient() { }

        public Task<List<InstalledPluginDto>> ListPluginsAsync(CancellationToken ct) => Get<List<InstalledPluginDto>>("/api/v2/plugins", ct);
        public Task<PluginUninstallResult> UninstallPluginAsync(string id, string version, CancellationToken ct) =>
            Send<PluginUninstallResult>(HttpMethod.Delete, "/api/v2/plugins/" + Uri.EscapeDataString(id) + "/" + Uri.EscapeDataString(version), null, ct);

        public Task<List<AuditEntry>> RecentAuditAsync(int limit, CancellationToken ct) =>
            ReadAuditAsync<List<AuditEntry>>(HttpMethod.Get, "/api/v2/audit?limit=" + limit, null, ct);
        public Task<AuditVerification> VerifyAuditAsync(CancellationToken ct) =>
            ReadAuditAsync<AuditVerification>(HttpMethod.Get, "/api/v2/audit/verify", null, ct);
        public Task<AuditReviewedSnapshot> ReviewRecentAuditAsync(int limit, CancellationToken ct) =>
            ReadAuditAsync<AuditReviewedSnapshot>(HttpMethod.Get, "/api/v2/audit/snapshot?limit=" + limit, null, ct);

        public Task<AuditVerifiedHistoryPage> ReviewEarlierAuditAsync(AuditHistoryCursor cursor, CancellationToken ct) =>
            ReadAuditAsync<AuditVerifiedHistoryPage>(HttpMethod.Post, "/api/v2/audit/snapshot/earlier", cursor, ct, 64 * 1024,
                allowExplicitRetry: true);

        internal Task<AuditReviewedSnapshot> ReviewRecentAuditAtPeerAsync(WorkflowQueueIdentity peer, int limit,
            CancellationToken ct) => ReadAuditAsync<AuditReviewedSnapshot>(HttpMethod.Get,
                "/api/v2/audit/snapshot?limit=" + limit, null, ct, 512 * 1024, peer: peer);

        internal Task<AuditVerifiedHistoryPage> ReviewExactAuditEntryAtPeerAsync(WorkflowQueueIdentity peer,
            AuditHistoryCursor cursor, CancellationToken ct) => ReviewEarlierAuditAtPeerAsync(peer, cursor, ct);

        internal Task<AuditVerifiedHistoryPage> ReviewEarlierAuditAtPeerAsync(WorkflowQueueIdentity peer,
            AuditHistoryCursor cursor, CancellationToken ct) => ReadAuditAsync<AuditVerifiedHistoryPage>(HttpMethod.Post,
                "/api/v2/audit/snapshot/earlier", cursor, ct, 64 * 1024, allowExplicitRetry: true, peer: peer);

        internal async Task<CorporateNamedAccountReview?> ReviewCorporateNamedAccountsAtPeerAsync(WorkflowQueueIdentity peer,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            // Share the established attested owner transport, never generic
            // bootstrap discovery, ordinary roles or an older Core fallback.
            var review = await ReadAuditAsync<CorporateNamedAccountReview>(HttpMethod.Get, CorporateNamedAccountReview.Route,
                null, ct, CorporateNamedAccountReview.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            return review.IsDisplayable() ? review : null;
        }

        internal async Task<CorporateNamedAccountSetup> ReviewOrConfirmCorporateNamedSetupAtPeerAsync(
            WorkflowQueueIdentity peer, string step, string? review, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedAccountSetup.IsStep(step)
                || (review is not null && !CorporateNamedAccountSetup.IsReview(review)))
                throw new LocalAiException("Invalid local account setup request.");
            var reply = await ReadAuditAsync<CorporateNamedAccountSetup>(HttpMethod.Post, CorporateNamedAccountSetup.Route,
                new CorporateNamedAccountSetupCommand(step, review), ct, CorporateNamedAccountSetup.MaximumBytes,
                peer: peer).ConfigureAwait(false);
            bool valid = reply.State switch
            {
                CorporateNamedAccountSetup.Changed or CorporateNamedAccountSetup.Unavailable => reply.Review is null,
                CorporateNamedAccountSetup.Published => review is not null && reply.Review is null,
                _ => review is null && reply.State == step && CorporateNamedAccountSetup.IsReview(reply.Review)
            };
            return valid ? reply : throw new LocalAiException("Invalid local account setup response.");
        }

        internal Task<CorporateNamedAccountEnrollment> ReviewDisabledCorporateEnrollmentAtPeerAsync(
            WorkflowQueueIdentity peer, string displayName, string role, CancellationToken ct) =>
            CorporateEnrollmentAsync(peer, new CorporateEnrollmentProposal(displayName, role), confirming: false, ct);

        internal Task<CorporateNamedAccountEnrollment> ConfirmDisabledCorporateEnrollmentAtPeerAsync(
            WorkflowQueueIdentity peer, string review, string password, CancellationToken ct) =>
            CorporateEnrollmentAsync(peer, new CorporateEnrollmentConfirmation(review, password), confirming: true, ct);

        private static async Task<CorporateNamedAccountEnrollment> CorporateEnrollmentAsync(
            WorkflowQueueIdentity peer, object request, bool confirming, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            var result = await ReadAuditAsync<CorporateNamedAccountEnrollment>(HttpMethod.Post, CorporateNamedAccountEnrollment.Route,
                request, ct, CorporateNamedAccountEnrollment.MaximumResponseBytes, peer: peer).ConfigureAwait(false);
            bool valid = result.State switch
            {
                CorporateNamedAccountEnrollment.Ready => !confirming && CorporateNamedAccountSetup.IsReview(result.Review),
                CorporateNamedAccountEnrollment.Duplicate => !confirming && result.Review is null,
                CorporateNamedAccountEnrollment.Created or CorporateNamedAccountEnrollment.InvalidPassword => confirming && result.Review is null,
                CorporateNamedAccountSetup.Changed or CorporateNamedAccountSetup.Unavailable => result.Review is null,
                _ => false
            };
            return valid ? result : throw new LocalAiException("Invalid local account enrollment response.");
        }

        internal async Task<bool> ReadDisabledCorporateEnrollmentReceiptAtPeerAsync(
            WorkflowQueueIdentity peer, string review, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedAccountSetup.IsReview(review))
                throw new LocalAiException("Invalid local enrollment receipt request.");
            var reply = await ReadAuditAsync<CorporateNamedAccountEnrollment>(HttpMethod.Post, CorporateNamedAccountEnrollment.Route,
                new CorporateEnrollmentReceiptRequest(review), ct, CorporateNamedAccountEnrollment.MaximumResponseBytes,
                peer: peer, requireNoStore: true).ConfigureAwait(false);
            if (reply.Review is not null || reply.State is not (CorporateNamedAccountEnrollment.Created or CorporateNamedAccountSetup.Unavailable))
                throw new LocalAiException("Invalid local enrollment receipt response.");
            return reply.State == CorporateNamedAccountEnrollment.Created;
        }

        internal async Task<CorporateNamedAccountAccessSnapshot?> ReviewNamedCorporateAccessAtPeerAsync(
            WorkflowQueueIdentity peer, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            bool canRename = false, canCheckEnrollment = false, canReadOwnerActivity = false;
            var view = await ReadAuditAsync<CorporateNamedAccountAccessSnapshot>(HttpMethod.Get, CorporateNamedAccountAccess.Route,
                null, ct, CorporateNamedAccountReview.MaximumResponseBytes, peer: peer, observeHeaders: response =>
                {
                    canRename = HasNamedAccountRenameCapability(response);
                    canReadOwnerActivity = response.Headers.CacheControl?.NoStore == true
                        && response.Headers.TryGetValues(CorporateNamedOwnerActivity.CapabilityHeader, out var activity)
                        && activity.SequenceEqual(new[] { "1" }, StringComparer.Ordinal);
                    canCheckEnrollment = response.Headers.CacheControl?.NoStore == true
                        && response.Headers.TryGetValues(CorporateNamedAccountEnrollment.ReceiptCapabilityHeader, out var values)
                        && values.SequenceEqual(new[] { "1" }, StringComparer.Ordinal);
                }).ConfigureAwait(false);
            return view.IsDisplayable() ? view with
            {
                RenameSupported = canRename && view.Selection is not null,
                EnrollmentReceiptSupported = canCheckEnrollment && view.Selection is not null,
                OwnerActivitySupported = canReadOwnerActivity && view.Selection is not null
            } : null;
        }

        private static bool HasNamedAccountRenameCapability(HttpResponseMessage response) =>
            response.Headers.CacheControl?.NoStore == true
            && response.Headers.TryGetValues(CorporateNamedAccountAccess.RenameCapabilityHeader, out var values)
            && values.SequenceEqual(new[] { "1" }, StringComparer.Ordinal);

        internal async Task<CorporateNamedAccountAccess> ReviewOrConfirmNamedCorporateAccessAtPeerAsync(
            WorkflowQueueIdentity peer, CorporateNamedAccessProposal? proposal, string? review, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            object request = proposal?.IsValid() == true && review is null ? proposal
                : proposal is null && CorporateNamedAccountSetup.IsReview(review) ? new CorporateNamedAccessConfirmation(review!)
                : throw new LocalAiException("Invalid local account access action.");
            var reply = await ReadAuditAsync<CorporateNamedAccountAccess>(HttpMethod.Post, CorporateNamedAccountAccess.Route,
                request, ct, CorporateNamedAccountAccess.MaximumResponseBytes, peer: peer).ConfigureAwait(false);
            bool valid = reply.State switch
            {
                CorporateNamedAccountAccess.Ready => proposal is not null && CorporateNamedAccountSetup.IsReview(reply.Review),
                CorporateNamedAccountAccess.Applied => review is not null && reply.Review is null,
                CorporateNamedAccountSetup.Changed or CorporateNamedAccountSetup.Unavailable or CorporateNamedAccountAccess.Busy
                    => reply.Review is null,
                _ => false
            };
            return valid ? reply : throw new LocalAiException("Invalid local account access response.");
        }

        internal async Task<CorporateNamedAccountAccess> ConfirmNamedCorporateRecoveryAtPeerAsync(
            WorkflowQueueIdentity peer, string review, string replacement, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedAccountSetup.IsReview(review) || replacement is not { Length: >= 15 and <= 128 })
                throw new LocalAiException("Invalid local credential recovery request.");
            var reply = await ReadAuditAsync<CorporateNamedAccountAccess>(HttpMethod.Post, CorporateNamedAccountAccess.Route,
                new CorporateNamedCredentialConfirmation(review, replacement), ct,
                CorporateNamedAccountAccess.MaximumResponseBytes, peer: peer).ConfigureAwait(false);
            return reply.Review is null && reply.State is CorporateNamedAccountAccess.Applied or CorporateNamedAccountAccess.Busy
                or CorporateNamedAccountSetup.Changed or CorporateNamedAccountSetup.Unavailable or CorporateNamedAccountEnrollment.InvalidPassword
                ? reply : throw new LocalAiException("Invalid local credential recovery response.");
        }

        internal async Task<bool> ReadNamedCorporateAccessReceiptAtPeerAsync(
            WorkflowQueueIdentity peer, string review, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedAccountSetup.IsReview(review))
                throw new LocalAiException("Invalid local account receipt request.");
            var reply = await ReadAuditAsync<CorporateNamedAccountAccess>(HttpMethod.Post, CorporateNamedAccountAccess.Route,
                new CorporateNamedAccessReceiptRequest(review), ct,
                CorporateNamedAccountAccess.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            if (reply.Review is not null || reply.State is not (CorporateNamedAccountAccess.Applied or CorporateNamedAccountSetup.Unavailable))
                throw new LocalAiException("Invalid local account receipt response.");
            return reply.State == CorporateNamedAccountAccess.Applied;
        }

        internal async Task<bool> SupportsNamedHumanSignInAtPeerAsync(WorkflowQueueIdentity peer, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            var result = await ReadAuditAsync<CorporateNamedHumanSignIn>(HttpMethod.Get, CorporateNamedHumanSignIn.Route,
                null, ct, CorporateNamedHumanSignIn.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            return result.State == CorporateNamedHumanSignIn.Ready && result.Capability is null;
        }

        internal async Task<CorporateNamedHumanSignIn> BeginNamedHumanAtPeerAsync(
            WorkflowQueueIdentity peer, string selection, string displayName, string password, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            var result = await ReadAuditAsync<CorporateNamedHumanSignIn>(HttpMethod.Post, CorporateNamedHumanSignIn.Route,
                new CorporateNamedHumanSignInRequest(selection, displayName, password), ct,
                CorporateNamedHumanSignIn.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            if (result.State == CorporateNamedHumanSignIn.Unavailable && result.Capability is null
                || result.State == CorporateNamedHumanSignIn.SignedIn && CorporateNamedHumanSignIn.IsCapability(result.Capability))
                return result;
            throw new LocalAiException("Invalid named account sign-in response.");
        }

        internal async Task<string> CheckOrEndNamedHumanAtPeerAsync(
            WorkflowQueueIdentity peer, string action, string capability, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (action is not (CorporateNamedHumanSignIn.Status or CorporateNamedHumanSignIn.End)
                || !CorporateNamedHumanSignIn.IsCapability(capability))
                throw new LocalAiException("Invalid named account session request.");
            var result = await ReadAuditAsync<CorporateNamedHumanSignIn>(HttpMethod.Post, CorporateNamedHumanSignIn.Route,
                new CorporateNamedHumanSessionRequest(action, capability), ct,
                CorporateNamedHumanSignIn.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            if (result.Capability is null && (action == CorporateNamedHumanSignIn.Status
                    ? result.State is CorporateNamedHumanSignIn.Active or CorporateNamedHumanSignIn.Unavailable
                    : result.State == CorporateNamedHumanSignIn.SignedOut))
                return result.State;
            throw new LocalAiException("Invalid named account session response.");
        }

        internal async Task<CorporateNamedHumanOwnAccess> ReadNamedHumanOwnAccessAtPeerAsync(
            WorkflowQueueIdentity peer, string capability, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedHumanSignIn.IsCapability(capability))
                throw new LocalAiException("Invalid named account session request.");
            var result = await ReadAuditAsync<CorporateNamedHumanOwnAccess>(HttpMethod.Post, CorporateNamedHumanOwnAccess.Route,
                new CorporateNamedHumanOwnAccessRequest(capability), ct,
                CorporateNamedHumanOwnAccess.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            return result.IsDisplayable() ? result : throw new LocalAiException("Invalid own-account access response.");
        }

        internal async Task<CorporateNamedOwnerHistory> ReadNamedOwnerHistoryAtPeerAsync(WorkflowQueueIdentity peer,
            string selection, CorporateNamedAccountRow account, CancellationToken ct)
        {
            var request = new CorporateNamedOwnerHistoryRequest(Guid.NewGuid(), selection, account.DisplayName ?? string.Empty,
                account.Role, account.Enabled);
            if (!request.IsValid()) throw new LocalAiException("Invalid named account history review.");
            var result = await ReadAuditAsync<CorporateNamedOwnerHistory>(HttpMethod.Post, CorporateNamedOwnerHistory.Route,
                request, ct, CorporateNamedOwnerHistory.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            return result.IsDisplayable(request.RequestId) ? result : throw new LocalAiException("Invalid named account history response.");
        }

        internal async Task<CorporateNamedOwnerActivity> ReadNamedOwnerActivityAtPeerAsync(WorkflowQueueIdentity peer,
            string selection, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            var request = new CorporateNamedOwnerActivityRequest(Guid.NewGuid(), selection);
            if (!request.IsValid()) throw new LocalAiException("Invalid owner activity review.");
            var result = await ReadAuditAsync<CorporateNamedOwnerActivity>(HttpMethod.Post, CorporateNamedOwnerActivity.Route,
                request, ct, CorporateNamedOwnerActivity.MaximumResponseBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            return result.IsDisplayable(request.RequestId) ? result : throw new LocalAiException("Invalid owner activity response.");
        }

        internal async Task<CorporateNamedHumanSecurityHistory> ReadNamedHumanOwnSecurityHistoryAtPeerAsync(
            WorkflowQueueIdentity peer, string capability, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedHumanSignIn.IsCapability(capability))
                throw new LocalAiException("Invalid named account session request.");
            var result = await ReadAuditAsync<CorporateNamedHumanSecurityHistory>(HttpMethod.Post, CorporateNamedHumanSecurityHistory.Route,
                new CorporateNamedHumanOwnAccessRequest(capability), ct,
                CorporateNamedHumanSecurityHistory.MaximumResponseBytes, peer: peer, requireNoStore: true,
                includeNamedOfflineChecks: true).ConfigureAwait(false);
            return result.IsDisplayable() ? result : throw new LocalAiException("Invalid own security history response.");
        }

        internal async Task<CorporateNamedEmbeddingAssetCheck> ReviewOrRunNamedEmbeddingAssetAtPeerAsync(
            WorkflowQueueIdentity peer, string capability, string? review, CancellationToken ct, bool chatStarter = false)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (!CorporateNamedHumanSignIn.IsCapability(capability)
                || (review is not null && !CorporateNamedAccountSetup.IsReview(review)))
                throw new LocalAiException("Invalid named offline asset check request.");
            var reply = await ReadAuditAsync<CorporateNamedEmbeddingAssetCheck>(HttpMethod.Post,
                chatStarter ? CorporateNamedEmbeddingAssetCheck.ChatStarterRoute : CorporateNamedEmbeddingAssetCheck.Route,
                new CorporateNamedEmbeddingAssetRequest(capability, review), ct,
                CorporateNamedEmbeddingAssetCheck.MaximumBytes, peer: peer, requireNoStore: true).ConfigureAwait(false);
            bool valid = reply.State switch
            {
                CorporateNamedEmbeddingAssetCheck.Ready => review is null && CorporateNamedAccountSetup.IsReview(reply.Review),
                CorporateNamedEmbeddingAssetCheck.Unavailable or CorporateNamedEmbeddingAssetCheck.Changed or CorporateNamedEmbeddingAssetCheck.Busy
                    => reply.Review is null,
                _ => review is not null && reply.Review is null && CorporateNamedEmbeddingAssetCheck.IsObservation(reply.State)
            };
            return valid ? reply : throw new LocalAiException("Invalid named offline asset check response.");
        }

        private static void RequireAuditPeer(WorkflowQueueIdentity? peer, CancellationToken ct)
        {
            if (peer is null) return; // Unpinned legacy owner records retain their existing behavior.
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                throw new LocalAiException("The reviewed local Core is no longer available.");
        }

        private static HttpClient CreateAuditPeerClient(WorkflowQueueIdentity peer) =>
            new(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == peer.Endpoint.Port
                    ? new[] { new PaRuX.Server.ExpectedPeerIdentity(peer.ProcessId, peer.ProcessStartUtcTicks, peer.ImagePath) }
                    : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false)) { Timeout = Http.Timeout };

        private static HttpRequestMessage BuildAuditPeerRequest(WorkflowQueueIdentity peer, HttpMethod method, string path, object? body)
        {
            var request = new HttpRequestMessage(method, new Uri(peer.Endpoint, path));
            request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
            if (body != null) request.Content = JsonContent.Create(body);
            return request;
        }

        private static async Task<T> ReadAuditAsync<T>(HttpMethod method, string path, object? body,
            CancellationToken ct, int? maxBytes = null, bool allowExplicitRetry = false, WorkflowQueueIdentity? peer = null,
            bool requireNoStore = false, Action<HttpResponseMessage>? observeHeaders = null, bool includeNamedOfflineChecks = false)
        {
            RequireAuditPeer(peer, ct);
            using HttpClient? owned = peer is null ? null : CreateAuditPeerClient(peer);
            var client = owned ?? Http;
            using HttpRequestMessage request = peer is null
                ? await Build(method, path, body, ct).ConfigureAwait(false)
                : BuildAuditPeerRequest(peer, method, path, body);
            if (includeNamedOfflineChecks) request.Headers.Add(CorporateNamedHumanSecurityHistory.IncludeOfflineChecksHeader, "1");
            // ResponseHeadersRead avoids ever reading a denial body. Keep
            // the existing transport timeout in force through body parsing as well.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(Http.Timeout);
            CancellationToken readToken = deadline.Token;
            try
            {
                RequireAuditPeer(peer, readToken);
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readToken).ConfigureAwait(false);
                RequireAuditPeer(peer, readToken);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new AuditReadDeniedException();
                if (response.StatusCode != HttpStatusCode.OK || requireNoStore && response.Headers.CacheControl?.NoStore != true)
                    throw new LocalAiException("Local audit response unavailable.");
                T? result;
                if (peer is not null)
                    result = await ReviewedAuditHttpBody.ReadAsync<T>(response, maxBytes ?? throw new InvalidOperationException(), readToken).ConfigureAwait(false);
                else
                {
                    if (maxBytes is { } limit)
                        await response.Content.LoadIntoBufferAsync(limit, readToken).ConfigureAwait(false);
                    result = await response.Content.ReadFromJsonAsync<T>(cancellationToken: readToken).ConfigureAwait(false);
                }
                RequireAuditPeer(peer, readToken);
                if (result is null) throw new LocalAiException("Local audit response unavailable.");
                observeHeaders?.Invoke(response);
                return result;
            }
            catch (OperationCanceledException ex) when (allowExplicitRetry && !ct.IsCancellationRequested
                && (readToken.IsCancellationRequested || ex.InnerException is TimeoutException))
            {
                throw new AuditReadInterruptedException();
            }
            catch (HttpRequestException ex) when (allowExplicitRetry && !ct.IsCancellationRequested
                && ex.StatusCode is null && ex.HttpRequestError == HttpRequestError.ConnectionError)
            {
                throw new AuditReadInterruptedException();
            }
        }

        public Task<List<WebhookDto>> ListWebhooksAsync(CancellationToken ct) => Get<List<WebhookDto>>("/api/v2/webhooks", ct);
        public Task<WebhookCreated> CreateWebhookAsync(CreateWebhookRequest request, CancellationToken ct) =>
            Send<WebhookCreated>(HttpMethod.Post, "/api/v2/webhooks", request, ct);
        public Task<WebhookTestResult> TestWebhookAsync(string id, CancellationToken ct) =>
            Send<WebhookTestResult>(HttpMethod.Post, "/api/v2/webhooks/" + Uri.EscapeDataString(id) + "/test", null, ct);
        public Task DeleteWebhookAsync(string id, CancellationToken ct) =>
            SendNoContent(HttpMethod.Delete, "/api/v2/webhooks/" + Uri.EscapeDataString(id), ct);

        public Task<PrincipalRolePolicyStatus> GetRolePolicyAsync(CancellationToken ct) =>
            Get<PrincipalRolePolicyStatus>("/api/v2/roles/policy", ct);
        public Task<List<PrincipalRoleEntry>> ListRolesAsync(CancellationToken ct) => Get<List<PrincipalRoleEntry>>("/api/v2/roles", ct);
        public Task<List<PrincipalRoleEntry>> SetRoleAsync(string principalId, string role,
            string expectedCurrentRole, CancellationToken ct) =>
            Send<List<PrincipalRoleEntry>>(HttpMethod.Put, "/api/v2/roles", new SetPrincipalRoleRequest
            {
                PrincipalId = principalId, Role = role, ExpectedCurrentRole = expectedCurrentRole
            }, ct);
        public Task<List<PrincipalRoleEntry>> SetReviewedCorporateDeviceRoleAsync(
            SetReviewedCorporateDeviceRoleRequest request, CancellationToken ct) =>
            Send<List<PrincipalRoleEntry>>(HttpMethod.Put, SetReviewedCorporateDeviceRoleRequest.Route, request, ct);

        private static readonly System.Text.Json.JsonSerializerOptions DeviceReviewJson =
            new(System.Text.Json.JsonSerializerDefaults.Web) { AllowDuplicateProperties = false, MaxDepth = 4 };

        public async Task<CorporateDeviceAccessExplanation> ReviewCorporateDeviceAsync(
            CorporateDeviceAccessReview review, CancellationToken ct)
        {
            using HttpRequestMessage request = await Build(HttpMethod.Post, "/api/v2/roles/review-device", review, ct).ConfigureAwait(false);
            using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new LocalAiException("Device access explanation unavailable.");
            await response.Content.LoadIntoBufferAsync(1024, ct).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<CorporateDeviceAccessExplanation>(DeviceReviewJson, ct).ConfigureAwait(false)
                ?? throw new LocalAiException("Device access explanation unavailable.");
        }

        public async Task<CorporateUnpairedDeviceRules> ReviewUnpairedDeviceRulesAsync(CancellationToken ct)
        {
            using HttpRequestMessage request = await Build(HttpMethod.Get, "/api/v2/roles/unpaired-rule-review", null, ct).ConfigureAwait(false);
            using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new LocalAiException("Unpaired device rule review unavailable.");
            await response.Content.LoadIntoBufferAsync(2048, ct).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<CorporateUnpairedDeviceRules>(DeviceReviewJson, ct).ConfigureAwait(false)
                ?? throw new LocalAiException("Unpaired device rule review unavailable.");
        }

        public Task<RemoteAccessStatus> RemoteStatusAsync(CancellationToken ct) => Get<RemoteAccessStatus>("/api/v1/remote/status", ct);

        public Task<XInputShimStatus> XInputShimStatusAsync(CancellationToken ct) => Get<XInputShimStatus>("/api/v1/gaming/xinput-shim", ct);
        public Task<XInputShimResult> InstallXInputShimAsync(string folder, CancellationToken ct) =>
            SendKeepBody<XInputShimResult>(HttpMethod.Post, "/api/v1/gaming/xinput-shim/install", new XInputShimFolderRequest { Folder = folder }, ct);
        public Task<XInputShimResult> UninstallXInputShimAsync(string folder, CancellationToken ct) =>
            SendKeepBody<XInputShimResult>(HttpMethod.Post, "/api/v1/gaming/xinput-shim/uninstall", new XInputShimFolderRequest { Folder = folder }, ct);

        /// <summary>Like Send, but a refusal (HTTP 400/409) still carries the result object with its plain-language reason.</summary>
        private static async Task<T> SendKeepBody<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            using HttpRequestMessage request = await Build(method, path, body, ct).ConfigureAwait(false);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            return value ?? throw new LocalAiException("PaRuX Core answered " + (int)response.StatusCode + ".");
        }

        public Task<List<SamplingPreset>> ListPresetsAsync(CancellationToken ct) => Get<List<SamplingPreset>>("/api/v2/sampling-presets", ct);
        public Task<SamplingPreset> SavePresetAsync(SamplingPreset preset, CancellationToken ct) =>
            Send<SamplingPreset>(HttpMethod.Put, "/api/v2/sampling-presets", preset, ct);
        public Task DeletePresetAsync(string id, CancellationToken ct) =>
            SendNoContent(HttpMethod.Delete, "/api/v2/sampling-presets/" + Uri.EscapeDataString(id), ct);

        private static Task<T> Get<T>(string path, CancellationToken ct) => Send<T>(HttpMethod.Get, path, null, ct);

        private static async Task<HttpRequestMessage> Build(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            return request;
        }

        private static async Task<T> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            using HttpRequestMessage request = await Build(method, path, body, ct).ConfigureAwait(false);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new LocalAiException(await ReadError(response, ct).ConfigureAwait(false));
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            return value ?? throw new LocalAiException("PaRuX Core returned an empty answer.");
        }

        private static async Task SendNoContent(HttpMethod method, string path, CancellationToken ct)
        {
            using HttpRequestMessage request = await Build(method, path, null, ct).ConfigureAwait(false);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new LocalAiException(await ReadError(response, ct).ConfigureAwait(false));
        }

        /// <summary>The server's own sentence when it sent one ({"error":"..."}), otherwise a short generic line.</summary>
        private static async Task<string> ReadError(HttpResponseMessage response, CancellationToken ct)
        {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.String) return e.GetString()!;
            }
            catch (System.Text.Json.JsonException) { }
            return "PaRuX Core answered " + (int)response.StatusCode + ".";
        }
    }
}
