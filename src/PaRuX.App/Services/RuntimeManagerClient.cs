using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed class RuntimeManagerClient
    {
        public static RuntimeManagerClient Current { get; } = new RuntimeManagerClient();

        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(35));
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        private const string GgufNodeRoute = "/api/v1/media/gguf-node";

        private RuntimeManagerClient() { }

        public Task<RuntimeManagerHardwareStatus> GetStatusAsync(CancellationToken ct) =>
            SendAsync<RuntimeManagerHardwareStatus>(HttpMethod.Get, "/api/v1/runtime/status", null, ct);

        public Task<List<ComponentStatus>> GetComponentsAsync(CancellationToken ct) =>
            SendAsync<List<ComponentStatus>>(HttpMethod.Get, "/api/v1/runtime/components", null, ct);

        public Task<ComponentStatus> LocateAsync(string componentId, string path, CancellationToken ct) =>
            SendAsync<ComponentStatus>(HttpMethod.Post,
                "/api/v1/runtime/components/" + Uri.EscapeDataString(componentId) + "/locate",
                new ComponentLocateRequest { Path = path }, ct);

        public Task<ComponentStatus> RemoveLocationAsync(string componentId, CancellationToken ct) =>
            SendAsync<ComponentStatus>(HttpMethod.Post,
                "/api/v1/runtime/components/" + Uri.EscapeDataString(componentId) + "/remove-location", null, ct);

        public Task<ComponentStatus> RemoveManagedAsync(string componentId, CancellationToken ct) =>
            SendAsync<ComponentStatus>(HttpMethod.Post,
                "/api/v1/runtime/components/" + Uri.EscapeDataString(componentId) + "/remove-managed", null, ct);

        public Task<ComponentStatus> SkipAsync(string componentId, CancellationToken ct) =>
            SendAsync<ComponentStatus>(HttpMethod.Post,
                "/api/v1/runtime/components/" + Uri.EscapeDataString(componentId) + "/skip", null, ct);

        public Task<ComponentStatus> UnskipAsync(string componentId, CancellationToken ct) =>
            SendAsync<ComponentStatus>(HttpMethod.Post,
                "/api/v1/runtime/components/" + Uri.EscapeDataString(componentId) + "/unskip", null, ct);

        public Task<List<RuntimeBuildOption>> GetAvailableBuildsAsync(string backend, CancellationToken ct) =>
            SendAsync<List<RuntimeBuildOption>>(HttpMethod.Get,
                "/api/v1/runtime/builds/available?backend=" + Uri.EscapeDataString(backend), null, ct);

        internal async Task<IReadOnlyList<ReviewedComfyRuntimeOffer>> GetReviewedComfyBuildsAsync(CancellationToken ct)
        {
            var peer = PaRuXServerController.TryReadReviewedCoreIdentity()
                ?? throw new LocalAiException("The owned PaRuX Core is not available for exact ComfyUI review.");
            var rows = await ReviewedComfyRuntimeOffer.ObserveCoreAsync(peer, PaRuXServerController.TryReadReviewedCoreIdentity,
                (core, token) => MediaCheckpointsClient.SendReviewedAsync<List<RuntimeBuildOption>>(core,
                    "/api/v1/runtime/builds/available?backend=media-comfyui", null, token, method: HttpMethod.Get,
                    maximumResponseBytes: 512 * 1024, timeout: TimeSpan.FromSeconds(15)), ct).ConfigureAwait(false);
            return ReviewedComfyRuntimeOffer.Capture(peer, rows);
        }

        internal Task<RuntimeInstallStatus> StartReviewedComfyInstallAsync(ReviewedComfyRuntimeOffer offer, CancellationToken ct) =>
            ReviewedComfyRuntimeOffer.ObserveCoreAsync(offer.Core, PaRuXServerController.TryReadReviewedCoreIdentity,
                (core, token) => MediaCheckpointsClient.SendReviewedAsync<RuntimeInstallStatus>(core,
                    "/api/v1/runtime/builds/install", offer.ToRequest(), token, timeout: TimeSpan.FromSeconds(15)), ct);

        internal async Task<RuntimeInstallStatus> WaitForReviewedComfyInstallAsync(ReviewedComfyRuntimeOffer offer,
            string id, Action<RuntimeInstallStatus> progress, CancellationToken ct)
        {
            while (true)
            {
                RuntimeInstallStatus status = await ReviewedComfyRuntimeOffer.ObserveCoreAsync(offer.Core,
                    PaRuXServerController.TryReadReviewedCoreIdentity,
                    (core, token) => MediaCheckpointsClient.SendReviewedAsync<RuntimeInstallStatus>(core,
                        "/api/v1/runtime/builds/install/" + Uri.EscapeDataString(id), null, token,
                        method: HttpMethod.Get, timeout: TimeSpan.FromSeconds(15)), ct).ConfigureAwait(false);
                progress(status);
                if (RuntimeInstallObservation.IsTerminal(status.Stage)) return status;
                await Task.Delay(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false);
            }
        }

        internal async Task CancelReviewedComfyInstallAsync(ReviewedComfyRuntimeOffer offer, string id, CancellationToken ct)
        {
            var status = await ReviewedComfyRuntimeOffer.ObserveCoreAsync(offer.Core,
                PaRuXServerController.TryReadReviewedCoreIdentity,
                (core, token) => MediaCheckpointsClient.SendReviewedStatusAsync(core,
                    "/api/v1/runtime/builds/install/" + Uri.EscapeDataString(id) + "/cancel", token, TimeSpan.FromSeconds(12)), ct)
                .ConfigureAwait(false);
            if ((int)status is < 200 or >= 300)
                throw new LocalAiException("The reviewed Core did not confirm install cancellation.");
        }

        internal Task<List<ComponentStatus>> GetReviewedRollbackComponentsAsync(WorkflowQueueIdentity core,
            CancellationToken ct) =>
            ReviewedComfyRuntimeOffer.ObserveCoreAsync(core, PaRuXServerController.TryReadReviewedCoreIdentity,
                (peer, token) => MediaCheckpointsClient.SendReviewedAsync<List<ComponentStatus>>(peer,
                    "/api/v1/runtime/components", null, token, method: HttpMethod.Get,
                    maximumResponseBytes: 512 * 1024, timeout: TimeSpan.FromSeconds(15)), ct);

        internal Task<List<RuntimeBuildOption>> GetReviewedRollbackInventoryAsync(
            WorkflowQueueIdentity core, string backend, CancellationToken ct) =>
            ReviewedComfyRuntimeOffer.ObserveCoreAsync(core, PaRuXServerController.TryReadReviewedCoreIdentity,
                (peer, token) => MediaCheckpointsClient.SendReviewedAsync<List<RuntimeBuildOption>>(peer,
                    "/api/v1/runtime/builds/installed?backend=" + Uri.EscapeDataString(backend), null, token,
                    method: HttpMethod.Get, maximumResponseBytes: 512 * 1024, timeout: TimeSpan.FromSeconds(15)), ct);

        internal async Task<bool> ApplyReviewedRollbackAsync(WorkflowQueueIdentity core,
            ReviewedRuntimeRollback selected, ReviewedRuntimeRollback? reviewedIncumbent, string componentId, Func<bool> isCurrentView, CancellationToken ct)
        {
            // Refresh on the same connected Core before the single apply; do not dispatch
            // an already-active, missing, or no longer uniquely installed configuration.
            if (!isCurrentView()) return false;
            List<ComponentStatus> components = await GetReviewedRollbackComponentsAsync(core, ct);
            if (!isCurrentView() || !ReviewedRuntimeRollback.IsManagedRollbackComponent(componentId, components))
                return false;
            List<RuntimeBuildOption> rows = await GetReviewedRollbackInventoryAsync(core, selected.Backend, ct);
            if (!isCurrentView()
                || !ReviewedRuntimeRollback.TryObserveIncumbent(selected.Backend, rows, out var currentIncumbent)
                || currentIncumbent != reviewedIncumbent
                || !ReviewedRuntimeRollback.Targets(selected.Backend, rows).Contains(selected))
                return false;
            var request = new RuntimeRollbackRequest
            {
                Backend = selected.Backend, Tag = selected.Tag, Variant = selected.Variant,
                CudaToolkit = selected.CudaToolkit, AutoUnload = true
            };
            ReviewedRollbackAcknowledgement receipt = await ReviewedComfyRuntimeOffer.ObserveCoreAsync(core,
                PaRuXServerController.TryReadReviewedCoreIdentity,
                (peer, token) => MediaCheckpointsClient.SendReviewedAsync<ReviewedRollbackAcknowledgement>(peer,
                    "/api/v1/runtime/builds/rollback", request, token, timeout: TimeSpan.FromSeconds(35),
                    readResponse: async (response, readToken) =>
                    {
                        if (response.StatusCode != System.Net.HttpStatusCode.OK
                            || response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.ContentRange is not null
                            || response.Content.Headers.ContentEncoding.Count != 0
                            || response.Content.Headers.ContentType?.MediaType != "application/json")
                            throw new LocalAiException("Core did not confirm the reviewed runtime rollback.");
                        string json = await response.Content.ReadAsStringAsync(readToken).ConfigureAwait(false);
                        using JsonDocument document = JsonDocument.Parse(json);
                        return new ReviewedRollbackAcknowledgement(selected.MatchesAcknowledgement(document.RootElement));
                    }), ct);
            return receipt.Matches;
        }

        private sealed record ReviewedRollbackAcknowledgement(bool Matches);

        public Task<List<RuntimeBuildOption>> GetInstalledBuildsAsync(string backend, CancellationToken ct) =>
            SendAsync<List<RuntimeBuildOption>>(HttpMethod.Get,
                "/api/v1/runtime/builds/installed?backend=" + Uri.EscapeDataString(backend), null, ct);

        public Task<RuntimeInstallStatus> StartInstallAsync(string backend, string tag, string? variant, CancellationToken ct, bool autoUnload = false) =>
            SendAsync<RuntimeInstallStatus>(HttpMethod.Post, "/api/v1/runtime/builds/install",
                new RuntimeInstallRequest { Backend = backend, Tag = tag, Variant = variant, AutoUnload = autoUnload }, ct);

        public Task<List<RuntimeInstallStatus>> ListInstallsAsync(CancellationToken ct) =>
            SendAsync<List<RuntimeInstallStatus>>(HttpMethod.Get, "/api/v1/runtime/builds/install", null, ct);

        public Task<RuntimeInstallStatus> GetInstallAsync(string id, CancellationToken ct) =>
            SendAsync<RuntimeInstallStatus>(HttpMethod.Get,
                "/api/v1/runtime/builds/install/" + Uri.EscapeDataString(id), null, ct);

        public async Task<RuntimeInstallStatus> WaitForInstallAsync(
            string id, Action<RuntimeInstallStatus> progress, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RuntimeInstallStatus status = await GetInstallAsync(id, ct).ConfigureAwait(false);
                progress?.Invoke(status);
                if (RuntimeInstallObservation.IsTerminal(status.Stage))
                    return status;
                await Task.Delay(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false);
            }
        }

        public Task CancelInstallAsync(string id, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/runtime/builds/install/" + Uri.EscapeDataString(id) + "/cancel", null, ct);

        public Task RollbackAsync(string backend, string tag, string? variant, CancellationToken ct, string? cudaToolkit = null, bool autoUnload = false) =>
            SendNoContentAsync(HttpMethod.Post, "/api/v1/runtime/builds/rollback",
                new RuntimeRollbackRequest { Backend = backend, Tag = tag, Variant = variant, CudaToolkit = cudaToolkit, AutoUnload = autoUnload }, ct);

        public Task ResetToDefaultAsync(string backend, CancellationToken ct, bool autoUnload = false) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/runtime/builds/reset?backend=" + Uri.EscapeDataString(backend) + (autoUnload ? "&autoUnload=true" : string.Empty),
                null, ct);

        // ---- PaRuX Inference Performance Engine ----

        public Task<RuntimePerformanceTuneRun> StartPerformanceTuneAsync(
            RuntimePerformanceTuneRequest request, CancellationToken ct) =>
            SendAsync<RuntimePerformanceTuneRun>(HttpMethod.Post, "/api/v1/runtime/performance/tune", request, ct);

        public Task<RuntimePerformanceTuneRun> GetPerformanceTuneAsync(string id, CancellationToken ct) =>
            SendAsync<RuntimePerformanceTuneRun>(HttpMethod.Get,
                "/api/v1/runtime/performance/tune/" + Uri.EscapeDataString(id), null, ct);

        public Task<List<RuntimePerformanceProfileSelection>> GetPerformanceProfilesAsync(CancellationToken ct) =>
            SendAsync<List<RuntimePerformanceProfileSelection>>(
                HttpMethod.Get, "/api/v1/runtime/performance/profiles", null, ct);

        public Task<List<RuntimeRegressionEvidenceDto>> GetRegressionEvidenceAsync(CancellationToken ct) =>
            SendAsync<List<RuntimeRegressionEvidenceDto>>(
                HttpMethod.Get, "/api/v1/runtime/performance/regressions", null, ct);

        public Task CancelPerformanceTuneAsync(string id, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/runtime/performance/tune/" + Uri.EscapeDataString(id) + "/cancel", null, ct);

        public async Task<RuntimePerformanceTuneRun> WaitForPerformanceTuneAsync(
            string id, Action<RuntimePerformanceTuneRun> progress, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RuntimePerformanceTuneRun status = await GetPerformanceTuneAsync(id, ct).ConfigureAwait(false);
                progress?.Invoke(status);
                if (status.Status is "completed" or "failed" or "cancelled") return status;
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct).ConfigureAwait(false);
            }
        }

        public Task<RuntimePerformanceStatusDto> GetPerformanceStatusAsync(CancellationToken ct) =>
            SendAsync<RuntimePerformanceStatusDto>(HttpMethod.Get, "/api/v1/runtime/performance/status", null, ct);

        public async Task<string> SetPerformanceModeAsync(string mode, CancellationToken ct)
        {
            JsonElement result = await SendAsync<JsonElement>(HttpMethod.Post,
                "/api/v1/runtime/performance/mode", new SetRuntimePerformanceModeRequest { Mode = mode }, ct).ConfigureAwait(false);
            return result.TryGetProperty("mode", out JsonElement value) ? value.GetString() ?? mode : mode;
        }

        public Task<RuntimeOptimizationRun> StartOptimizeAsync(RuntimeOptimizationRequest request, CancellationToken ct) =>
            SendAsync<RuntimeOptimizationRun>(HttpMethod.Post, "/api/v1/runtime/performance/optimize", request, ct);

        public Task<RuntimeOptimizationRun> GetOptimizeAsync(string id, CancellationToken ct) =>
            SendAsync<RuntimeOptimizationRun>(HttpMethod.Get,
                "/api/v1/runtime/performance/optimize/" + Uri.EscapeDataString(id), null, ct);

        public Task CancelOptimizeAsync(string id, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/runtime/performance/optimize/" + Uri.EscapeDataString(id) + "/cancel", null, ct);

        public async Task<RuntimeOptimizationRun> WaitForOptimizeAsync(
            string id, Action<RuntimeOptimizationRun> progress, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RuntimeOptimizationRun status = await GetOptimizeAsync(id, ct).ConfigureAwait(false);
                progress?.Invoke(status);
                if (status.Status is "completed" or "failed" or "cancelled") return status;
                await Task.Delay(TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
            }
        }

        public Task<RuntimeBuildRaceStatusDto> StartBuildRaceAsync(RuntimeBuildRaceRequest request, CancellationToken ct) =>
            SendAsync<RuntimeBuildRaceStatusDto>(HttpMethod.Post, "/api/v1/runtime/performance/build-race", request, ct);

        public Task<RuntimeBuildRaceStatusDto> GetBuildRaceAsync(string id, CancellationToken ct) =>
            SendAsync<RuntimeBuildRaceStatusDto>(HttpMethod.Get,
                "/api/v1/runtime/performance/build-race/" + Uri.EscapeDataString(id), null, ct);

        public Task CancelBuildRaceAsync(string id, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/runtime/performance/build-race/" + Uri.EscapeDataString(id) + "/cancel", null, ct);

        public async Task<RuntimeBuildRaceStatusDto> WaitForBuildRaceAsync(
            string id, Action<RuntimeBuildRaceStatusDto> progress, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RuntimeBuildRaceStatusDto status = await GetBuildRaceAsync(id, ct).ConfigureAwait(false);
                progress?.Invoke(status);
                if (status.Status is "completed" or "failed" or "cancelled") return status;
                await Task.Delay(TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
            }
        }

        public Task<RuntimeBackendRaceResult> RunBackendRaceAsync(
            RuntimeBackendRaceRequest request, CancellationToken ct) =>
            SendAsync<RuntimeBackendRaceResult>(HttpMethod.Post,
                "/api/v1/runtime/performance/backend-race", request, ct);

        public Task<GgufNodeStatusDto> GetGgufNodeStatusAsync(CancellationToken ct) =>
            SendAsync<GgufNodeStatusDto>(HttpMethod.Get, GgufNodeRoute, null, ct);

        /// <summary>Installs the pinned ComfyUI-GGUF node. The server requires explicit consent, which this client always sends
        /// after the view has shown the consent dialog.</summary>
        public Task<GgufNodeOperationDto> InstallGgufNodeAsync(CancellationToken ct) =>
            SendAsync<GgufNodeOperationDto>(HttpMethod.Post, GgufNodeRoute + "/install", new { consent = true }, ct, operationResult: true);

        public Task<GgufNodeOperationDto> VerifyGgufNodeAsync(CancellationToken ct) =>
            SendAsync<GgufNodeOperationDto>(HttpMethod.Post, GgufNodeRoute + "/verify", null, ct, operationResult: true);

        public Task<GgufNodeOperationDto> UninstallGgufNodeAsync(CancellationToken ct) =>
            SendAsync<GgufNodeOperationDto>(HttpMethod.Post, GgufNodeRoute + "/uninstall", null, ct, operationResult: true);

        private static async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, bool operationResult = false)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await ToExceptionAsync(response, ct, operationResult).ConfigureAwait(false);
            T? value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty Runtime Manager response.");
            return value;
        }

        private static async Task SendNoContentAsync(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await ToExceptionAsync(response, ct).ConfigureAwait(false);
        }

        private static async Task<Exception> ToExceptionAsync(HttpResponseMessage response, CancellationToken ct, bool operationResult = false)
        {
            string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? parsedError = TryExtractErrorMessage(detail, operationResult);
            if (!string.IsNullOrWhiteSpace(parsedError))
                return new LocalAiException(parsedError);
            return new LocalAiException("Runtime Manager request failed (" + (int)response.StatusCode + "): " + detail);
        }

        /// <param name="operationResult">True for GGUF node operations: a failed operation answers 409 with an operation
        /// result whose human-readable text is in "message" rather than "error".</param>
        private static string? TryExtractErrorMessage(string detail, bool operationResult = false)
        {
            if (string.IsNullOrWhiteSpace(detail)) return null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(detail);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("error", out JsonElement errorProp) && errorProp.ValueKind == JsonValueKind.String)
                        return errorProp.GetString();
                    if (doc.RootElement.TryGetProperty("detail", out JsonElement detailProp) && detailProp.ValueKind == JsonValueKind.String)
                        return detailProp.GetString();
                    if (operationResult && doc.RootElement.TryGetProperty("message", out JsonElement messageProp) && messageProp.ValueKind == JsonValueKind.String)
                        return messageProp.GetString();
                }
            }
            catch (JsonException) { }
            return null;
        }
    }

    /// <summary>Status of the PaRuX-managed ComfyUI-GGUF node. State: not_installed, installed_unverified, verified,
    /// user_managed, pin_missing or runtime_not_managed.</summary>
    public sealed class GgufNodeStatusDto
    {
        public string State { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string? Commit { get; set; }
        public string? PinCommit { get; set; }
    }

    /// <summary>Result of a GGUF node install, verify or uninstall.</summary>
    public sealed class GgufNodeOperationDto
    {
        public bool Success { get; set; }
        public string Outcome { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public GgufNodeStatusDto Status { get; set; } = new GgufNodeStatusDto();
    }
}
