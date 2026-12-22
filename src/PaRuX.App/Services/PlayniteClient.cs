using System;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.IO;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Typed client for the optional Playnite component (owner-only Core endpoints under /api/v1/gaming/playnite): detect, locate, skip,
    /// install with consent, launch Desktop or Fullscreen, switch mode, settings and the game-session status. Same authenticated
    /// control-plane path as <see cref="GamingLibraryClient"/>. Playnite itself is never modified.
    /// </summary>
    public sealed class PlayniteClient
    {
        public static PlayniteClient Current { get; } = new PlayniteClient();
        private const string Root = "/api/v1/gaming/playnite";
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(40));
        private static readonly SemaphoreSlim GameBarMutationGate = new(1, 1);
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        private PlayniteClient() { }

        public Task<GamingCallResult<PlayniteStatusDto>> GetStatusAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteStatusDto>(HttpMethod.Get, Root + "/status", null, ct);

        /// <summary>Status with a fresh process check for explicit owner actions such as a reviewed mode switch.</summary>
        public Task<GamingCallResult<PlayniteStatusDto>> GetLiveStatusAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteStatusDto>(HttpMethod.Get, Root + "/status?live=true", null, ct);

        internal Task<PlayniteStatusDto?> ObserveRunningReturnStatusAsync(CancellationToken ct) =>
            PlayniteReturnObservation.ReadAsync(
                PaRuXServerController.Current.TryGetAuthenticatedRunningAsync, Http, ct);

        // Re-observation for UI admission only. Does not launch a stopped Core,
        // start Playnite, reserve a monitor, or mutate the application's settings.
        internal async Task<PlayniteStatusDto?> ObserveReviewedForegroundAsync(WorkflowQueueIdentity peer, CancellationToken ct)
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer) return null;
            try
            {
                var status = await MediaCheckpointsClient.SendReviewedAsync<PlayniteStatusDto>(peer,
                    "/api/v1/gaming/playnite/status?live=true", null, ct, method: HttpMethod.Get,
                    maximumResponseBytes: PlayniteReturnObservation.ForegroundResponseLimit, timeout: TimeSpan.FromSeconds(2),
                    readResponse: PlayniteReturnObservation.ReadForegroundResponseAsync).ConfigureAwait(false);
                return PaRuXServerController.TryReadReviewedCoreIdentity() == peer ? status : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or LocalAiException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }

        internal async Task<PlayniteControllerSessionDto?> ObserveControllerSessionAsync(CancellationToken ct)
        {
            // A passive controller watch must never start a stopped Core.
            var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(ct).ConfigureAwait(false);
            if (bootstrap is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                bootstrap.Endpoint.TrimEnd('/') + Root + "/controller-session");
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(4096, ct).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<PlayniteControllerSessionDto>(JsonOptions, ct).ConfigureAwait(false);
        }

        public Task<GamingCallResult<PlayniteSettingsDto>> SaveSettingsAsync(PlayniteSettingsDto settings, CancellationToken ct = default) =>
            SendAsync<PlayniteSettingsDto>(HttpMethod.Put, Root + "/settings", settings, ct);

        internal Task<GamingCallResult<PlayniteReviewedPreferences>> SaveReviewedSettingsAsync(
            PlayniteReviewedPreferencesEdit edit, CancellationToken ct = default) =>
            SendAsync<PlayniteReviewedPreferences>(HttpMethod.Put, Root + "/settings/reviewed", edit, ct,
                expectedSuccess: HttpStatusCode.OK);

        public Task<GamingCallResult<PlayniteComponentDto>> LocateAsync(string path, CancellationToken ct = default) =>
            SendAsync<PlayniteComponentDto>(HttpMethod.Post, Root + "/locate", new PlayniteLocateRequest { Path = path }, ct);

        public Task<GamingCallResult<PlayniteComponentDto>> SkipAsync(bool skip, CancellationToken ct = default) =>
            SendAsync<PlayniteComponentDto>(HttpMethod.Post, Root + (skip ? "/skip" : "/unskip"), null, ct);

        public Task<GamingCallResult<PlayniteLaunchResultDto>> LaunchAsync(string? mode, string? displayId, CancellationToken ct = default, bool explicitRequest = false) =>
            SendAsync<PlayniteLaunchResultDto>(HttpMethod.Post, Root + "/launch", new PlayniteLaunchRequest { Mode = mode, DisplayId = displayId, Explicit = explicitRequest }, ct);

        internal Task<GamingCallResult<PlayniteLaunchResultDto>> LaunchAtStartupAsync(string? displayId) =>
            SendAsync<PlayniteLaunchResultDto>(HttpMethod.Post, Root + "/launch-at-startup",
                new PlayniteLaunchRequest { DisplayId = displayId }, default);

        internal Task<WorkflowQueueIdentity?> AdmitConnectedTvCoreAsync(Func<bool> ownsTicket, CancellationToken ct) =>
            AdmitCurrentCoreOrStartAsync(ownsTicket, ct);

        internal Task<GamingDisplaySnapshotDto?> ReadConnectedTvTopologyAsync(WorkflowQueueIdentity peer,
            Func<bool> ownsTicket, CancellationToken ct) =>
            SendReviewedStartupRequestAsync<GamingDisplaySnapshotDto>(peer, HttpMethod.Get, "/api/v1/gaming/displays",
                null, 128 * 1024, TimeSpan.FromSeconds(2), requireNoStore: false, ownsTicket, ct);

        internal Task<PlayniteStatusDto?> ReadConnectedTvStatusAsync(WorkflowQueueIdentity peer,
            Func<bool> ownsTicket, CancellationToken ct) =>
            SendReviewedStartupRequestAsync<PlayniteStatusDto>(peer, HttpMethod.Get, Root + "/status",
                null, PlayniteReturnObservation.ForegroundResponseLimit, TimeSpan.FromSeconds(10),
                requireNoStore: false, ownsTicket, ct);

        internal async Task<GamingCallResult<PlayniteLaunchResultDto>> LaunchForConnectedTvAsync(
            PlayniteConnectedTvLaunchRequest target, WorkflowQueueIdentity peer, Func<bool> ownsTicket, CancellationToken ct)
        {
            var result = await SendReviewedStartupRequestAsync<PlayniteLaunchResultDto>(peer, HttpMethod.Post,
                Root + "/launch-connected-tv", target, 8192, TimeSpan.FromSeconds(15),
                requireNoStore: false, ownsTicket, ct).ConfigureAwait(false);
            return result is { Ok: true, Outcome: "started", Mode: PlayniteModes.Console }
                ? GamingCallResult<PlayniteLaunchResultDto>.Ok(result)
                : GamingCallResult<PlayniteLaunchResultDto>.Fail("The connected TV launch was not confirmed.");
        }

        internal async Task<bool> IsReviewedStartupTvStillPresentAsync(WorkflowQueueIdentity peer,
            PlayniteConnectedTvLaunchRequest target, CancellationToken ct)
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer) return false;
            var topology = await SendReviewedStartupRequestAsync<GamingDisplaySnapshotDto>(peer, HttpMethod.Get,
                "/api/v1/gaming/displays", null, 128 * 1024, TimeSpan.FromSeconds(2),
                requireNoStore: false, () => true, ct).ConfigureAwait(false);
            return PlayniteTvConnectionGate.Matches(topology, target);
        }

        internal async Task<GamingCallResult<PlayniteLaunchResultDto>> LaunchReviewedTvStartupAsync(
            WorkflowQueueIdentity peer, PlayniteConnectedTvLaunchRequest target, Func<bool> mayDispatch, CancellationToken ct)
        {
            var result = await SendReviewedStartupRequestAsync<PlayniteLaunchResultDto>(peer, HttpMethod.Post,
                Root + "/launch-reviewed-tv-startup", target, 8192, TimeSpan.FromSeconds(15),
                requireNoStore: true, mayDispatch, ct).ConfigureAwait(false);
            return result is { Ok: true, Outcome: "started", Mode: PlayniteModes.Console }
                ? GamingCallResult<PlayniteLaunchResultDto>.Ok(result)
                : GamingCallResult<PlayniteLaunchResultDto>.Fail("The reviewed TV startup was not confirmed.");
        }

        internal Task<WorkflowQueueIdentity?> AdmitControllerSwitchCoreAsync(Func<bool> mayDispatch, CancellationToken ct) =>
            AdmitCurrentCoreOrStartAsync(mayDispatch, ct);

        private static async Task<WorkflowQueueIdentity?> AdmitCurrentCoreOrStartAsync(Func<bool> mayDispatch, CancellationToken ct)
        {
            if (!mayDispatch()) return null;
            if (PaRuXServerController.TryReadReviewedCoreIdentity() is { } running)
                return mayDispatch() && PaRuXServerController.TryReadReviewedCoreIdentity() == running ? running : null;
            try
            {
                // Preserve the original cold entry point. Once Core answers,
                // bind that returned bootstrap, rather than retrying on a replacement.
                if (!mayDispatch()) return null;
                ServerBootstrap started = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
                WorkflowQueueIdentity? peer = PaRuXServerController.TryReadReviewedCoreIdentity();
                return mayDispatch() && WorkflowAuthoringSnapshot.MatchesBootstrap(peer, started) ? peer : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or LocalAiException
                or JsonException or InvalidOperationException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }

        internal Task<PlayniteStatusDto?> ReadControllerSwitchStatusAsync(WorkflowQueueIdentity peer, Func<bool> mayDispatch,
            CancellationToken ct = default) =>
            SendReviewedStartupRequestAsync<PlayniteStatusDto>(peer, HttpMethod.Get, Root + "/status?live=true",
                null, PlayniteReturnObservation.ForegroundResponseLimit, TimeSpan.FromSeconds(40),
                requireNoStore: false, mayDispatch, ct);

        internal Task<PlayniteLaunchResultDto?> SwitchControllerAtReviewedCoreAsync(
            WorkflowQueueIdentity peer, string? displayId, PlayniteSwitchReturnAnchor source, Func<bool> mayDispatch,
            CancellationToken ct = default) =>
            SendReviewedStartupRequestAsync<PlayniteLaunchResultDto>(peer, HttpMethod.Post,
                Root + "/switch-reviewed", new PlayniteReviewedSwitchRequest(displayId, source), 8192, TimeSpan.FromSeconds(40),
                requireNoStore: false, mayDispatch, ct,
                acceptConflict: value => value is { Ok: false, Outcome: "refused" });

        private static async Task<T?> SendReviewedStartupRequestAsync<T>(WorkflowQueueIdentity peer, HttpMethod method,
            string route, object? body, int maximumBytes, TimeSpan timeout, bool requireNoStore,
            Func<bool> mayDispatch, CancellationToken ct, Func<T, bool>? acceptConflict = null) where T : class
        {
            bool SamePeer() => PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
            if (!mayDispatch() || !SamePeer()) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(timeout);
            try
            {
                var expected = new PaRuX.Server.ExpectedPeerIdentity(peer.ProcessId, peer.ProcessStartUtcTicks, peer.ImagePath);
                using var client = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
                    endpoint => endpoint.Port == peer.Endpoint.Port ? new[] { expected } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
                    allowUnattestedWhenPlatformUnsupported: false));
                using var request = new HttpRequestMessage(method, new Uri(peer.Endpoint, route));
                request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
                if (body is not null) request.Content = JsonContent.Create(body);
                if (!mayDispatch() || !SamePeer()) return null;
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                bool rejected = response.StatusCode == HttpStatusCode.Conflict;
                if (!SamePeer() || (response.StatusCode != HttpStatusCode.OK && !(rejected && acceptConflict is not null))
                    || response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.ContentEncoding.Count != 0
                    || (requireNoStore && response.Headers.CacheControl?.NoStore != true)) return null;
                var result = await ReviewedAuditHttpBody.ReadAsync<T>(response, maximumBytes, budget.Token,
                    expectedStatus: rejected ? HttpStatusCode.Conflict : HttpStatusCode.OK).ConfigureAwait(false);
                return SamePeer() && (!rejected || (result is not null && acceptConflict!(result))) ? result : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or LocalAiException
                or JsonException or InvalidOperationException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }

        public Task<GamingCallResult<PlayniteLaunchResultDto>> SwitchReviewedAsync(string? displayId,
            PlayniteSwitchReturnAnchor source, CancellationToken ct = default) =>
            SendAsync<PlayniteLaunchResultDto>(HttpMethod.Post, Root + "/switch-reviewed", new PlayniteReviewedSwitchRequest(displayId, source), ct);

        public Task<GamingCallResult<PlayniteInstallPlanDto>> GetInstallPlanAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteInstallPlanDto>(HttpMethod.Get, Root + "/install/plan", null, ct);

        public Task<GamingCallResult<PlayniteInstallStatusDto>> InstallAsync(PlayniteInstallRequest request, CancellationToken ct = default) =>
            SendAsync<PlayniteInstallStatusDto>(HttpMethod.Post, Root + "/install", request, ct);

        public Task<GamingCallResult<PlayniteInstallStatusDto>> GetInstallStatusAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteInstallStatusDto>(HttpMethod.Get, Root + "/install/status", null, ct);

        public Task<GamingCallResult<PlayniteInstallStatusDto>> CancelInstallAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteInstallStatusDto>(HttpMethod.Post, Root + "/install/cancel", null, ct);

        // ---- Optional Aniki ReMake Fullscreen theme (Detect -> Locate / Install with PaRuX / Skip) ----

        public Task<GamingCallResult<PlayniteThemeStatusDto>> GetThemeStatusAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemeStatusDto>(HttpMethod.Get, Root + "/theme/status", null, ct);

        public Task<GamingCallResult<PlayniteThemePlanDto>> GetThemePlanAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemePlanDto>(HttpMethod.Get, Root + "/theme/plan", null, ct);

        public Task<GamingCallResult<PlayniteThemeInstallStatusDto>> InstallThemeAsync(PlayniteThemeInstallRequest request, CancellationToken ct = default) =>
            SendAsync<PlayniteThemeInstallStatusDto>(HttpMethod.Post, Root + "/theme/install", request, ct);

        public Task<GamingCallResult<PlayniteThemeInstallStatusDto>> GetThemeInstallStatusAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemeInstallStatusDto>(HttpMethod.Get, Root + "/theme/install/status", null, ct);

        public Task<GamingCallResult<PlayniteThemeInstallStatusDto>> CancelThemeInstallAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemeInstallStatusDto>(HttpMethod.Post, Root + "/theme/install/cancel", null, ct);

        public Task<GamingCallResult<PlayniteThemeComponentDto>> LocateThemeAsync(string path, CancellationToken ct = default) =>
            SendAsync<PlayniteThemeComponentDto>(HttpMethod.Post, Root + "/theme/locate", new PlayniteThemeLocateRequest { Path = path }, ct);

        public Task<GamingCallResult<PlayniteThemeComponentDto>> SkipThemeAsync(bool skip, CancellationToken ct = default) =>
            SendAsync<PlayniteThemeComponentDto>(HttpMethod.Post, Root + (skip ? "/theme/skip" : "/theme/unskip"), null, ct);

        /// <summary>Selects Aniki ReMake in Playnite's Fullscreen configuration. The caller must have shown the consent text first.</summary>
        public Task<GamingCallResult<PlayniteThemeActionResultDto>> SelectThemeAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemeActionResultDto>(HttpMethod.Post, Root + "/theme/select", new PlayniteThemeConsentRequest { Consent = true }, ct);

        public Task<GamingCallResult<PlayniteThemeActionResultDto>> SelectReviewedThemeAsync(string review, CancellationToken ct = default) =>
            SendAsync<PlayniteThemeActionResultDto>(HttpMethod.Post, Root + "/theme/select-reviewed",
                new PlayniteThemeReviewedSelectionRequest { Consent = true, SelectionReview = review }, ct, HttpStatusCode.OK);

        public Task<GamingCallResult<PlayniteThemeActionResultDto>> RestoreThemeSelectionAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemeActionResultDto>(HttpMethod.Post, Root + "/theme/restore-selection", new PlayniteThemeConsentRequest { Consent = true }, ct);

        public Task<GamingCallResult<PlayniteThemeActionResultDto>> RollbackThemeAsync(CancellationToken ct = default) =>
            SendAsync<PlayniteThemeActionResultDto>(HttpMethod.Post, Root + "/theme/rollback", new PlayniteThemeConsentRequest { Consent = true }, ct);

        /// <summary>Streaming mode status (existing owner-only endpoint), shown on the Console Mode page.</summary>
        public Task<GamingCallResult<JsonElement>> GetStreamingStatusAsync(CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Get, "/api/v1/gaming/streaming", null, ct);

        public Task<GamingCallResult<JsonElement>> StartStreamingAsync(bool allowStartSunshine, CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Post, "/api/v1/gaming/streaming/start",
                new { allowStartSunshine, allowDisplayChange = false }, ct);

        /// <summary>
        /// Streaming start with the owner's chosen screen and mode. A display change is sent only when the owner consented
        /// (<paramref name="allowDisplayChange"/>) and the choice actually has a display; otherwise the display is left unchanged.
        /// A refusal (for example "Chosen display is not connected ...") comes back in <see cref="GamingCallResult{T}.Error"/>.
        /// </summary>
        public Task<GamingCallResult<JsonElement>> StartStreamingAsync(bool allowStartSunshine, StreamingStartChoice choice, bool allowDisplayChange,
            CancellationToken ct = default)
        {
            bool change = allowDisplayChange && choice.AllowDisplayChange && choice.Display is not null;
            StreamingDisplayPayload? d = change ? choice.Display : null;
            object? display = d is null ? null : new { displayId = d.DisplayId, kind = d.Kind, value = d.Value, stableId = d.StableId };
            object[] known = choice.KnownDisplays
                .Select(k => (object)new { displayId = k.DisplayId, stableId = k.StableId })
                .ToArray();
            return SendAsync<JsonElement>(HttpMethod.Post, "/api/v1/gaming/streaming/start",
                new { allowStartSunshine, allowDisplayChange = change, display, knownDisplays = known }, ct);
        }

        public Task<GamingCallResult<JsonElement>> StopStreamingAsync(CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Post, "/api/v1/gaming/streaming/stop", null, ct);

        // ---- Opt-in Console power plan (owner-only Core endpoints; the Core keeps the crash-safe restore point) ----

        public Task<GamingCallResult<JsonElement>> GetPowerProfileAsync(CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Get, "/api/v1/gaming/power-profile", null, ct);

        public Task<GamingCallResult<JsonElement>> ApplyPowerProfileAsync(string planId, CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Post, "/api/v1/gaming/power-profile/apply", new { planId, allowPowerPlanChange = true }, ct);

        public Task<GamingCallResult<JsonElement>> RestorePowerProfileAsync(CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Post, "/api/v1/gaming/power-profile/restore", null, ct);

        // ---- Xbox Game Bar block (owner-only Core endpoints; HKCU only, the Core keeps the restore point) ----

        public Task<GamingCallResult<JsonElement>> GetGameBarAsync(CancellationToken ct = default) =>
            SendAsync<JsonElement>(HttpMethod.Get, "/api/v1/gaming/game-bar", null, ct);

        internal Task<GamingCallResult<JsonElement>> ApplyGameBarBlockAsync(bool permanent, Func<bool> mayDispatch,
            CancellationToken ct = default) =>
            SendGameBarMutationAsync("/api/v1/gaming/game-bar/apply", new { allowGameBarChange = true, permanent }, ct, mayDispatch);

        public Task<GamingCallResult<JsonElement>> RestoreGameBarAsync(bool includePermanent = false, CancellationToken ct = default) =>
            SendGameBarMutationAsync("/api/v1/gaming/game-bar/restore", new { includePermanent }, ct);

        private static async Task<GamingCallResult<JsonElement>> SendGameBarMutationAsync(string path, object body,
            CancellationToken ct, Func<bool>? mayDispatch = null)
        {
            await GameBarMutationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (mayDispatch?.Invoke() == false)
                    return GamingCallResult<JsonElement>.Fail("The Console Game Bar request is no longer current.");
                return await SendAsync<JsonElement>(HttpMethod.Post, path, body, ct, mayDispatch: mayDispatch)
                    .ConfigureAwait(false);
            }
            finally { GameBarMutationGate.Release(); }
        }

        private static async Task<GamingCallResult<T>> SendAsync<T>(HttpMethod method, string path, object? body,
            CancellationToken ct, HttpStatusCode? expectedSuccess = null, Func<bool>? mayDispatch = null)
        {
            try
            {
                ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
                using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') + path);
                request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
                if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions);
                if (mayDispatch?.Invoke() == false)
                    return GamingCallResult<T>.Fail("The Console Game Bar request is no longer current.");
                using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
                if (expectedSuccess is { } expected && response.IsSuccessStatusCode && response.StatusCode != expected)
                    return GamingCallResult<T>.Fail("The gaming service did not return the expected confirmation.");
                return await GamingResponseReader.ReadAsync<T>(response, JsonOptions, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return GamingCallResult<T>.Fail(ex.Message); }
        }
    }
}
