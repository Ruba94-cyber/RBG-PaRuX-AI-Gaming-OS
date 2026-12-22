using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ArtifactWorkspace;
using PaRuX.Server.Automation;
using PaRuX.Server.Autopilot;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.AutoLab;
using PaRuX.Server.EvalLab;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using PaRuX.Server.CapabilityProfiler;

namespace PaRuX.Server;

/// <summary>
/// Builds and restores the single "Backup &amp; Restore" .zip archive covering everything PaRuX
/// considers the user's own data: conversation history, Memory entries, RAG folder configuration
/// (not the indexed folder contents - those are the user's own files elsewhere on disk, and
/// re-indexing after restore is fine), the desktop client's app settings, and every vNext-era
/// agent/task database - the Multi-Agent Orchestrator's task graph (orchestrator.db), the Local
/// Context Graph (context-graph.db), Artifact Workspace metadata/version history (artifacts.db),
/// configured Automations (automations.db), Autopilot run history (autopilot.db), the Eval/
/// Regression Lab (eval.db), and the Adapter Manager registry (adapters.db). Every one of those
/// stores follows the exact same SQLite
/// BackupDatabaseTo/ReplaceDatabaseFile convention as MemoryStore/ConversationStore, so wiring them
/// in required no new persistence mechanism, just using the one that already existed - before this,
/// a restore silently orphaned all agent/task/artifact state even though it correctly brought back
/// chat/memory. Deliberately still excludes downloaded AI models, the ComfyUI/llama.cpp runtime,
/// RAG-indexed file contents, and the actual binary payload an Artifact version's ContentRef points
/// at: large, external, and either re-downloadable or already sitting untouched on the user's own
/// disk.
///
/// Ownership split this had to account for (see ConversationStore.cs and
/// PaRuX.App/Services/HistoryStore.cs for the full story): conversation history actually has TWO
/// stores. PaRuX.App's own HistoryStore (%LOCALAPPDATA%\PaRuX\parux.db) is the reliable,
/// always-available, authoritative copy the desktop app itself reads; PaRuX.Server's
/// ConversationStore (conversations.db, this process's own %LOCALAPPDATA%\PaRuX\server) is a
/// best-effort synced replica that exists purely so a paired Android device can see the same
/// history, and can lag behind if the server wasn't running when a save happened. A correct backup
/// has to use the authoritative client copy, not the possibly-stale server copy - so this service
/// reads/writes parux.db directly by its well-known path (server and client run as the same OS
/// user on the same machine) rather than treating conversation history as purely server-owned. On
/// restore, the same bytes are written into BOTH stores (they share an identical schema) so the
/// desktop app and its synced Android replica agree again immediately, without waiting for every
/// conversation to be individually re-pushed.
///
/// Memory and RAG source configuration have no such split - MemoryStore and RagStore are the only
/// copies, so those come from the server-owned singletons directly.
/// </summary>
public sealed class BackupService
{
    /// <summary>
    /// Bumped only when the archive's on-disk shape changes in a way an older PaRuX version
    /// could not read (a renamed/removed entry, an incompatible DB schema baked into the file).
    /// ImportAsync refuses any manifest whose FormatVersion isn't between 1 and this value.
    /// </summary>
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConversationStore _conversations;
    private readonly MemoryStore _memory;
    private readonly RagStore _rag;
    private readonly TaskStore _tasks;
    private readonly ContextGraphStore _contextGraph;
    private readonly ArtifactStore _artifacts;
    private readonly AutomationStore _automations;
    private readonly AutopilotStore _autopilotRuns;
    private readonly EvalStore _evalLab;
    private readonly AdapterStore _adapters;
    private readonly AutoLabStore _autoLab;
    private readonly WorkflowStore _workflows;
    private readonly CapabilityProfilerStore _capabilityProfiles;
    private readonly ModelBenchmarkStore _modelBenchmarks;
    private readonly PersonaService _personas;
    private readonly McpClientRegistry _mcpClients;
    private readonly InternetSettingsService _internetSettings;
    private readonly RemoteAccessService _remoteAccess;
    private readonly SkillRegistryService _skills;
    private readonly CustomWorkflowService _customWorkflows;
    private readonly AiProfileService _aiProfile;
    private readonly string _clientRoot;
    private readonly string _modelsDirectory;

    /// <summary>Serializes restores (and therefore their snapshots and rollbacks): two concurrent restores would interleave
    /// store replacement and corrupt each other's rollback archives.</summary>
    private readonly SemaphoreSlim _restoreGate = new(1, 1);

    public BackupService(
        ConversationStore conversations, MemoryStore memory, RagStore rag,
        TaskStore tasks, ContextGraphStore contextGraph, ArtifactStore artifacts,
        AutomationStore automations, AutopilotStore autopilotRuns, EvalStore evalLab, AdapterStore adapters,
        AutoLabStore autoLab, WorkflowStore workflows, CapabilityProfilerStore capabilityProfiles,
        ModelBenchmarkStore modelBenchmarks, PersonaService personas, McpClientRegistry mcpClients,
        InternetSettingsService internetSettings, RemoteAccessService remoteAccess,
        SkillRegistryService skills, CustomWorkflowService customWorkflows, AiProfileService aiProfile)
        : this(conversations, memory, rag, tasks, contextGraph, artifacts, automations, autopilotRuns, evalLab, adapters,
              autoLab, workflows, capabilityProfiles, modelBenchmarks, personas, mcpClients, internetSettings,
              remoteAccess, skills, customWorkflows, aiProfile, DefaultClientRoot, ModelDownloadService.ModelsDirectory) { }

    /// <summary>
    /// Test-only entry point (see BackupServiceTests) so restore tests can point the client-owned
    /// portion (parux.db, settings.json) and the managed-model alias sidecar at isolated temp
    /// directories instead of the real %LOCALAPPDATA%\PaRuX / ModelsDirectory - restore is
    /// destructive, so a test must never be able to touch the user's live history, settings, or
    /// managed model library. Production code always goes through the shorter constructor above
    /// (the DI singleton registered in Program.cs).
    /// </summary>
    public BackupService(
        ConversationStore conversations, MemoryStore memory, RagStore rag,
        TaskStore tasks, ContextGraphStore contextGraph, ArtifactStore artifacts,
        AutomationStore automations, AutopilotStore autopilotRuns, EvalStore evalLab, AdapterStore adapters,
        AutoLabStore autoLab, WorkflowStore workflows, CapabilityProfilerStore capabilityProfiles,
        ModelBenchmarkStore modelBenchmarks, PersonaService personas, McpClientRegistry mcpClients,
        InternetSettingsService internetSettings, RemoteAccessService remoteAccess,
        SkillRegistryService skills, CustomWorkflowService customWorkflows, AiProfileService aiProfile,
        string clientRoot, string modelsDirectory)
    {
        _conversations = conversations;
        _memory = memory;
        _rag = rag;
        _tasks = tasks;
        _contextGraph = contextGraph;
        _artifacts = artifacts;
        _automations = automations;
        _autopilotRuns = autopilotRuns;
        _evalLab = evalLab;
        _adapters = adapters;
        _autoLab = autoLab;
        _workflows = workflows;
        _capabilityProfiles = capabilityProfiles;
        _modelBenchmarks = modelBenchmarks;
        _personas = personas;
        _mcpClients = mcpClients;
        _internetSettings = internetSettings;
        _remoteAccess = remoteAccess;
        _skills = skills;
        _customWorkflows = customWorkflows;
        _aiProfile = aiProfile;
        _clientRoot = clientRoot;
        _modelsDirectory = modelsDirectory;
    }

    /// <summary>%LOCALAPPDATA%\PaRuX - mirrors PaRuX.App/Services/AppPaths.PaRuXRoot. PaRuX.Server
    /// can't reference PaRuX.App directly (wrong dependency direction), so this is a deliberate,
    /// documented duplication of that one path convention rather than a new cross-project dependency.</summary>
    private static string DefaultClientRoot => PaRuX.Contracts.PaRuXDataRoot.Path;

    /// <summary>The client's history database. PaRuX.App renames the pre-rename file onto the new
    /// name on first use, so both spellings can legitimately be the live file depending on whether
    /// the App has started since the rename; back up whichever one is actually there.</summary>
    private string ClientHistoryDbPath
    {
        get
        {
            return Path.Combine(_clientRoot, "parux.db");
        }
    }
    private string ClientSettingsPath => Path.Combine(_clientRoot, "settings.json");

