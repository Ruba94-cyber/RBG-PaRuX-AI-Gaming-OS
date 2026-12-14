using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    internal enum PortableInstallRecoveryState
    {
        UnknownPreserve,
        PreparedNoFilesystemObserved,
        StagingObservedPreserve,
        PublishedUnregisteredOrMetadataRemovedPreserve,
        ReferencedPreserve
    }

    internal sealed record PortableInstallRecoveryReview(
        IReadOnlyList<PortableInstallRecoveryState> Entries, bool Partial);

    public sealed class GamingOrchestratorClient
    {
        public static GamingOrchestratorClient Current { get; } = new GamingOrchestratorClient();

        private static readonly HttpClient HttpClient = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(10));
        // Large local archives need a dedicated opt-in transfer timeout. Ordinary
        // Gaming control/status requests retain their tight ten-second budget.
        private static readonly HttpClient InspectionHttpClient =
            PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(10));
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        private GamingOrchestratorClient() { }

        // Read paths keep their null/empty results: the status page refreshes them and shows what it has.
        public async Task<GamingStatusDto?> GetStatusAsync(CancellationToken ct = default)
        {
            return (await SendAsync<GamingStatusDto>(HttpMethod.Get, "/api/v1/gaming/status", null, ct).ConfigureAwait(false)).Value;
        }

        // Actions and saves return the reason on refusal, so the Gaming page can show it.
        public Task<GamingCallResult<GamingStatusDto>> EnterGamingAsync(string? profileName = null, CancellationToken ct = default) =>
            SendAsync<GamingStatusDto>(HttpMethod.Post, "/api/v1/gaming/enter",
                new GamingActionRequest { Action = "enter", ProfileName = profileName }, ct);

        public Task<GamingCallResult<GamingStatusDto>> ExitGamingAsync(CancellationToken ct = default) =>
            SendAsync<GamingStatusDto>(HttpMethod.Post, "/api/v1/gaming/exit", null, ct);

        public Task<GamingCallResult<GamingStatusDto>> SuspendGameAsync(CancellationToken ct = default) =>
            SendAsync<GamingStatusDto>(HttpMethod.Post, "/api/v1/gaming/suspend", null, ct);

        public Task<GamingCallResult<GamingStatusDto>> ResumeGameAsync(CancellationToken ct = default) =>
            SendAsync<GamingStatusDto>(HttpMethod.Post, "/api/v1/gaming/resume", null, ct);

        public async Task<List<GamingProfileDto>> ListProfilesAsync(CancellationToken ct = default)
        {
            List<GamingProfileDto>? list = (await SendAsync<List<GamingProfileDto>>(HttpMethod.Get, "/api/v1/gaming/profiles", null, ct).ConfigureAwait(false)).Value;
            return list ?? new List<GamingProfileDto>();
        }

        // The save path must tell a failed load from an empty list, so it receives the reason as well.
        public Task<GamingCallResult<List<GamingProfileDto>>> ListProfilesResultAsync(CancellationToken ct = default) =>
            SendAsync<List<GamingProfileDto>>(HttpMethod.Get, "/api/v1/gaming/profiles", null, ct);

        public Task<GamingCallResult<GamingProfileDto>> SaveProfileAsync(GamingProfileDto profile, CancellationToken ct = default) =>
            SendAsync<GamingProfileDto>(HttpMethod.Post, "/api/v1/gaming/profiles", profile, ct);

        public async Task<List<GamingProviderStatusDto>> ListProvidersAsync(CancellationToken ct = default)
        {
            List<GamingProviderStatusDto>? list = (await SendAsync<List<GamingProviderStatusDto>>(HttpMethod.Get, "/api/v1/gaming/providers", null, ct).ConfigureAwait(false)).Value;
            return list ?? new List<GamingProviderStatusDto>();
        }

        // First-party HTTP(S) game download queue. All mutations require desktop ownership in Core.
        // Transfers never execute the downloaded file or run while Gaming is active.
        public Task<GamingCallResult<List<GameDownloadDto>>> ListGameDownloadsAsync(CancellationToken ct = default) =>
            SendAsync<List<GameDownloadDto>>(HttpMethod.Get, "/api/v1/gaming/downloads", null, ct);

        private sealed record PortableRecoveryWireEntry(string? OperationId, string? State);
        private sealed record PortableRecoveryWire(List<PortableRecoveryWireEntry?>? Entries, bool? Truncated);

        /// <summary>Explicit owner restart review only. Reads a running Core, never starts it or changes files.</summary>
        internal async Task<PortableInstallRecoveryReview?> ReviewPortableInstallRecoveryAsync(CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            CancellationToken readToken = deadline.Token;
            try
            {
                var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(readToken).ConfigureAwait(false);
                if (bootstrap is null) return null;
                using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') +
                    "/api/v1/gaming/downloads/portable/recovery");
                request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
                using var response = await HttpClient.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, readToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                await response.Content.LoadIntoBufferAsync(64 * 1024, readToken).ConfigureAwait(false);
                var wire = await response.Content.ReadFromJsonAsync<PortableRecoveryWire>(JsonOptions, readToken).ConfigureAwait(false);
                if (wire is not { Entries: { } entries, Truncated: bool partial }) return null;

                var projected = new List<PortableInstallRecoveryState>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in entries)
                {
                    readToken.ThrowIfCancellationRequested();
                    if (row?.OperationId is not { Length: > 0 and <= 100 } id ||
                        string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    {
                        partial = true;
                        continue;
                    }
                    if (row.State == "CompletedPreserve") continue;
                    if (projected.Count == 50) { partial = true; break; }
                    var state = row.State switch
                    {
                        "UnknownPreserve" => PortableInstallRecoveryState.UnknownPreserve,
                        "PreparedNoFilesystemObserved" => PortableInstallRecoveryState.PreparedNoFilesystemObserved,
                        "StagingObservedPreserve" => PortableInstallRecoveryState.StagingObservedPreserve,
                        "PublishedUnregisteredOrMetadataRemovedPreserve" =>
                            PortableInstallRecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve,
                        "ReferencedPreserve" => PortableInstallRecoveryState.ReferencedPreserve,
                        _ => (PortableInstallRecoveryState?)null
                    };
                    partial |= state is null;
                    projected.Add(state ?? PortableInstallRecoveryState.UnknownPreserve);
                }
                return new(projected, partial);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; } // Old Core, refused/unavailable or malformed reply: not verified-empty.
        }

        public Task<GamingCallResult<GameDownloadDto>> EnqueueGameDownloadAsync(GameDownloadRequest request, CancellationToken ct = default) =>
            SendAsync<GameDownloadDto>(HttpMethod.Post, "/api/v1/gaming/downloads", request, ct);

        // Read-only status: embedded engine is bundled in Core, no external daemon.
        public Task<GamingCallResult<GameTorrentEngineStatusDto>> GetGameTorrentEngineAsync(CancellationToken ct = default) =>
            SendAsync<GameTorrentEngineStatusDto>(HttpMethod.Get, "/api/v1/gaming/downloads/torrent-engine", null, ct);

        // Optional external torrent client adapter (user's own qBittorrent on loopback). Off until configured.
        public Task<GamingCallResult<GameTorrentClientStatusDto>> GetGameTorrentClientAsync(CancellationToken ct = default) =>
            SendAsync<GameTorrentClientStatusDto>(HttpMethod.Get, "/api/v1/gaming/downloads/torrent-client", null, ct);

        public Task<GamingCallResult<GameTorrentClientStatusDto>> ConfigureGameTorrentClientAsync(
            GameTorrentClientConfigRequest request, CancellationToken ct = default) =>
            SendAsync<GameTorrentClientStatusDto>(HttpMethod.Put, "/api/v1/gaming/downloads/torrent-client", request, ct);

        public Task<GamingCallResult<object>> SetGameDownloadLimitAsync(long bytesPerSecond, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, "/api/v1/gaming/downloads/limit",
                new GameDownloadLimitRequest(bytesPerSecond), ct);

        // Read-only completed-file inspection; no caller-provided absolute path or execution.
        public Task<GamingCallResult<GameInstallerInspectionResult>> InspectCompletedGameDownloadAsync(
            string id, CancellationToken ct = default) =>
            SendAsync<GameInstallerInspectionResult>(HttpMethod.Post,
                "/api/v1/gaming/downloads/" + Uri.EscapeDataString(id) + "/inspect",
                null, ct, InspectionHttpClient);

        // Copies a completed download to PaRuX's managed staging only when
        // the user supplied an independent checksum at download creation.
        public Task<GamingCallResult<GamePackageStageResult>> StageCompletedGameDownloadAsync(
            string id, CancellationToken ct = default) =>
            SendAsync<GamePackageStageResult>(HttpMethod.Post,
                "/api/v1/gaming/downloads/" + Uri.EscapeDataString(id) + "/stage",
                null, ct, InspectionHttpClient);

        /// <summary>Owner-selected retry for a previously consented verified portable ZIP, never a new download or EXE run.</summary>
        public Task<GamingCallResult<GameDownloadDto>> RetryPortableInstallAsync(
            string id, CancellationToken ct = default) =>
            SendAsync<GameDownloadDto>(HttpMethod.Post,
                "/api/v1/gaming/downloads/" + Uri.EscapeDataString(id) + "/portable/retry",
                null, ct, InspectionHttpClient);

        public Task<GamingCallResult<object>> PauseGameDownloadAsync(string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Post, "/api/v1/gaming/downloads/" + Uri.EscapeDataString(id) + "/pause", null, ct);

        public Task<GamingCallResult<object>> ResumeGameDownloadAsync(string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Post, "/api/v1/gaming/downloads/" + Uri.EscapeDataString(id) + "/resume", null, ct);

        public Task<GamingCallResult<object>> RemoveGameDownloadAsync(string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Delete, "/api/v1/gaming/downloads/" + Uri.EscapeDataString(id), null, ct);

        // Local save snapshots are explicit and can stream for several minutes.
        // The Core refuses these calls while Gaming or during Gaming hard-off.
        public Task<GamingCallResult<List<GameSaveBackupDto>>> ListGameSaveBackupsAsync(CancellationToken ct = default) =>
            SendAsync<List<GameSaveBackupDto>>(HttpMethod.Get, "/api/v1/gaming/save-backups", null, ct);

        /// <summary>Read-only list of existing folders that probably hold this game's saves (GAM-005).</summary>
        public Task<GamingCallResult<List<GameSaveHintDto>>> FindGameSaveHintsAsync(
            GameSaveHintRequest request, CancellationToken ct = default) =>
            SendAsync<List<GameSaveHintDto>>(HttpMethod.Post, "/api/v1/gaming/save-hints", request, ct);

        /// <summary>The folder the save backups are mirrored to (cloud-synced folder, NAS or USB), if one is chosen.</summary>
        public Task<GamingCallResult<GameSaveSyncStatusDto>> GetGameSaveSyncAsync(CancellationToken ct = default) =>
            SendAsync<GameSaveSyncStatusDto>(HttpMethod.Get, "/api/v1/gaming/save-backups/sync", null, ct);

        public Task<GamingCallResult<GameSaveSyncStatusDto>> SetGameSaveSyncFolderAsync(string? folder, CancellationToken ct = default) =>
            SendAsync<GameSaveSyncStatusDto>(HttpMethod.Put, "/api/v1/gaming/save-backups/sync", new GameSaveSyncFolderRequest(folder), ct);

        /// <summary>Games whose save history forked between this PC and the mirror, with both sides' metadata.</summary>
        public Task<GamingCallResult<GameSaveSyncConflictsDto>> GetGameSaveConflictsAsync(CancellationToken ct = default) =>
            SendAsync<GameSaveSyncConflictsDto>(HttpMethod.Get, "/api/v1/gaming/save-backups/sync/conflicts", null, ct);

        public Task<GamingCallResult<GameSaveSyncDecisionDto>> ResolveGameSaveConflictAsync(string label, string choice, string reviewRevision, CancellationToken ct = default) =>
            SendAsync<GameSaveSyncDecisionDto>(HttpMethod.Post, "/api/v1/gaming/save-backups/sync/resolve", new GameSaveConflictChoiceRequest(label, choice, reviewRevision), ct);

        public Task<GamingCallResult<GameSaveSyncResultDto>> RunGameSaveSyncAsync(CancellationToken ct = default) =>
            SendAsync<GameSaveSyncResultDto>(HttpMethod.Post, "/api/v1/gaming/save-backups/sync", null, ct, InspectionHttpClient);

        public Task<GamingCallResult<GameSaveBackupDto>> CreateGameSaveBackupAsync(
            GameSaveBackupRequest request, CancellationToken ct = default) =>
            SendAsync<GameSaveBackupDto>(HttpMethod.Post, "/api/v1/gaming/save-backups", request, ct, InspectionHttpClient);

        public Task<GamingCallResult<GameSaveVerificationDto>> VerifyGameSaveBackupAsync(
            string id, CancellationToken ct = default) =>
            SendAsync<GameSaveVerificationDto>(HttpMethod.Post,
                "/api/v1/gaming/save-backups/" + Uri.EscapeDataString(id) + "/verify", null, ct, InspectionHttpClient);

        /// <summary>Dry run of a restore: verifies the archive and lists what would be created or overwritten. Writes nothing.</summary>
        public Task<GamingCallResult<GameSaveRestorePlanDto>> PlanGameSaveRestoreAsync(
            string id, string targetFolder, CancellationToken ct = default) =>
            SendAsync<GameSaveRestorePlanDto>(HttpMethod.Post,
                "/api/v1/gaming/save-backups/" + Uri.EscapeDataString(id) + "/restore-plan",
                new GameSaveRestoreRequest(targetFolder, false), ct, InspectionHttpClient);

        /// <summary>Confirmed restore (the Core makes an automatic pre-restore backup first).</summary>
        public Task<GamingCallResult<GameSaveRestoreResultDto>> RestoreGameSaveAsync(
            string id, string targetFolder, string reviewedFingerprint, CancellationToken ct = default) =>
            SendAsync<GameSaveRestoreResultDto>(HttpMethod.Post,
                "/api/v1/gaming/save-backups/" + Uri.EscapeDataString(id) + "/restore",
                new GameSaveRestoreRequest(targetFolder, true) { ReviewedFingerprint = reviewedFingerprint }, ct, InspectionHttpClient);

        public Task<GamingCallResult<List<StagedGamePackageDto>>> ListStagedPackagesAsync(
            CancellationToken ct = default) =>
            SendAsync<List<StagedGamePackageDto>>(
                HttpMethod.Get, "/api/v1/gaming/installers/staged", null, ct);

        public Task<GamingCallResult<object>> DeleteStagedPackageAsync(
            string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Delete,
                "/api/v1/gaming/installers/staged/" + Uri.EscapeDataString(id), null, ct);

        public Task<GamingCallResult<GamePackageStageResult>> StageGamePackageAsync(
            GamePackageStageRequest request, CancellationToken ct = default) =>
            SendAsync<GamePackageStageResult>(
                HttpMethod.Post, "/api/v1/gaming/installers/stage", request, ct, InspectionHttpClient);

        public Task<GamingCallResult<GameInstallerInspectionResult>> InspectGameInstallerAsync(
            GameInstallerInspectionRequest request, CancellationToken ct = default) =>
            SendAsync<GameInstallerInspectionResult>(
                HttpMethod.Post, "/api/v1/gaming/installers/inspect", request, ct, InspectionHttpClient);

        public Task<GamingCallResult<HidHideHealthDto>> GetHidHideStatusAsync(CancellationToken ct = default) =>
            SendAsync<HidHideHealthDto>(HttpMethod.Get, "/api/v1/gaming/hidhide", null, ct);

        public Task<GamingCallResult<object>> RecoverHidHideAsync(CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Post, "/api/v1/gaming/hidhide/recover", null, ct);

        public Task<GamingCallResult<VirtualPadIsolateResult>> IsolateVirtualPadAsync(
            VirtualPadIsolateRequest request, CancellationToken ct = default) =>
            SendAsync<VirtualPadIsolateResult>(HttpMethod.Post, "/api/v1/gaming/hidhide/isolate", request, ct);

        public Task<GamingCallResult<VirtualPadIsolationState>> GetVirtualPadIsolationAsync(
            string instancePath, CancellationToken ct = default) =>
            SendAsync<VirtualPadIsolationState>(HttpMethod.Get,
                "/api/v1/gaming/hidhide/isolation?path=" + Uri.EscapeDataString(instancePath), null, ct);

        public Task<GamingCallResult<List<GamingControllerStateDto>>> GetControllersAsync(CancellationToken ct = default) =>
            SendAsync<List<GamingControllerStateDto>>(HttpMethod.Get, "/api/v1/gaming/controllers", null, ct);

        public Task<GamingCallResult<GamingDisplaySnapshotDto>> GetDisplayTopologyAsync(CancellationToken ct = default) =>
            SendAsync<GamingDisplaySnapshotDto>(HttpMethod.Get, "/api/v1/gaming/displays", null, ct);

        internal async Task<GamingDisplaySnapshotDto?> ReadRunningDisplayTopologyAsync(
            CancellationToken ct, TimeProvider? timeProvider = null)
        {
            // The one passive recovery read gets its own wall-clock budget, including
            // bootstrap authentication and the body after the headers have arrived.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider ?? TimeProvider.System);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            CancellationToken readToken = attempt.Token;
            try
            {
                readToken.ThrowIfCancellationRequested();
                var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(readToken).ConfigureAwait(false);
                readToken.ThrowIfCancellationRequested();
                if (bootstrap is null) return null;
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    bootstrap.Endpoint.TrimEnd('/') + "/api/v1/gaming/displays");
                request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
                using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readToken)
                    .ConfigureAwait(false);
                readToken.ThrowIfCancellationRequested();
                if (!response.IsSuccessStatusCode) return null;
                await response.Content.LoadIntoBufferAsync(128 * 1024, readToken).ConfigureAwait(false);
                var result = await GamingResponseReader.ReadAsync<GamingDisplaySnapshotDto>(response, JsonOptions, readToken)
                    .ConfigureAwait(false);
                readToken.ThrowIfCancellationRequested();
                return result.Succeeded && result.Value is { Supported: true } ? result.Value : null;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // A local attempt timeout is not retirement of the owner's probe.
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }

        public Task<GamingCallResult<List<GamingDisplayModeOptionDto>>> GetDisplayModesAsync(string displayId, CancellationToken ct = default) =>
            SendAsync<List<GamingDisplayModeOptionDto>>(HttpMethod.Get,
                "/api/v1/gaming/displays/modes?display=" + Uri.EscapeDataString(displayId), null, ct);

        public Task<GamingCallResult<GamingDisplayChangeStatusDto>> GetDisplayChangeAsync(CancellationToken ct = default) =>
            SendAsync<GamingDisplayChangeStatusDto>(HttpMethod.Get, "/api/v1/gaming/displays/change", null, ct);

        public Task<GamingCallResult<GamingDisplayChangeStatusDto>> RequestDisplayChangeAsync(GamingDisplayModeChangeRequest request, CancellationToken ct = default) =>
            SendAsync<GamingDisplayChangeStatusDto>(HttpMethod.Post, "/api/v1/gaming/displays/change", request, ct);

        public Task<GamingCallResult<GamingDisplayChangeStatusDto>> ConfirmDisplayChangeAsync(CancellationToken ct = default) =>
            SendAsync<GamingDisplayChangeStatusDto>(HttpMethod.Post, "/api/v1/gaming/displays/change/confirm", null, ct);

        public Task<GamingCallResult<GamingDisplayChangeStatusDto>> RevertDisplayChangeAsync(CancellationToken ct = default) =>
            SendAsync<GamingDisplayChangeStatusDto>(HttpMethod.Post, "/api/v1/gaming/displays/change/revert", null, ct);

        public Task<GamingCallResult<ControllerProfileEnvelope>> GetControllerProfileAsync(CancellationToken ct = default) =>
            SendAsync<ControllerProfileEnvelope>(HttpMethod.Get, "/api/v1/gaming/controller-profile", null, ct);

        public Task<GamingCallResult<GamingControllerProfile>> SaveControllerProfileAsync(GamingControllerProfile profile, CancellationToken ct = default) =>
            SendAsync<GamingControllerProfile>(HttpMethod.Put, "/api/v1/gaming/controller-profile", profile, ct);

        public Task<GamingCallResult<GameControllerProfileEnvelope>> GetGameControllerProfileAsync(string titleKey, CancellationToken ct = default) =>
            SendAsync<GameControllerProfileEnvelope>(HttpMethod.Get, "/api/v1/gaming/controller-profile/game/" + Uri.EscapeDataString(titleKey), null, ct);

        internal async Task<GameControllerProfileEnvelope?> ObserveGameControllerProfileAsync(string titleKey, CancellationToken ct)
        {
            var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(ct).ConfigureAwait(false);
            if (bootstrap is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') +
                "/api/v1/gaming/controller-profile/game/" + Uri.EscapeDataString(titleKey));
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(4096, ct).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<GameControllerProfileEnvelope>(JsonOptions, ct).ConfigureAwait(false);
        }

        public Task<GamingCallResult<GameControllerProfileEnvelope>> SaveGameControllerProfileAsync(string titleKey, GamingControllerProfile profile, CancellationToken ct = default) =>
            SendAsync<GameControllerProfileEnvelope>(HttpMethod.Put, "/api/v1/gaming/controller-profile/game/" + Uri.EscapeDataString(titleKey), profile, ct);

        public Task<GamingCallResult<object>> RemoveGameControllerProfileAsync(string titleKey, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Delete, "/api/v1/gaming/controller-profile/game/" + Uri.EscapeDataString(titleKey), null, ct);

        public Task<GamingCallResult<GamingControllerProfile>> ResetControllerProfileAsync(CancellationToken ct = default) =>
            SendAsync<GamingControllerProfile>(HttpMethod.Delete, "/api/v1/gaming/controller-profile", null, ct);

        public Task<GamingCallResult<ControllerCalibrationResult>> CalibrateControllerAsync(int slot, CancellationToken ct = default) =>
            SendAsync<ControllerCalibrationResult>(HttpMethod.Post, "/api/v1/gaming/controllers/" + slot + "/calibrate", null, ct);

        public Task<GamingCallResult<GameFolderInspectionDto>> InspectGameFolderAsync(string folder, CancellationToken ct = default) =>
            SendAsync<GameFolderInspectionDto>(HttpMethod.Post, "/api/v1/gaming/library/inspect-folder", new GameFolderInspectRequest(folder), ct);

        public Task<GamingCallResult<List<GameTitleDto>>> GetTitlesAsync(string? text, string? source, bool favoritesOnly,
            CancellationToken ct = default, string? collection = null, bool refresh = false) =>
            SendAsync<List<GameTitleDto>>(HttpMethod.Get,
                "/api/v1/gaming/titles?q=" + Uri.EscapeDataString(text ?? "") + "&source=" + Uri.EscapeDataString(source ?? "")
                + (favoritesOnly ? "&favorite=true" : "")
                + (string.IsNullOrWhiteSpace(collection) ? "" : "&collection=" + Uri.EscapeDataString(collection))
                + (refresh ? "&refresh=true" : ""), null, ct);

        public Task<GamingCallResult<object>> SetTitleFavoriteAsync(string key, bool favorite, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put,
                "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/favorite?favorite=" + (favorite ? "true" : "false"), null, ct);

        public Task<GamingCallResult<object>> SetTitleCollectionsAsync(string key, List<string> collections, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/collections",
                new SetGameCollectionsRequest(collections), ct);

        public Task<GamingCallResult<object>> SetTitleTagsAsync(string key, List<string> tags, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/tags", new SetGameTagsRequest(tags), ct);

        public Task<GamingCallResult<GameLibraryRestoreResult>> RestoreLibraryStatesAsync(string json, CancellationToken ct = default) =>
            SendAsync<GameLibraryRestoreResult>(HttpMethod.Post, "/api/v1/gaming/titles/restore-states", new RestoreGameLibraryRequest(json, true), ct);

        public Task<GamingCallResult<object>> SetTitleNotesAsync(string key, string notes, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/notes", new SetGameNotesRequest(notes), ct);

        public Task<GamingCallResult<object>> SetTitleDefaultInstallationAsync(string key, string? installationId, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/default-installation",
                new SetDefaultInstallationRequest(installationId), ct);

        public Task<GamingCallResult<GameLaunchProfileDto>> GetLaunchProfileAsync(string key, CancellationToken ct = default) =>
            SendAsync<GameLaunchProfileDto>(HttpMethod.Get, "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/launch-profile", null, ct);

        public Task<GamingCallResult<GameLaunchProfileDto>> SaveLaunchProfileAsync(string key, GameLaunchProfileDto profile, CancellationToken ct = default) =>
            SendAsync<GameLaunchProfileDto>(HttpMethod.Put, "/api/v1/gaming/titles/" + Uri.EscapeDataString(key) + "/launch-profile", profile, ct);

        public Task<GamingCallResult<EmulatorListDto>> GetEmulatorsAsync(CancellationToken ct = default) =>
            // Detection walks the disk (up to 4,000 entries): on a busy or slow disk that exceeds the ten-second control-plane budget.
            SendAsync<EmulatorListDto>(HttpMethod.Get, "/api/v1/gaming/emulators", null, ct, InspectionHttpClient);

        public Task<GamingCallResult<EmulatorScanDto>> ScanEmulatorGamesAsync(string emulatorId, string folder, CancellationToken ct = default) =>
            SendAsync<EmulatorScanDto>(HttpMethod.Post, "/api/v1/gaming/emulators/scan", new EmulatorScanRequestDto(emulatorId, folder), ct, InspectionHttpClient);

        private static string AlternateEmulatorRoute(string id) =>
            "/api/v1/gaming/emulators/library/" + Uri.EscapeDataString(id) + "/alternate";

        public Task<GamingCallResult<EmulatorAlternateSelectionDto>> GetAlternateEmulatorAsync(string id, CancellationToken ct = default) =>
            SendAsync<EmulatorAlternateSelectionDto>(HttpMethod.Get, AlternateEmulatorRoute(id), null, ct);

        public Task<GamingCallResult<object>> SaveAlternateEmulatorAsync(string id, EmulatorAlternateChoiceDto choice, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, AlternateEmulatorRoute(id), choice, ct);

        public Task<GamingCallResult<object>> ClearAlternateEmulatorAsync(string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Delete, AlternateEmulatorRoute(id), null, ct);

        public Task<GamingCallResult<ManualGameLaunchResult>> LaunchAlternateEmulatorAsync(string id,
            EmulatorAlternateChoiceDto reviewed, string? displayId, CancellationToken ct = default) =>
            SendAsync<ManualGameLaunchResult>(HttpMethod.Post, AlternateEmulatorRoute(id) + "/launch",
                new EmulatorAlternateLaunchDto(reviewed.EmulatorId, reviewed.ExecutablePath, displayId), ct);

        private static string EmulatorSaveFolderRoute(string id) =>
            "/api/v1/gaming/emulators/library/" + Uri.EscapeDataString(id) + "/save-folder";

        public Task<GamingCallResult<EmulatorSaveFolderDto>> GetEmulatorSaveFolderAsync(string id, CancellationToken ct = default) =>
            SendAsync<EmulatorSaveFolderDto>(HttpMethod.Get, EmulatorSaveFolderRoute(id), null, ct);

        public Task<GamingCallResult<object>> SaveEmulatorSaveFolderAsync(string id, string folder, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Put, EmulatorSaveFolderRoute(id), new SetEmulatorSaveFolderDto(folder, Confirm: true), ct);

        public Task<GamingCallResult<object>> ClearEmulatorSaveFolderAsync(string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Delete, EmulatorSaveFolderRoute(id), null, ct);

        public Task<GamingCallResult<GameSaveBackupDto>> CreateEmulatorSaveFolderBackupAsync(
            string id, string reviewedFolder, CancellationToken ct = default) =>
            SendAsync<GameSaveBackupDto>(HttpMethod.Post, EmulatorSaveFolderRoute(id) + "/backup",
                new CreateEmulatorSaveFolderBackupDto(reviewedFolder, Confirm: true), ct, InspectionHttpClient);

        public Task<GamingCallResult<EmulatorSaveBackupPageDto>> ListEmulatorSaveFolderBackupsAsync(
            string id, string? after, CancellationToken ct = default) =>
            SendAsync<EmulatorSaveBackupPageDto>(HttpMethod.Get, EmulatorSaveFolderRoute(id) + "/backups" +
                (after is null ? "" : "?after=" + Uri.EscapeDataString(after)), null, ct, InspectionHttpClient);

        public Task<GamingCallResult<GameSaveRestorePlanDto>> PreviewEmulatorSaveFolderRestoreAsync(
            string id, string backupId, string reviewedFolder, string reviewedArchiveSha256, CancellationToken ct = default) =>
            SendAsync<GameSaveRestorePlanDto>(HttpMethod.Post, EmulatorSaveFolderRoute(id) + "/backups/" +
                Uri.EscapeDataString(backupId) + "/restore-plan",
                new PreviewEmulatorSaveRestoreDto(reviewedFolder, reviewedArchiveSha256), ct, InspectionHttpClient);

        public Task<GamingCallResult<EmulatorImportResultDto>> ImportEmulatorGamesAsync(EmulatorImportRequestDto request, CancellationToken ct = default) =>
            SendAsync<EmulatorImportResultDto>(HttpMethod.Post, "/api/v1/gaming/emulators/import", request, ct);

        public Task<GamingCallResult<List<DiscoveredGameDto>>> DiscoverSteamGamesAsync(CancellationToken ct = default) =>
            SendAsync<List<DiscoveredGameDto>>(HttpMethod.Get, "/api/v1/gaming/library/discover/steam", null, ct);

        public Task<GamingCallResult<List<DiscoveredGameDto>>> DiscoverEpicGamesAsync(CancellationToken ct = default) =>
            SendAsync<List<DiscoveredGameDto>>(HttpMethod.Get, "/api/v1/gaming/library/discover/epic", null, ct);

        public Task<GamingCallResult<ManualGameLaunchResult>> RequestEpicGameLaunchAsync(string appId, CancellationToken ct = default) =>
            SendAsync<ManualGameLaunchResult>(HttpMethod.Post,
                "/api/v1/gaming/library/discover/epic/" + Uri.EscapeDataString(appId) + "/launch", null, ct);

        public Task<GamingCallResult<ManualGameLaunchResult>> RequestSteamGameLaunchAsync(string appId, CancellationToken ct = default) =>
            SendAsync<ManualGameLaunchResult>(HttpMethod.Post,
                "/api/v1/gaming/library/discover/steam/" + Uri.EscapeDataString(appId) + "/launch", null, ct);

        public Task<GamingCallResult<ManualGameLaunchResult>> RequestExtraStoreGameLaunchAsync(string providerId, string gameId, CancellationToken ct = default) =>
            SendAsync<ManualGameLaunchResult>(HttpMethod.Post,
                "/api/v1/gaming/library/discover/store/" + Uri.EscapeDataString(providerId) + "/" + Uri.EscapeDataString(gameId) + "/launch", null, ct);

        public Task<GamingCallResult<List<DiscoveredGameDto>>> DiscoverGogGamesAsync(CancellationToken ct = default) =>
            SendAsync<List<DiscoveredGameDto>>(HttpMethod.Get, "/api/v1/gaming/library/discover/gog", null, ct);

        public Task<GamingCallResult<ManualGameLaunchResult>> RequestGogGameLaunchAsync(string gameId, CancellationToken ct = default) =>
            SendAsync<ManualGameLaunchResult>(HttpMethod.Post,
                "/api/v1/gaming/library/discover/gog/" + Uri.EscapeDataString(gameId) + "/launch", null, ct);

        public Task<GamingCallResult<List<ManualGameDto>>> ListManualGamesAsync(CancellationToken ct = default) =>
            SendAsync<List<ManualGameDto>>(HttpMethod.Get, "/api/v1/gaming/library", null, ct);

        public Task<GamingCallResult<ManualGameDto>> AddManualGameAsync(AddManualGameRequest request, CancellationToken ct = default) =>
            SendAsync<ManualGameDto>(HttpMethod.Post, "/api/v1/gaming/library", request, ct);

        public Task<GamingCallResult<ManualGameLaunchResult>> LaunchManualGameAsync(
            string id, CancellationToken ct = default, string? displayId = null) =>
            SendAsync<ManualGameLaunchResult>(HttpMethod.Post,
                "/api/v1/gaming/library/" + Uri.EscapeDataString(id) + "/launch" +
                (string.IsNullOrWhiteSpace(displayId) ? "" : "?displayId=" + Uri.EscapeDataString(displayId)),
                null, ct);

        internal async Task<ManualGamePadSessionStatus?> ObserveManualPadSessionAsync(
            ManualGamePadSessionIdentity session, CancellationToken ct)
        {
            ServerBootstrap? bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(ct)
                .ConfigureAwait(false);
            if (bootstrap is null) return null;
            string path = "/api/v1/gaming/library/" + Uri.EscapeDataString(session.GameId) + "/controller-session?epoch="
                + session.CoreEpoch.ToString("D") + "&version=" + session.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            using HttpResponseMessage response = await HttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new(session, ManualGamePadSessionStates.Unknown);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(4096, ct).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<ManualGamePadSessionStatus>(JsonOptions, ct).ConfigureAwait(false);
        }

        public Task<GamingCallResult<object>> RemoveManualGameAsync(string id, CancellationToken ct = default) =>
            SendAsync<object>(HttpMethod.Delete, "/api/v1/gaming/library/" + Uri.EscapeDataString(id), null, ct);

        internal Task<ManualGameHdrPreferenceDto?> ReadManualGameHdrPreferenceAsync(string id, CancellationToken ct) =>
            SendManualGameHdrPreferenceAsync(HttpMethod.Get, id, null, ct);

        internal Task<ManualGameHdrPreferenceDto?> SaveManualGameHdrPreferenceAsync(string id,
            SetManualGameHdrPreferenceRequest reviewed, CancellationToken ct) =>
            SendManualGameHdrPreferenceAsync(HttpMethod.Patch, id, reviewed, ct);

        private static async Task<ManualGameHdrPreferenceDto?> SendManualGameHdrPreferenceAsync(
            HttpMethod method, string id, SetManualGameHdrPreferenceRequest? reviewed, CancellationToken ct)
        {
            if (!ManualGameHdrPreferencePolicy.ValidManualGameKey(id)) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            CancellationToken readToken = deadline.Token;
            try
            {
                var bootstrap = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(readToken).ConfigureAwait(false);
                if (bootstrap is null) return null;
                using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') +
                    "/api/v1/gaming/library/" + Uri.EscapeDataString(id) + "/hdr-preference");
                request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
                if (reviewed is not null) request.Content = JsonContent.Create(reviewed, options: JsonOptions);
                using var response = await HttpClient.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, readToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                await response.Content.LoadIntoBufferAsync(4096, readToken).ConfigureAwait(false);
                return await response.Content.ReadFromJsonAsync<ManualGameHdrPreferenceDto>(
                    JsonOptions, readToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; } // No host path or raw failure body is shown in the card.
        }

        private static async Task<GamingCallResult<T>> SendAsync<T>(
            HttpMethod method, string path, object? body, CancellationToken ct, HttpClient? client = null)
        {
            try
            {
                ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
                using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') + path);
                request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
                if (body != null)
                {
                    request.Content = JsonContent.Create(body, options: JsonOptions);
                }

                using HttpResponseMessage response = await (client ?? HttpClient).SendAsync(request, ct).ConfigureAwait(false);
                return await GamingResponseReader.ReadAsync<T>(response, JsonOptions, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return GamingCallResult<T>.Fail(ex.Message);
            }
        }
    }
}