    public async Task<byte[]> ExportAsync(CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await WriteArchiveAsync(buffer, ct).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>
    /// Exports every store. With <paramref name="unsnapshottable"/> == null any failing store aborts the export
    /// (the user-facing backup must never silently omit data). With a list, a store that cannot be exported
    /// (missing/corrupt) is recorded by name and omitted from the archive and manifest instead; this is used only
    /// for the pre-restore safety snapshot, which must work even when the live data is what is being repaired.
    /// </summary>
    internal async Task WriteArchiveAsync(Stream destination, CancellationToken ct,
        List<string>? unsnapshottable = null, ExecutionProfileStatus? profiles = null)
    {
        if (profiles is not null) ExecutionProfileStore.ValidateBackupForImport(profiles);

        bool TrySnapshot(string label, Action snapshot)
        {
            if (unsnapshottable == null) { snapshot(); return true; }
            try { snapshot(); return true; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { unsnapshottable.Add(label); return false; }
        }

        string workDir = Path.Combine(CorporateTempFiles.Root, "parux-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            var manifest = new BackupManifest
            {
                FormatVersion = CurrentFormatVersion,
                CreatedUtc = DateTime.UtcNow,
                AppVersion = typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "unknown",
                MachineName = Environment.MachineName
            };

            ct.ThrowIfCancellationRequested();
            string conversationsTemp = Path.Combine(workDir, "conversations.db");
            bool conversationsOk = TrySnapshot("conversation history (conversations.db)", () =>
            {
                if (File.Exists(ClientHistoryDbPath))
                    BackupSqliteFileTo(ClientHistoryDbPath, conversationsTemp);
                else
                    _conversations.BackupDatabaseTo(conversationsTemp);
                manifest.Contents.ConversationCount = PrepareConversationArchive(conversationsTemp,
                    privateRollbackSnapshot: unsnapshottable is not null, ct);
                manifest.Contents.ConversationsIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string memoryTemp = Path.Combine(workDir, "memory.db");
            bool memoryOk = TrySnapshot("Memory (memory.db)", () =>
            {
                _memory.BackupDatabaseTo(memoryTemp);
                manifest.Contents.MemoryCount = _memory.List().Count;
                manifest.Contents.MemoryIncluded = true;
            });

            List<RagSourceDto>? ragSources = null;
            TrySnapshot("RAG folder configuration", () =>
            {
                List<RagSourceDto> listed = _rag.ListSources();
                manifest.Contents.RagSourceCount = listed.Count;
                manifest.Contents.RagSourcesIncluded = true;
                ragSources = listed;
            });

            bool hasSettings = File.Exists(ClientSettingsPath);
            manifest.Contents.SettingsIncluded = hasSettings;

            ct.ThrowIfCancellationRequested();
            string tasksTemp = Path.Combine(workDir, "orchestrator.db");
            bool tasksOk = TrySnapshot("orchestrator.db", () =>
            {
                _tasks.BackupDatabaseTo(tasksTemp);
                manifest.Contents.TaskCount = CountRows(tasksTemp, "agent_tasks");
                manifest.Contents.TasksIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string contextGraphTemp = Path.Combine(workDir, "context-graph.db");
            bool contextGraphOk = TrySnapshot("context-graph.db", () =>
            {
                _contextGraph.BackupDatabaseTo(contextGraphTemp);
                manifest.Contents.ContextGraphEntityCount = CountRows(contextGraphTemp, "context_entities");
                manifest.Contents.ContextGraphIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string artifactsTemp = Path.Combine(workDir, "artifacts.db");
            bool artifactsOk = TrySnapshot("artifacts.db", () =>
            {
                _artifacts.BackupDatabaseTo(artifactsTemp);
                manifest.Contents.ArtifactCount = CountRows(artifactsTemp, "artifacts");
                manifest.Contents.ArtifactsIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string automationsTemp = Path.Combine(workDir, "automations.db");
            bool automationsOk = TrySnapshot("automations.db", () =>
            {
                _automations.BackupDatabaseTo(automationsTemp);
                manifest.Contents.AutomationCount = CountRows(automationsTemp, "automations");
                manifest.Contents.AutomationsIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string autopilotTemp = Path.Combine(workDir, "autopilot.db");
            bool autopilotOk = TrySnapshot("autopilot.db", () =>
            {
                _autopilotRuns.BackupDatabaseTo(autopilotTemp);
                manifest.Contents.AutopilotRunCount = CountRows(autopilotTemp, "autopilot_runs");
                manifest.Contents.AutopilotRunsIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string evalTemp = Path.Combine(workDir, "eval.db");
            bool evalOk = TrySnapshot("eval.db", () =>
            {
                _evalLab.BackupDatabaseTo(evalTemp);
                manifest.Contents.EvalDatasetCount = CountRows(evalTemp, "eval_datasets");
                manifest.Contents.EvalIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string adaptersTemp = Path.Combine(workDir, "adapters.db");
            bool adaptersOk = TrySnapshot("adapters.db", () =>
            {
                _adapters.BackupDatabaseTo(adaptersTemp);
                manifest.Contents.AdapterCount = CountRows(adaptersTemp, "adapters");
                manifest.Contents.AdaptersIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string autoLabTemp = Path.Combine(workDir, "autolab.db");
            bool autoLabOk = TrySnapshot("autolab.db", () =>
            {
                _autoLab.BackupDatabaseTo(autoLabTemp);
                manifest.Contents.ExperimentCount = CountRows(autoLabTemp, "autolab_experiments");
                manifest.Contents.AutoLabIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string workflowsTemp = Path.Combine(workDir, "workflows.db");
            bool workflowsOk = TrySnapshot("workflows.db", () =>
            {
                _workflows.BackupDatabaseTo(workflowsTemp);
                manifest.Contents.WorkflowCount = CountRows(workflowsTemp, "workflows");
                manifest.Contents.WorkflowsIncluded = true;
            });

            ct.ThrowIfCancellationRequested();
            string capabilityProfilesTemp = Path.Combine(workDir, "capability-profiles.db");
            bool capabilityProfilesOk = TrySnapshot("capability-profiles.db", () =>
            {
                _capabilityProfiles.BackupDatabaseTo(capabilityProfilesTemp);
                manifest.Contents.CapabilityProfileRunCount = CountRows(capabilityProfilesTemp, "profile_runs");
                manifest.Contents.CapabilityProfilesIncluded = true;
            });

            Dictionary<string, string> localAiRoleConfig = LocalAiPaths.ExportBackupConfig(_clientRoot);
            manifest.Contents.LocalAiRoleConfigIncluded = localAiRoleConfig.Count > 0;

            ct.ThrowIfCancellationRequested();
            string modelBenchmarksTemp = Path.Combine(workDir, "model-benchmarks.db");
            bool modelBenchmarksOk = TrySnapshot("model-benchmarks.db", () =>
            {
                _modelBenchmarks.BackupDatabaseTo(modelBenchmarksTemp);
                manifest.Contents.ModelBenchmarkRunCount = CountRows(modelBenchmarksTemp, "benchmark_runs");
                manifest.Contents.ModelBenchmarksIncluded = true;
            });

            PersonaService.PersonaStoreDocument? personas = _personas.ExportForBackup();
            manifest.Contents.PersonasIncluded = personas != null;
            manifest.Contents.CustomPersonaCount = personas?.Custom?.Count ?? 0;

            List<McpServerConfig>? mcpClients = _mcpClients.ExportForBackup();
            manifest.Contents.McpClientsIncluded = mcpClients != null;
            manifest.Contents.McpClientCount = mcpClients?.Count ?? 0;

            bool? internetSetting = _internetSettings.ExportForBackup();
            manifest.Contents.InternetSettingIncluded = internetSetting.HasValue;

            Dictionary<string, string>? modelAliases = ModelDownloadService.ExportAliasesForBackup(_modelsDirectory);
            manifest.Contents.ModelAliasesIncluded = modelAliases != null;
            manifest.Contents.ModelAliasCount = modelAliases?.Count ?? 0;

            Dictionary<string, string>? modelRepoIds = ModelDownloadService.ExportRepoIdsForBackup(_modelsDirectory);
            manifest.Contents.ModelRepoIdsIncluded = modelRepoIds != null;
            manifest.Contents.ModelRepoIdCount = modelRepoIds?.Count ?? 0;

            ModelProvenanceManifestDocument? modelProvenance = ModelDownloadService.ExportModelProvenanceForBackup(_modelsDirectory);
            manifest.Contents.ModelProvenanceIncluded = modelProvenance != null;
            manifest.Contents.ModelProvenanceEntryCount = modelProvenance?.Entries.Count ?? 0;

            List<RemoteAccessService.PairedDevice>? pairedDevices = _remoteAccess.ExportDevicesForBackup();
            manifest.Contents.PairedDevicesIncluded = pairedDevices != null;
            manifest.Contents.PairedDeviceCount = pairedDevices?.Count ?? 0;

            ct.ThrowIfCancellationRequested();
            string skillsTemp = Path.Combine(workDir, "skills.db");
            bool skillsOk = TrySnapshot("skills.db", () =>
            {
                _skills.BackupDatabaseTo(skillsTemp);
                manifest.Contents.UserSkillCount = CountRows(skillsTemp, "user_skills");
                manifest.Contents.SkillsIncluded = true;
            });

            CustomWorkflowService.CustomWorkflowBackupBundle? customWorkflows = _customWorkflows.ExportForBackup();
            manifest.Contents.CustomWorkflowsIncluded = customWorkflows != null;
            manifest.Contents.CustomWorkflowCount = customWorkflows?.Index.Count ?? 0;

            bool? autoFallbackSetting = _aiProfile.ExportAutoFallbackForBackup();
            manifest.Contents.AutoFallbackSettingIncluded = autoFallbackSetting.HasValue;

            RemoteAccessService.RemoteAccessSettingsBackup? remoteAccessSettings = _remoteAccess.ExportSettingsForBackup();
            manifest.Contents.RemoteAccessSettingsIncluded = remoteAccessSettings != null;

            if (profiles is not null)
            {
                manifest.Contents.ExecutionProfilesIncluded = true;
                manifest.Contents.VisualContextIncluded = false;
                manifest.Contents.VisualContextBackupPolicy = ExecutionProfileBackupService.VisualContextBackupPolicy;
            }

            ct.ThrowIfCancellationRequested();
            using (var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteJsonEntryAsync(archive, "manifest.json", manifest, ct).ConfigureAwait(false);
                if (profiles is not null)
                    await WriteJsonEntryAsync(archive, ExecutionProfileBackupService.EntryName, profiles, ct).ConfigureAwait(false);
                if (conversationsOk) await WriteFileEntryAsync(archive, "conversations.db", conversationsTemp, ct).ConfigureAwait(false);
                if (memoryOk) await WriteFileEntryAsync(archive, "memory.db", memoryTemp, ct).ConfigureAwait(false);
                if (ragSources != null) await WriteJsonEntryAsync(archive, "rag-sources.json", ragSources, ct).ConfigureAwait(false);
                if (hasSettings) await WriteFileEntryAsync(archive, "settings.json", ClientSettingsPath, ct).ConfigureAwait(false);
                if (tasksOk) await WriteFileEntryAsync(archive, "orchestrator.db", tasksTemp, ct).ConfigureAwait(false);
                if (contextGraphOk) await WriteFileEntryAsync(archive, "context-graph.db", contextGraphTemp, ct).ConfigureAwait(false);
                if (artifactsOk) await WriteFileEntryAsync(archive, "artifacts.db", artifactsTemp, ct).ConfigureAwait(false);
                if (automationsOk) await WriteFileEntryAsync(archive, "automations.db", automationsTemp, ct).ConfigureAwait(false);
                if (autopilotOk) await WriteFileEntryAsync(archive, "autopilot.db", autopilotTemp, ct).ConfigureAwait(false);
                if (evalOk) await WriteFileEntryAsync(archive, "eval.db", evalTemp, ct).ConfigureAwait(false);
                if (adaptersOk) await WriteFileEntryAsync(archive, "adapters.db", adaptersTemp, ct).ConfigureAwait(false);
                if (autoLabOk) await WriteFileEntryAsync(archive, "autolab.db", autoLabTemp, ct).ConfigureAwait(false);
                if (workflowsOk) await WriteFileEntryAsync(archive, "workflows.db", workflowsTemp, ct).ConfigureAwait(false);
                if (capabilityProfilesOk) await WriteFileEntryAsync(archive, "capability-profiles.db", capabilityProfilesTemp, ct).ConfigureAwait(false);
                if (manifest.Contents.LocalAiRoleConfigIncluded)
                    await WriteJsonEntryAsync(archive, "local-ai-role-config.json", localAiRoleConfig, ct).ConfigureAwait(false);
                if (modelBenchmarksOk) await WriteFileEntryAsync(archive, "model-benchmarks.db", modelBenchmarksTemp, ct).ConfigureAwait(false);
                if (personas != null) await WriteJsonEntryAsync(archive, "personas.json", personas, ct).ConfigureAwait(false);
                if (mcpClients != null) await WriteJsonEntryAsync(archive, "mcp-clients.json", mcpClients, ct).ConfigureAwait(false);
                if (internetSetting.HasValue) await WriteJsonEntryAsync(archive, "internet.json", internetSetting.Value, ct).ConfigureAwait(false);
                if (modelAliases != null) await WriteJsonEntryAsync(archive, "model-aliases.json", modelAliases, ct).ConfigureAwait(false);
                if (modelRepoIds != null) await WriteJsonEntryAsync(archive, "model-repo-ids.json", modelRepoIds, ct).ConfigureAwait(false);
                if (modelProvenance != null) await WriteJsonEntryAsync(archive, "model-provenance.json", modelProvenance, ct).ConfigureAwait(false);
                if (pairedDevices != null) await WriteJsonEntryAsync(archive, "paired-devices.json", pairedDevices, ct).ConfigureAwait(false);
                if (skillsOk) await WriteFileEntryAsync(archive, "skills.db", skillsTemp, ct).ConfigureAwait(false);
                if (customWorkflows != null) await WriteJsonEntryAsync(archive, "custom-workflows.json", customWorkflows, ct).ConfigureAwait(false);
                if (autoFallbackSetting.HasValue) await WriteJsonEntryAsync(archive, "auto-fallback.json", autoFallbackSetting.Value, ct).ConfigureAwait(false);
                if (remoteAccessSettings != null) await WriteJsonEntryAsync(archive, "remote-access-settings.json", remoteAccessSettings, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    /// <summary>Pre-restore snapshots kept under <c>&lt;client root&gt;\backups</c> (newest first).</summary>
    internal const int PreRestoreSnapshotsToKeep = 3;

    /// <summary>Directory for automatic pre-restore snapshots. It lives beside the client data, not under
    /// the model/dataset/runtime directories that AiStorageBudget measures, so it never counts against the AI
    /// storage quota.</summary>
    private string PreRestoreDirectory => Path.Combine(_clientRoot, "backups");

    /// <summary>
    /// Validate-then-swap restore with automatic rollback. After validation and the lock preflight the
    /// CURRENT state is exported to a pre-restore archive (abort with nothing changed if that fails). If any
    /// replace step then fails, the stores are restored from that archive (a rollback is never itself rolled back)
    /// and the error reports the rollback outcome and the archive path.
    /// </summary>
    public Task<BackupImportResult> ImportAsync(
        Stream zipContent, CancellationToken ct, bool allowIncompleteRollbackSnapshot = false) =>
        ImportWithExecutionProfilesAsync(zipContent, null, ct, allowIncompleteRollbackSnapshot);

    internal async Task<BackupImportResult> ImportWithExecutionProfilesAsync(
        Stream zipContent, ExecutionProfileStore.BackupRestore? profiles, CancellationToken ct,
        bool allowIncompleteRollbackSnapshot, ReviewedBackupRestoreRisk? reviewedRisk = null)
    {
        if (reviewedRisk is not null && allowIncompleteRollbackSnapshot)
            throw new InvalidDataException("Conflicting restore admission modes.");
        await _restoreGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ImportGatedAsync(zipContent, profiles, ct, allowIncompleteRollbackSnapshot, reviewedRisk).ConfigureAwait(false);
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    // Hold exactly the same admission boundary as ImportAsync, including its safety
    // snapshot and possible rollback. Not a public route or a cross-Core lock.
    internal ContextGraphStore.FreshRepoPublication? TryPublishFreshRepoProjection(
        RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct)
        => RepoPublicationAdmission.Run(this, ct,
            lease => _contextGraph.TryInsertFreshRepoProjection(lease, prepared, ct));

    internal ContextGraphStore.FreshRepoPublication? TryPublishReservedFreshGraph(
        SemanticIndexV2Service.FreshGraphAdmission intent, CancellationToken ct) =>
        RepoPublicationAdmission.Run(this, ct,
            lease => _contextGraph.TryInsertReservedFreshRepoProjection(lease, intent, ct));

    internal bool TryFinalizeReservedFreshManifest(SemanticIndexV2Service.FreshFinalizationAdmission intent,
        CancellationToken ct) => RepoPublicationAdmission.Run(this, ct,
            lease => _contextGraph.TryFinalizeReservedFreshManifest(lease, intent, ct)) != null;

    internal bool VerifyFreshRepoProjection(RepoIndexStageEvidence.PreparedRepoProjection prepared,
        string expectedPublicationId, CancellationToken ct) =>
        RepoPublicationAdmission.Run(this, ct,
            lease => _contextGraph.VerifyFreshRepoProjection(lease, prepared, expectedPublicationId, ct)) is not null;

    internal sealed class RepoPublicationAdmission
    {
        private readonly ContextGraphStore _store;
        private bool _active = true;

        private RepoPublicationAdmission(ContextGraphStore store) => _store = store;

        internal bool IsHeldFor(ContextGraphStore store) => _active && ReferenceEquals(_store, store);

        internal static ContextGraphStore.FreshRepoPublication? Run(BackupService owner,
            CancellationToken ct, Func<RepoPublicationAdmission, ContextGraphStore.FreshRepoPublication?> action)
        {
            ct.ThrowIfCancellationRequested();
            if (!owner._restoreGate.Wait(0, ct)) return null;
            var admission = new RepoPublicationAdmission(owner._contextGraph);
            try { return action(admission); }
            finally
            {
                admission._active = false;
                owner._restoreGate.Release();
            }
        }
    }

    private async Task<BackupImportResult> ImportGatedAsync(
        Stream zipContent, ExecutionProfileStore.BackupRestore? profiles, CancellationToken ct, bool allowIncompleteRollbackSnapshot,
        ReviewedBackupRestoreRisk? reviewedRisk)
    {
        LocalAiPaths.BackupConfigUndo? roleConfigUndo = null;
        var modelLabelUndo = new ModelDownloadService.BackupLabelUndo();
        string? snapshotPath = null;
        BackupRollbackSnapshot? snapshotEvidence = null;
        List<string> missing = new();
        try
        {
            BackupImportResult done = await ImportCoreAsync(
                zipContent, ct, takeSnapshot: true, allowIncompleteRollbackSnapshot,
                (path, unsnapshottable, evidence) =>
                {
                    snapshotPath = path;
                    snapshotEvidence = evidence;
                    missing = unsnapshottable.ToList();
                },
                undo => roleConfigUndo = undo, profiles, reviewedRisk, modelLabelUndo).ConfigureAwait(false);
            done.RollbackSnapshotPath = snapshotPath;
            done.UnsnapshottableStores = missing;
            return done;
        }
        catch (RestoreCommitException failure) when (snapshotPath != null)
        {
            string outcome;
            try
            {
                var rollbackFailures = new List<Exception>();
                try
                {
                    if (snapshotEvidence is null) throw new InvalidDataException("The original safety snapshot could not be verified.");
                    await using FileStream rollback = await snapshotEvidence.OpenVerifiedAsync(snapshotPath,
                        CorporateMode.IsActive, CancellationToken.None).ConfigureAwait(false);
                    await ImportCoreAsync(rollback, CancellationToken.None, takeSnapshot: false, false, null).ConfigureAwait(false);
                }
                catch (Exception ex) { rollbackFailures.Add(ex); }
                try { roleConfigUndo?.Restore(); }
                catch (Exception ex) { rollbackFailures.Add(ex); }
                try { modelLabelUndo.Restore(); }
                catch (Exception ex) { rollbackFailures.Add(ex); }
                if (rollbackFailures.Count > 0)
                    throw new IOException(string.Join(" ", rollbackFailures.Select(error => error.Message)),
                        new AggregateException(rollbackFailures));
                outcome = missing.Count == 0
                    ? "Rolled back automatically using the pre-restore snapshot."
                    : "Rolled back automatically from a PARTIAL snapshot. These stores could not be snapshotted and CANNOT be rolled back: "
                      + string.Join(", ", missing) + ".";
            }
            catch (Exception rollbackError)
            {
                outcome = "AUTOMATIC ROLLBACK ALSO FAILED (" + rollbackError.Message + "). Some parts may hold restored " +
                    "content; use only a known-good backup for manual recovery.";
            }
            throw new IOException(
                failure.Message + " " + outcome + " Pre-restore archive: " + snapshotPath, failure);
        }
    }

    /// <summary>Restore refused because some live stores cannot be exported for the rollback snapshot and the
    /// caller did not opt in. Nothing was changed.</summary>
    public sealed class IncompleteRollbackSnapshotException : IOException
    {
        public IReadOnlyList<string> UnsnapshottableStores { get; }

        public IncompleteRollbackSnapshotException(IReadOnlyList<string> stores)
            : base("The restore was not started and nothing was changed: these live stores cannot be exported for the " +
                   "automatic rollback snapshot (missing or corrupt): " + string.Join(", ", stores) +
                   ". Restoring anyway means they cannot be rolled back if a later step fails. Confirm explicitly " +
                   "(allowIncompleteRollbackSnapshot=true) to proceed.")
        {
            UnsnapshottableStores = stores;
        }
    }

    private sealed class RestoreCommitException : IOException
    {
        public RestoreCommitException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Creates the snapshot directory readable only by the current user and SYSTEM (inheritance off). Snapshots hold
    /// the user's full data, so a permissive inherited ACL would be a privacy regression. Fails closed: if the
    /// restriction cannot be applied, no snapshot is written and the restore does not start.
    /// </summary>
    private void EnsurePrivateSnapshotDirectory()
    {
        Directory.CreateDirectory(PreRestoreDirectory);
        if (!OperatingSystem.IsWindows()) return;
        var info = new DirectoryInfo(PreRestoreDirectory);
        var security = new System.Security.AccessControl.DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
        System.Security.Principal.SecurityIdentifier me = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new IOException("Cannot determine the current user to restrict the safety snapshot folder.");
        var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        foreach (System.Security.Principal.SecurityIdentifier sid in new[] { me, system })
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                sid, System.Security.AccessControl.FileSystemRights.FullControl, inherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <summary>Deletes every automatic pre-restore safety snapshot. Waits for any restore in progress (its rollback
    /// source must not vanish). Returns how many files were removed.</summary>
    public async Task<int> ClearPreRestoreSnapshotsAsync(CancellationToken ct)
    {
        await _restoreGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(PreRestoreDirectory)) return 0;
            int removed = 0;
            foreach (string file in Directory.GetFiles(PreRestoreDirectory, "pre-restore-*"))
            {
                File.Delete(file);
                removed++;
            }
            return removed;
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    internal sealed class ReviewedRestoreRiskChangedException() : IOException(
        "The selected backup or rollback snapshot risk changed; review it again.");

    internal static void RequireReviewedSnapshotRisk(ReviewedBackupRestoreRisk risk, IReadOnlyList<string> fresh)
    {
        if (!risk.MatchesSnapshot(fresh)) throw new ReviewedRestoreRiskChangedException();
    }

    internal static async Task RequireReviewedArchiveAsync(Stream staged, ReviewedBackupRestoreRisk risk, CancellationToken ct)
    {
        staged.Position = 0;
        string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(staged, ct).ConfigureAwait(false));
        if (!string.Equals(actual, risk.ArchiveSha256, StringComparison.Ordinal)) throw new ReviewedRestoreRiskChangedException();
        staged.Position = 0;
    }

    private async Task<(string Path, IReadOnlyList<string> Missing, BackupRollbackSnapshot Evidence)> CreatePreRestoreSnapshotAsync(
        CancellationToken ct, bool allowIncomplete, ReviewedBackupRestoreRisk? reviewedRisk = null)
    {
        var missing = new List<string>();
        string finalPath = Path.Combine(PreRestoreDirectory, "pre-restore-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "Z.zip");
        BackupRollbackSnapshot evidence;
        try
        {
            evidence = await PublishPreRestoreSnapshotAsync(finalPath, Guid.NewGuid(), async (stage, token) =>
            {
                // Keep the private rollback archive, including its private rows
                // and explicit missing-store policy, separate from public export.
                await WriteArchiveAsync(stage, token, missing).ConfigureAwait(false);
                if (reviewedRisk is not null) RequireReviewedSnapshotRisk(reviewedRisk, missing);
                else if (missing.Count > 0 && !allowIncomplete)
                    throw new IncompleteRollbackSnapshotException(missing.ToList());
            }, CorporateMode.IsActive, EnsurePrivateSnapshotDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException or IncompleteRollbackSnapshotException or ReviewedRestoreRiskChangedException) throw;
            throw new IOException(
                "Could not create the pre-restore safety snapshot, so the restore was not started and nothing was changed: " + ex.Message, ex);
        }

        try
        {
            // Newest by write time, and the snapshot just created is never a candidate (it is the rollback source).
            foreach (string old in Directory.GetFiles(PreRestoreDirectory, "pre-restore-*.zip")
                         .Where(f => !string.Equals(f, finalPath, StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                         .Skip(PreRestoreSnapshotsToKeep - 1))
                File.Delete(old);
        }
        catch { /* retention is best effort; the new snapshot is already safe */ }
        return (finalPath, missing, evidence);
    }

    private static readonly object SnapshotPublicationGate = new();

    internal static Task<BackupRollbackSnapshot> PublishPreRestoreSnapshotAsync(string finalPath, Guid nonce, ReadOnlyMemory<byte> snapshot,
        bool requireOrdinaryDirectory, Action preparePrivateDirectory, CancellationToken ct) =>
        PublishPreRestoreSnapshotAsync(finalPath, nonce,
            (stage, token) => stage.WriteAsync(snapshot, token).AsTask(),
            requireOrdinaryDirectory, preparePrivateDirectory, ct);

    internal static async Task<BackupRollbackSnapshot> PublishPreRestoreSnapshotAsync(string finalPath, Guid nonce,
        Func<Stream, CancellationToken, Task> writeSnapshot, bool requireOrdinaryDirectory,
        Action preparePrivateDirectory, CancellationToken ct)
    {
        string directory = Path.GetDirectoryName(finalPath)!;
        string temp = finalPath + "." + nonce.ToString("N") + ".tmp";
        bool created = false;
        DateTime? stagedUtc = null;

        // A metadata observation is not an OS identity lease. It prevents
        // following already observable redirects or deferred folders.
        DirectoryObservation Observe() => requireOrdinaryDirectory
            ? CorporatePackagePathObservation.InspectDirectoryChain(directory) : DirectoryObservation.Ordinary;
        void RequireOrdinary()
        {
            if (Observe() != DirectoryObservation.Ordinary)
                throw new IOException("The safety snapshot directory is not an ordinary local directory.");
        }

        ct.ThrowIfCancellationRequested();
        if (Observe() == DirectoryObservation.Unconfirmed)
            throw new IOException("The safety snapshot directory is not an ordinary local directory.");
        preparePrivateDirectory(); // Windows stage inherits the existing protected owner/SYSTEM ACL.
        RequireOrdinary();
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            long stagedLength;
            using var writtenHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = new FileStream(temp, options))
            {
                created = true;
                stagedUtc = OperatingSystem.IsWindows() ? File.GetCreationTimeUtc(temp) : null;
                using (var bounded = new BoundedBackupArchiveWriter(stream,
                    BackupTransferLimits.MaximumCompressedImportBytes, ct, writtenHash))
                    await writeSnapshot(bounded, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                stagedLength = stream.Length;
                if (stagedLength <= 0) throw new IOException("The safety snapshot stage is empty.");
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            RequireOrdinary();
            var staged = new FileInfo(temp);
            if ((staged.Attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0
                || staged.Length != stagedLength || (stagedUtc is { } time && staged.CreationTimeUtc != time))
                throw new IOException("The safety snapshot stage could not be verified.");
            lock (SnapshotPublicationGate)
            {
                ct.ThrowIfCancellationRequested();
                // Keep independent publishers in this Core from both passing
                // the final-name observation on filesystems without a no-replace
                // primitive. Keep the platform's no-overwrite request as well.
                if (File.Exists(finalPath)) throw new IOException("A safety snapshot already exists for this publication.");
                File.Move(temp, finalPath, overwrite: false);
                created = false;
            }
            return new BackupRollbackSnapshot(stagedLength, Convert.ToHexStringLower(writtenHash.GetHashAndReset()));
        }
        finally
        {
            if (created)
            {
                try
                {
                    if (Observe() == DirectoryObservation.Ordinary)
                    {
                        var staged = new FileInfo(temp);
                        if ((staged.Attributes & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) == 0
                            && (stagedUtc is null || staged.CreationTimeUtc == stagedUtc))
                            File.Delete(temp);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private async Task<BackupImportResult> ImportCoreAsync(
        Stream zipContent, CancellationToken ct, bool takeSnapshot, bool allowIncompleteRollbackSnapshot,
        Action<string, IReadOnlyList<string>, BackupRollbackSnapshot>? snapshotCreated,
        Action<LocalAiPaths.BackupConfigUndo>? registerRoleConfigUndo = null,
        ExecutionProfileStore.BackupRestore? profiles = null, ReviewedBackupRestoreRisk? reviewedRisk = null,
        ModelDownloadService.BackupLabelUndo? modelLabelUndo = null)
    {
        string workDir = Path.Combine(CorporateTempFiles.Root, "parux-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            ct.ThrowIfCancellationRequested();
            string zipTemp = Path.Combine(workDir, "upload.zip");
            using FileStream? reviewedStage = reviewedRisk is null || !takeSnapshot ? null
                : new FileStream(zipTemp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (takeSnapshot)
            {
                if (reviewedStage is null)
                {
                    using FileStream fileStream = File.Create(zipTemp);
                    await zipContent.CopyToAsync(fileStream, ct).ConfigureAwait(false);
                }
                else
                {
                    await zipContent.CopyToAsync(reviewedStage, ct).ConfigureAwait(false);
                    await reviewedStage.FlushAsync(ct).ConfigureAwait(false);
                    await RequireReviewedArchiveAsync(reviewedStage, reviewedRisk!, ct).ConfigureAwait(false);
                }
            }
            // Automatic rollback decodes the very handle verified by ImportGatedAsync.
            // Copying it and reopening a pathname here would discard that evidence.
            using ZipArchive archive = !takeSnapshot ? new ZipArchive(zipContent, ZipArchiveMode.Read, leaveOpen: true)
                : reviewedStage is null ? OpenArchiveOrThrow(zipTemp)
                : new ZipArchive(reviewedStage, ZipArchiveMode.Read, leaveOpen: true);

            // Also protect direct restore callers that do not arrive through the HTTP guard.
            foreach (ZipArchiveEntry entry in archive.Entries)
                CorporateHumanInstallationBootstrap.RequirePortableBackupMember(entry.FullName);

            BackupManifest manifest = await ReadManifestAsync(archive, ct).ConfigureAwait(false);
            ValidateFormatVersion(manifest);

            string? conversationsPath = null;
            string? memoryPath = null;
            List<RagSourceDto>? ragSources = null;
            string? settingsJson = null;
            string? tasksPath = null;
            string? contextGraphPath = null;
            string? artifactsPath = null;
            string? automationsPath = null;
            string? autopilotPath = null;
            string? evalPath = null;
            string? adaptersPath = null;
            string? autoLabPath = null;
            string? workflowsPath = null;
            string? capabilityProfilesPath = null;
            Dictionary<string, string>? localAiRoleConfig = null;
            string? modelBenchmarksPath = null;
            PersonaService.PersonaStoreDocument? personas = null;
            List<McpServerConfig>? mcpClients = null;
            bool? internetSetting = null;
            Dictionary<string, string>? modelAliases = null;
            Dictionary<string, string>? modelRepoIds = null;
            ModelProvenanceManifestDocument? modelProvenance = null;
            List<RemoteAccessService.PairedDevice>? pairedDevices = null;
            string? skillsPath = null;
            CustomWorkflowService.CustomWorkflowBackupBundle? customWorkflows = null;
            bool? autoFallbackSetting = null;
            RemoteAccessService.RemoteAccessSettingsBackup? remoteAccessSettings = null;

            if (manifest.Contents.ConversationsIncluded)
            {
                conversationsPath = Path.Combine(workDir, "conversations.db");
                await ExtractEntryOrThrowAsync(archive, "conversations.db", conversationsPath, ct).ConfigureAwait(false);
                if (takeSnapshot) // Untrusted portable import, not our automatic local rollback.
                    manifest.Contents.ConversationCount = ConversationBackupPrivacy.PreparePortableImport(conversationsPath, ct);
                ValidateSqliteFileOrThrow(conversationsPath, "conversations.db");
            }
            if (manifest.Contents.MemoryIncluded)
            {
                memoryPath = Path.Combine(workDir, "memory.db");
                await ExtractEntryOrThrowAsync(archive, "memory.db", memoryPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(memoryPath, "memory.db");
            }
            if (manifest.Contents.RagSourcesIncluded)
            {
                ZipArchiveEntry ragEntry = archive.GetEntry("rag-sources.json")
                    ?? throw new InvalidDataException("The backup manifest lists RAG sources but rag-sources.json is missing from the archive.");
                EnsureEntryWithinCap(ragEntry, MaximumJsonEntryBytes);
                await using Stream ragStream = ragEntry.Open();
                ragSources = await JsonSerializer.DeserializeAsync<List<RagSourceDto>>(ragStream, JsonOptions, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("rag-sources.json in this backup is corrupt.");
            }
            if (manifest.Contents.SettingsIncluded)
            {
                ZipArchiveEntry settingsEntry = archive.GetEntry("settings.json")
                    ?? throw new InvalidDataException("The backup manifest lists settings but settings.json is missing from the archive.");
                EnsureEntryWithinCap(settingsEntry, MaximumJsonEntryBytes);
                using var reader = new StreamReader(settingsEntry.Open());
                settingsJson = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                try
                {
                    using JsonDocument document = JsonDocument.Parse(settingsJson);
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("settings.json in this backup is not an object.");
                }
                catch (JsonException ex) { throw new InvalidDataException("settings.json in this backup is corrupt: " + ex.Message); }
            }
            if (manifest.Contents.TasksIncluded)
            {
                tasksPath = Path.Combine(workDir, "orchestrator.db");
                await ExtractEntryOrThrowAsync(archive, "orchestrator.db", tasksPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(tasksPath, "orchestrator.db");
            }
            if (manifest.Contents.ContextGraphIncluded)
            {
                contextGraphPath = Path.Combine(workDir, "context-graph.db");
                await ExtractEntryOrThrowAsync(archive, "context-graph.db", contextGraphPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(contextGraphPath, "context-graph.db");
            }
            if (manifest.Contents.ArtifactsIncluded)
            {
                artifactsPath = Path.Combine(workDir, "artifacts.db");
                await ExtractEntryOrThrowAsync(archive, "artifacts.db", artifactsPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(artifactsPath, "artifacts.db");
            }
            if (manifest.Contents.AutomationsIncluded)
            {
                automationsPath = Path.Combine(workDir, "automations.db");
                await ExtractEntryOrThrowAsync(archive, "automations.db", automationsPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(automationsPath, "automations.db");
            }
            if (manifest.Contents.AutopilotRunsIncluded)
            {
                autopilotPath = Path.Combine(workDir, "autopilot.db");
                await ExtractEntryOrThrowAsync(archive, "autopilot.db", autopilotPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(autopilotPath, "autopilot.db");
            }
            if (manifest.Contents.EvalIncluded)
            {
                evalPath = Path.Combine(workDir, "eval.db");
                await ExtractEntryOrThrowAsync(archive, "eval.db", evalPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(evalPath, "eval.db");
            }
            if (manifest.Contents.AdaptersIncluded)
            {
                adaptersPath = Path.Combine(workDir, "adapters.db");
                await ExtractEntryOrThrowAsync(archive, "adapters.db", adaptersPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(adaptersPath, "adapters.db");
            }
            if (manifest.Contents.AutoLabIncluded)
            {
                autoLabPath = Path.Combine(workDir, "autolab.db");
                await ExtractEntryOrThrowAsync(archive, "autolab.db", autoLabPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(autoLabPath, "autolab.db");
            }
            if (manifest.Contents.WorkflowsIncluded)
            {
                workflowsPath = Path.Combine(workDir, "workflows.db");
                await ExtractEntryOrThrowAsync(archive, "workflows.db", workflowsPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(workflowsPath, "workflows.db");
            }
            if (manifest.Contents.CapabilityProfilesIncluded)
            {
                capabilityProfilesPath = Path.Combine(workDir, "capability-profiles.db");
                await ExtractEntryOrThrowAsync(archive, "capability-profiles.db", capabilityProfilesPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(capabilityProfilesPath, "capability-profiles.db");
            }
            // The internal rollback restores only its own touched files from the in-memory
            // undo. Its local snapshot may contain the exact corrupt config we started with.
            if (takeSnapshot && manifest.Contents.LocalAiRoleConfigIncluded)
            {
                ZipArchiveEntry configEntry = archive.GetEntry("local-ai-role-config.json")
                    ?? throw new InvalidDataException("The backup manifest lists local AI role config but local-ai-role-config.json is missing from the archive.");
                EnsureEntryWithinCap(configEntry, MaximumJsonEntryBytes);
                await using Stream configStream = configEntry.Open();
                localAiRoleConfig = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(configStream, JsonOptions, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("local-ai-role-config.json in this backup is corrupt.");
                try { LocalAiPaths.ValidateBackupConfig(localAiRoleConfig); }
                catch (JsonException ex) { throw new InvalidDataException("local-ai-role-config.json in this backup is corrupt: " + ex.Message); }
            }
            if (manifest.Contents.ModelBenchmarksIncluded)
            {
                modelBenchmarksPath = Path.Combine(workDir, "model-benchmarks.db");
                await ExtractEntryOrThrowAsync(archive, "model-benchmarks.db", modelBenchmarksPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(modelBenchmarksPath, "model-benchmarks.db");
            }
            if (manifest.Contents.PersonasIncluded)
                personas = await ReadJsonEntryOrThrow<PersonaService.PersonaStoreDocument>(archive, "personas.json", ct).ConfigureAwait(false);
            if (manifest.Contents.McpClientsIncluded)
                mcpClients = await ReadJsonEntryOrThrow<List<McpServerConfig>>(archive, "mcp-clients.json", ct).ConfigureAwait(false);
            if (manifest.Contents.InternetSettingIncluded)
                internetSetting = await ReadJsonEntryOrThrow<bool>(archive, "internet.json", ct).ConfigureAwait(false);
            if (manifest.Contents.ModelAliasesIncluded)
                modelAliases = await ReadJsonEntryOrThrow<Dictionary<string, string>>(archive, "model-aliases.json", ct).ConfigureAwait(false);
            if (manifest.Contents.ModelRepoIdsIncluded)
                modelRepoIds = await ReadJsonEntryOrThrow<Dictionary<string, string>>(archive, "model-repo-ids.json", ct).ConfigureAwait(false);
            if (manifest.Contents.ModelProvenanceIncluded)
            {
                modelProvenance = await ReadJsonEntryOrThrow<ModelProvenanceManifestDocument>(archive, "model-provenance.json", ct).ConfigureAwait(false);
                ModelDownloadService.ValidateModelProvenanceBackup(modelProvenance);
            }
            if (manifest.Contents.PairedDevicesIncluded)
                pairedDevices = await ReadJsonEntryOrThrow<List<RemoteAccessService.PairedDevice>>(archive, "paired-devices.json", ct).ConfigureAwait(false);
            if (manifest.Contents.SkillsIncluded)
            {
                skillsPath = Path.Combine(workDir, "skills.db");
                await ExtractEntryOrThrowAsync(archive, "skills.db", skillsPath, ct).ConfigureAwait(false);
                ValidateSqliteFileOrThrow(skillsPath, "skills.db");
            }
            if (manifest.Contents.CustomWorkflowsIncluded)
                customWorkflows = await ReadJsonEntryOrThrow<CustomWorkflowService.CustomWorkflowBackupBundle>(archive, "custom-workflows.json", ct).ConfigureAwait(false);
            if (manifest.Contents.AutoFallbackSettingIncluded)
                autoFallbackSetting = await ReadJsonEntryOrThrow<bool>(archive, "auto-fallback.json", ct).ConfigureAwait(false);
            if (manifest.Contents.RemoteAccessSettingsIncluded)
                remoteAccessSettings = await ReadJsonEntryOrThrow<RemoteAccessService.RemoteAccessSettingsBackup>(archive, "remote-access-settings.json", ct).ConfigureAwait(false);

            // Preparation has only read and validated the archive. Check writability before
            // the first replacement and publish a safety snapshot of the unchanged live stores.
            ct.ThrowIfCancellationRequested();
            ProbeClientHistoryWritableOrThrow();
            if (takeSnapshot)
            {
                (string snapshot, IReadOnlyList<string> unsnapshottable, BackupRollbackSnapshot evidence) =
                    await CreatePreRestoreSnapshotAsync(ct, allowIncompleteRollbackSnapshot, reviewedRisk).ConfigureAwait(false);
                snapshotCreated?.Invoke(snapshot, unsnapshottable, evidence);
                PreRestoreSnapshotObserver?.Invoke(snapshot);
            }
            // Commit admission: the writable probe and snapshot can both take time. Honor a
            // cancellation received during them before replacing any store. Once admitted, all
            // steps (including any necessary rollback) must finish independently of the client.
            ct.ThrowIfCancellationRequested();
            CancellationToken commitCt = CancellationToken.None;
            var completedSteps = new List<string>();

            void RunStep(string label, Action step)
            {
                try
                {
                    step();
                    completedSteps.Add(label);
                    if (takeSnapshot) CommitStepObserver?.Invoke(label); // not during a rollback run
                }
                catch (Exception ex)
                {
                    throw new RestoreCommitException(
                        $"Restoring {label} failed: {ex.Message}" + DescribeCompletedSteps(completedSteps), ex);
                }
            }

            async Task RunStepAsync(string label, Func<Task> step)
            {
                try
                {
                    await step().ConfigureAwait(false);
                    completedSteps.Add(label);
                    if (takeSnapshot) CommitStepObserver?.Invoke(label);
                }
                catch (Exception ex)
                {
                    throw new RestoreCommitException(
                        $"Restoring {label} failed: {ex.Message}" + DescribeCompletedSteps(completedSteps), ex);
                }
            }

            if (conversationsPath != null)
            {
                RunStep("the server's conversation history", () => _conversations.ReplaceDatabaseFile(conversationsPath));
                RunStep("the desktop app's conversation history", () => ReplaceClientHistoryFile(conversationsPath));
            }
            if (memoryPath != null) RunStep("Memory", () => _memory.ReplaceDatabaseFile(memoryPath));
            if (ragSources != null) RunStep("RAG folder configuration", () => _rag.ReplaceSources(ragSources));
            if (settingsJson != null) RunStep("app settings", () => ReplaceClientSettingsFile(settingsJson));
            if (tasksPath != null) RunStep("the Multi-Agent task graph", () => _tasks.ReplaceDatabaseFile(tasksPath));
            if (contextGraphPath != null) RunStep("the Local Context Graph", () => _contextGraph.ReplaceDatabaseFile(contextGraphPath));
            if (artifactsPath != null) RunStep("the Artifact Workspace", () => _artifacts.ReplaceDatabaseFile(artifactsPath));
            if (automationsPath != null) RunStep("Automations", () => _automations.ReplaceDatabaseFile(automationsPath));
            if (autopilotPath != null) RunStep("Autopilot run history", () => _autopilotRuns.ReplaceDatabaseFile(autopilotPath));
            if (evalPath != null) RunStep("the Eval/Regression Lab", () => _evalLab.ReplaceDatabaseFile(evalPath));
            if (adaptersPath != null) RunStep("the Adapter Manager registry", () => _adapters.ReplaceDatabaseFile(adaptersPath));
            if (autoLabPath != null) RunStep("PaRuX AutoLab's experiments", () => _autoLab.ReplaceDatabaseFile(autoLabPath));
            if (workflowsPath != null) RunStep("Workflow Builder's templates", () => _workflows.ReplaceDatabaseFile(workflowsPath));
            if (capabilityProfilesPath != null) RunStep("the Capability Profiler's run history", () => _capabilityProfiles.ReplaceDatabaseFile(capabilityProfilesPath));
            if (localAiRoleConfig != null) RunStep("model role/candidate assignments",
                () => LocalAiPaths.ImportBackupConfig(localAiRoleConfig, _clientRoot, registerRoleConfigUndo));
            if (modelBenchmarksPath != null) RunStep("model benchmark history", () => _modelBenchmarks.ReplaceDatabaseFile(modelBenchmarksPath));
            if (personas != null) RunStep("Personas", () => _personas.ImportForBackup(personas));
            if (mcpClients != null) await RunStepAsync("configured MCP servers", () => _mcpClients.ImportForBackupAsync(mcpClients, commitCt)).ConfigureAwait(false);
            // SEC-F03: security-sensitive values are NOT applied from a backup. An archive is unsigned, so a tampered
            // one must not be able to add a paired device whose token it knows, open the LAN listener or turn the
            // Internet switch on. This machine keeps its current values; the result reports what was ignored.
            var ignoredSecuritySensitive = new List<string>();
            if (internetSetting.HasValue)
            {
                ignoredSecuritySensitive.Add(IgnoredInternetSwitch);
                manifest.Contents.InternetSettingIncluded = false;
            }
            // The archive cannot distinguish absent and empty maps, and a
            // replay would overwrite any later edit. Roll back only our writes
            // through the process-local exact observation captured at commit.
            if (takeSnapshot && modelAliases != null)
                RunStep("model alias labels", () => ModelDownloadService.ImportLabelsForBackup(
                    modelAliases, _modelsDirectory, isAlias: true, modelLabelUndo));
            if (takeSnapshot && modelRepoIds != null)
                RunStep("model repo-id labels", () => ModelDownloadService.ImportLabelsForBackup(
                    modelRepoIds, _modelsDirectory, isAlias: false, modelLabelUndo));
            int? importedModelProvenanceCount = null;
            if (modelProvenance != null)
                await RunStepAsync("model provenance evidence", async () =>
                    importedModelProvenanceCount = await ModelDownloadService.ImportModelProvenanceForBackupAsync(
                        modelProvenance, _modelsDirectory, commitCt).ConfigureAwait(false))
                    .ConfigureAwait(false);
            if (pairedDevices != null)
            {
                ignoredSecuritySensitive.Add(IgnoredPairedDevices);
                manifest.Contents.PairedDevicesIncluded = false;
                manifest.Contents.PairedDeviceCount = 0;
            }
            if (skillsPath != null) RunStep("user-created Skills", () => _skills.ReplaceDatabaseFile(skillsPath));
            if (customWorkflows != null) RunStep("custom ComfyUI workflows", () => _customWorkflows.ImportForBackup(customWorkflows));
            if (autoFallbackSetting.HasValue) RunStep("the auto-fallback setting", () => _aiProfile.ImportAutoFallbackForBackup(autoFallbackSetting.Value));
            if (remoteAccessSettings != null)
            {
                ignoredSecuritySensitive.Add(IgnoredRemoteAccessSettings);
                manifest.Contents.RemoteAccessSettingsIncluded = false;
            }

            // Rollback only: a settings file that did not exist before the failed restore must not survive it.
            if (!takeSnapshot && !manifest.Contents.SettingsIncluded)
                RunStep("removal of app settings created by the failed restore", () =>
                    ChatRoutingPreferenceStore.RemoveSettingsAndRetireReviewedIntent(_clientRoot));

            if (importedModelProvenanceCount is int importedCount)
            {
                manifest.Contents.ModelProvenanceIncluded = importedCount > 0;
                manifest.Contents.ModelProvenanceEntryCount = importedCount;
            }

            var result = new BackupImportResult
            {
                Success = true,
                Message = "Backup restored successfully."
                    + (ignoredSecuritySensitive.Count == 0 || !takeSnapshot ? string.Empty
                        : " Not restored (this PC keeps its current values): " + string.Join(", ", ignoredSecuritySensitive) + "."),
                Restored = manifest.Contents,
                IgnoredSecuritySensitive = takeSnapshot ? ignoredSecuritySensitive : new List<string>()
            };

            // This is the last commit step, while the restore lease and safety
            // snapshot still cover the other stores. The profile store publishes
            // by atomic replacement, so a failed publication leaves the prior
            // profile untouched. Do not replay the incoming sidecar on rollback.
            if (profiles is not null)
            {
                try { profiles.Commit(); }
                catch (Exception ex)
                {
                    throw new RestoreCommitException(
                        "Restoring execution profiles failed: " + ex.Message + DescribeCompletedSteps(completedSteps), ex);
                }
            }
            return result;
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    internal const string IgnoredInternetSwitch = "the Internet switch";
    internal const string IgnoredPairedDevices = "paired devices";
    internal const string IgnoredRemoteAccessSettings = "LAN / Remote Access settings";

    /// <summary>Test seam: invoked after each restore step completes (see BackupResilienceTests).</summary>
    internal Action<string>? CommitStepObserver { get; set; }

    // Test seam for cancellation at the last pre-commit checkpoint, after the safety archive is published.
    internal Action<string>? PreRestoreSnapshotObserver { get; set; }

    private static string DescribeCompletedSteps(IReadOnlyList<string> completed) =>
        completed.Count == 0
            ? " Nothing had been restored yet."
            : " Already restored before the failure: " + string.Join(", ", completed) +
              ". The remaining parts were not changed; restore the same backup again after fixing the cause.";

    /// <summary>
    /// Fails closed before any live store is replaced when the desktop client's history database is
    /// write-locked by another process or connection. Uses a short busy timeout and always rolls back.
    /// BEST EFFORT and limited to the client history DB: it is a point-in-time probe (the lock can appear
    /// right after it), and other stores/files are not probed. The pre-restore snapshot and automatic
    /// rollback are the safety net for anything the probe cannot foresee.
    /// </summary>
    private void ProbeClientHistoryWritableOrThrow()
    {
        string path = ClientHistoryDbPath;
        if (!File.Exists(path)) return;
        try
        {
            using var probe = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 2
                }.ToString());
            probe.Open();
            using SqliteCommand begin = probe.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();
            using SqliteCommand rollback = probe.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            throw new IOException(
                "The desktop app's conversation history is locked by another process, so the restore was " +
                "not started and nothing was changed. Close the other process or retry. (" + ex.Message + ")", ex);
        }
    }

    private static ZipArchive OpenArchiveOrThrow(string zipPath)
    {
        try { return ZipFile.OpenRead(zipPath); }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) { throw new InvalidDataException("This file is not a valid .zip archive: " + ex.Message); }
    }

    private static async Task<T> ReadJsonEntryOrThrow<T>(ZipArchive archive, string entryName, CancellationToken ct)
    {
        ZipArchiveEntry entry = archive.GetEntry(entryName)
            ?? throw new InvalidDataException($"The backup manifest lists {entryName} but it is missing from the archive.");
        EnsureEntryWithinCap(entry, MaximumJsonEntryBytes);
        try
        {
            await using Stream stream = entry.Open();
            T? value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct).ConfigureAwait(false);
            return value ?? throw new InvalidDataException($"{entryName} in this backup is corrupt.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{entryName} in this backup is corrupt: {ex.Message}");
        }
    }

    private static async Task<BackupManifest> ReadManifestAsync(ZipArchive archive, CancellationToken ct)
    {
        ZipArchiveEntry manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("This file is not a PaRuX backup (manifest.json is missing).");
        EnsureEntryWithinCap(manifestEntry, BackupImportGuardMiddleware.MaximumManifestBytes);
        try
        {
            await using Stream manifestStream = manifestEntry.Open();
            return await JsonSerializer.DeserializeAsync<BackupManifest>(manifestStream, JsonOptions, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("The backup manifest is empty or corrupt.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The backup manifest is corrupt: " + ex.Message);
        }
    }

    private static void ValidateFormatVersion(BackupManifest manifest)
    {
        if (manifest.FormatVersion < 1 || manifest.FormatVersion > CurrentFormatVersion)
        {
            string reason = manifest.FormatVersion > CurrentFormatVersion
                ? "a newer version of PaRuX"
                : "an unrecognized or corrupt version marker";
            throw new InvalidDataException(
                $"This backup was created by {reason} (format {manifest.FormatVersion}) and can't be " +
                $"restored by this version of PaRuX (supports up to format {CurrentFormatVersion}).");
        }
    }

    /// <summary>Cap for JSON entries, which are deserialized in memory.</summary>
    internal const long MaximumJsonEntryBytes = 256L * 1024 * 1024;

    internal static void EnsureEntryWithinCap(ZipArchiveEntry entry, long maxBytes)
    {
        if (entry.Length < 0 || entry.Length > maxBytes)
            throw new InvalidDataException(
                $"{entry.FullName} in this backup declares {entry.Length} uncompressed bytes, over the {maxBytes}-byte limit; refusing to extract it.");
    }

    internal static async Task ExtractEntryOrThrowAsync(ZipArchive archive, string entryName, string destinationPath,
        CancellationToken ct, long maxBytes = BackupImportGuardMiddleware.MaximumSingleEntryBytes)
    {
        ct.ThrowIfCancellationRequested();
        ZipArchiveEntry entry = archive.GetEntry(entryName)
            ?? throw new InvalidDataException($"The backup manifest lists {entryName} but it is missing from the archive.");
        EnsureEntryWithinCap(entry, maxBytes);
        try
        {
            long expected = entry.Length, copied = 0;
            byte[] buffer = new byte[64 * 1024];
            // All callers extract to the current private restore directory.
            // A cancellation leaves it to that attempt's existing cleanup;
            // it cannot write a live store or publish a safety snapshot.
            await using (Stream input = entry.Open())
            await using (var stage = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    if (read > expected - copied)
                        throw new InvalidDataException("The staged store exceeds its declared length.");
                    await stage.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    copied += read;
                }

                if (copied != expected)
                    throw new InvalidDataException("The staged store is shorter than its declared length.");
            }

            ct.ThrowIfCancellationRequested();
            File.SetLastWriteTime(destinationPath, entry.LastWriteTime.DateTime);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw new InvalidDataException($"Could not extract {entryName} from this backup: {ex.Message}"); }
    }

    private static SqliteConnection CreateFileConnection(string path, SqliteOpenMode mode,
        SqliteCacheMode cache = SqliteCacheMode.Default, bool pooling = false) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Cache = cache,
            Pooling = pooling
        }.ToString());

    private static void ValidateSqliteFileOrThrow(string path, string label)
    {
        try
        {
            using var connection = CreateFileConnection(path, SqliteOpenMode.ReadOnly);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_master;";
            command.ExecuteScalar();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"{label} in this backup is not a valid, readable database: {ex.Message}");
        }
    }

    internal static int PrepareConversationArchive(string stagedPath, bool privateRollbackSnapshot, CancellationToken ct)
    {
        // Only user-facing exports can travel to another device. Keep
        // private pre-restore safety snapshots exact for local rollback.
        return privateRollbackSnapshot ? CountRows(stagedPath, "conversations")
            : ConversationBackupPrivacy.FilterStagedExport(stagedPath, ct);
    }

    private static int CountRows(string sqliteFilePath, string table)
    {
        using var connection = CreateFileConnection(sqliteFilePath, SqliteOpenMode.ReadOnly);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + table + ";";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    internal static void BackupSqliteFileTo(string sourcePath, string destinationPath)
    {
        using var source = CreateFileConnection(sourcePath, SqliteOpenMode.ReadOnly);
        source.Open();
        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        // A unique staging file is never reused. Close its native handle even
        // if SQLite throws midway through the backup; do not touch other pools.
        using var destination = CreateFileConnection(destinationPath, SqliteOpenMode.ReadWriteCreate, pooling: false);
        destination.Open();
        source.BackupDatabase(destination);
    }

    private void ReplaceClientHistoryFile(string sourcePath)
    {
        Directory.CreateDirectory(_clientRoot);
        using var source = CreateFileConnection(sourcePath, SqliteOpenMode.ReadOnly);
        source.Open();
        using var destination = CreateFileConnection(ClientHistoryDbPath, SqliteOpenMode.ReadWriteCreate, cache: SqliteCacheMode.Shared);
        destination.Open();
        source.BackupDatabase(destination);
    }

    private void ReplaceClientSettingsFile(string json) =>
        ChatRoutingPreferenceStore.RestoreSettingsAndRetireReviewedIntent(json, _clientRoot);

    private static async Task WriteFileEntryAsync(ZipArchive archive, string entryName, string sourcePath, CancellationToken ct)
    {
        CorporateHumanInstallationBootstrap.RequirePortableBackupMember(entryName);
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream entryStream = entry.Open();
        await using FileStream source = File.OpenRead(sourcePath);
        await source.CopyToAsync(entryStream, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonEntryAsync<T>(ZipArchive archive, string entryName, T value, CancellationToken ct)
    {
        CorporateHumanInstallationBootstrap.RequirePortableBackupMember(entryName);
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream entryStream = entry.Open();
        await JsonSerializer.SerializeAsync(entryStream, value, JsonOptions, ct).ConfigureAwait(false);
    }
}
