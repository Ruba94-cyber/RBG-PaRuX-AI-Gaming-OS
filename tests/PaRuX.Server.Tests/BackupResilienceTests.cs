using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.ArtifactWorkspace;
using PaRuX.Server.Automation;
using PaRuX.Server.Autopilot;
using PaRuX.Server.AutoLab;
using PaRuX.Server.CapabilityProfiler;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.EvalLab;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// BIC-15 S2: backup/restore under concurrency, cancellation, locked files and restart. Every
/// store, the client root and the model directory live in a private temp directory; nothing here
/// can touch the real %LOCALAPPDATA%\PaRuX. A "restart" builds brand-new store instances over the
/// same directories, which is what a process restart observes.
/// </summary>
public sealed class BackupResilienceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-backup-resilience-" + Guid.NewGuid().ToString("N"));
    private string ServerDir => Path.Combine(_root, "server");
    private string ClientDir => Path.Combine(_root, "client");
    private string ModelsDir => Path.Combine(_root, "models");

    public BackupResilienceTests()
    {
        Directory.CreateDirectory(ServerDir);
        Directory.CreateDirectory(ClientDir);
        Directory.CreateDirectory(ModelsDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    internal sealed class Instance : IDisposable
    {
        public required ConversationStore Conversations { get; init; }
        public required MemoryStore Memory { get; init; }
        public required BackupService Backups { get; init; }
        private readonly McpClientRegistry _mcp;
        public Instance(McpClientRegistry mcp) => _mcp = mcp;
        public void Dispose() => _mcp.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal sealed class FakeHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "PaRuX.Server.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private Instance Start() => Build(ServerDir, ClientDir, ModelsDir);

    internal static Instance Build(string serverDir, string clientDir, string modelsDir, ContextGraphStore? contextGraph = null)
    {
        string s = serverDir;
        var embeddings = new EmbeddingService();
        var conversations = new ConversationStore(s);
        var memory = new MemoryStore(embeddings, s);
        var mcp = new McpClientRegistry(s);
        var backups = new BackupService(
            conversations, memory, new RagStore(embeddings, s),
            new TaskStore(s), contextGraph ?? new ContextGraphStore(s), new ArtifactStore(s), new AutomationStore(s),
            new AutopilotStore(s), new EvalStore(s), new AdapterStore(s), new AutoLabStore(s),
            new WorkflowStore(s), new CapabilityProfilerStore(s), new ModelBenchmarkStore(s),
            new PersonaService(s), mcp, new InternetSettingsService(s),
            new RemoteAccessService(Path.Combine(s, "remote-access.json")),
            new SkillRegistryService(s), new CustomWorkflowService(s),
            new AiProfileService(
                new LocalRuntimeService(new FakeHost(), new LocalAiProcessManager(), new ExternalTextProviderService()), s),
            clientDir, modelsDir);
        return new Instance(mcp) { Conversations = conversations, Memory = memory, Backups = backups };
    }

    [Fact]
    public async Task V2_streamed_export_has_the_legacy_members_and_a_single_valid_profile_sidecar()
    {
        using var app = Start();
        var profiles = new ExecutionProfileStore(ServerDir);
        profiles.SetQuality(ExecutionQualityProfile.Overnight);
        using var legacy = new MemoryStream(await app.Backups.ExportAsync(default), writable: false);
        using var original = new ZipArchive(legacy, ZipArchiveMode.Read);
        var service = new ExecutionProfileBackupService(app.Backups, profiles);
        string staging;
        await using (FileStream prepared = await service.PrepareExportAsync(default))
        {
            staging = prepared.Name;
            Assert.Equal(0, prepared.Position);
            var sidecar = ExecutionProfileBackupService.InspectAdmittedArchive(prepared, default);
            Assert.NotNull(sidecar);
            Assert.Equal(ExecutionQualityProfile.Overnight, sidecar.ActiveQualityProfile);
            Assert.Equal(0, prepared.Position);
            using var archive = new ZipArchive(prepared, ZipArchiveMode.Read, leaveOpen: true);
            Assert.Equal(original.Entries.Select(e => e.FullName).Append(ExecutionProfileBackupService.EntryName)
                    .OrderBy(x => x, StringComparer.Ordinal),
                archive.Entries.Select(e => e.FullName).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Single(archive.Entries.Where(e => e.FullName == "manifest.json"));
            Assert.DoesNotContain(archive.Entries, e => e.FullName == "visual-context-v2.db");
        }
        Assert.False(File.Exists(staging));
    }

    private RepoIndexStageEvidence.PreparedRepoProjection PrepareRepository(string name)
    {
        string root = Path.Combine(_root, name);
        RepoIndexStageEvidence.InputFile[] files =
        [
            new("calc.ts", "export function Totals() { return 7; }"u8.ToArray()),
            new("calc.test.ts", "import { Totals } from './calc';\nexport function TestTotals() { return Totals(); }"u8.ToArray())
        ];
        string digest = RepoIndexStageEvidence.Build(root, files, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(root, files, digest, default);
    }

    [Fact]
    public void Fresh_repo_publication_inserts_remapped_graph_and_witness_once_and_never_claims_existing_rows()
    {
        var graph = new ContextGraphStore(ServerDir);
        using var app = Build(ServerDir, ClientDir, ModelsDir, graph);
        var occupied = PrepareRepository("legacy");
        var first = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "project", Name = "My project" });
        var second = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "task", Name = "My notes" });
        var userEdge = graph.CreateRelation(new CreateContextRelationRequest { RelationType = "REFERENCES",
            FromEntityId = first.Id, ToEntityId = second.Id, Source = RepoIndexService.RepoScope(occupied.Evidence.RepositoryRoot) });
        Assert.Null(app.Backups.TryPublishFreshRepoProjection(occupied, default));
        var folded = PrepareRepository("OldFolded");
        var historical = graph.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = "file", Name = "Legacy row",
            Source = RepoIndexService.RepoScope(folded.Evidence.RepositoryRoot).ToLowerInvariant() + "calc.ts"
        });
        Assert.Null(app.Backups.TryPublishFreshRepoProjection(folded, default));

        var prepared = PrepareRepository("fresh");
        var witness = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            app.Backups.TryPublishFreshRepoProjection(prepared, default));
        Assert.Equal(prepared.Evidence.SnapshotSha256, witness.SnapshotSha256);
        Assert.Null(app.Backups.TryPublishFreshRepoProjection(prepared, default));
        var snapshot = graph.ExportSnapshot();
        Assert.Contains(snapshot.Relations, edge => edge.Id == userEdge.Id);
        Assert.Contains(snapshot.Entities, row => row.Id == historical.Id && row.Name == historical.Name);
        var published = snapshot.Entities.Where(row => row.Source?.StartsWith(witness.Scope, StringComparison.Ordinal) == true)
            .ToDictionary(row => row.Id, StringComparer.Ordinal);
        Assert.Equal(prepared.Entities.Count, published.Count);
        Assert.All(prepared.Entities, row => Assert.False(published.ContainsKey(row.StageId)));
        var relations = snapshot.Relations.Where(edge => published.ContainsKey(edge.FromEntityId)).ToList();
        Assert.Equal(prepared.Edges.Count, relations.Count);
        Assert.All(relations, edge => Assert.Contains(edge.ToEntityId, published.Keys));
        using var connection = OpenGraphForPublicationTest();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT snapshot_sha256,publication_id,entity_count,relation_count,topology_count FROM repo_fresh_publications WHERE scope=$scope;";
        command.Parameters.AddWithValue("$scope", witness.Scope);
        using (var row = command.ExecuteReader())
        {
            Assert.True(row.Read());
            Assert.Equal(witness.SnapshotSha256, row.GetString(0));
            Assert.Equal(witness.PublicationId, row.GetString(1));
            Assert.Equal(published.Count, row.GetInt32(2));
            Assert.Equal(relations.Count, row.GetInt32(3));
            Assert.Equal(prepared.Topology.Count, row.GetInt32(4));
            Assert.False(row.Read());
        }
        var topology = graph.EnumerateTopologyInputs(witness.Scope).ToList();
        Assert.Equal(prepared.Topology.Count, topology.Count);
        Assert.All(topology, row => Assert.Equal("file", published[row.EntityId].EntityType));
    }

    [Fact]
    public void Stop_before_fresh_publication_commit_leaves_no_graph_or_witness_and_a_new_attempt_can_retry()
    {
        using var stop = new CancellationTokenSource();
        bool armed = true;
        var graph = new ContextGraphStore(ServerDir)
        {
            BeforeFreshPublicationCommitForTests = () => { if (armed) stop.Cancel(); }
        };
        using var app = Build(ServerDir, ClientDir, ModelsDir, graph);
        var prepared = PrepareRepository("canceled");
        Assert.ThrowsAny<OperationCanceledException>(() => app.Backups.TryPublishFreshRepoProjection(prepared, stop.Token));
        Assert.Empty(graph.ExportSnapshot().Entities);
        Assert.Empty(graph.ExportSnapshot().Relations);
        using (var connection = OpenGraphForPublicationTest())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='repo_fresh_publications';";
            Assert.Equal(0L, command.ExecuteScalar()); // Witness schema was in the same rollback.
            command.CommandText = "SELECT COUNT(*) FROM repo_topology_inputs;";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        armed = false;
        Assert.NotNull(app.Backups.TryPublishFreshRepoProjection(prepared, default));
    }

    [Fact]
    public async Task Fresh_publication_refuses_while_this_backup_instance_holds_real_restore_admission()
    {
        var graph = new ContextGraphStore(ServerDir);
        using var app = Build(ServerDir, ClientDir, ModelsDir, graph);
        var prepared = PrepareRepository("restore-guarded");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var blocked = new PublicationTestRestoreStream();
        Task<BackupImportResult> restore = app.Backups.ImportAsync(blocked, cancel.Token);
        try
        {
            await blocked.Entered.Task.WaitAsync(cancel.Token);
            Assert.Null(app.Backups.TryPublishFreshRepoProjection(prepared, cancel.Token));
            Assert.False(File.Exists(Path.Combine(ServerDir, "context-graph.db")));
        }
        finally { cancel.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);
        Assert.NotNull(app.Backups.TryPublishFreshRepoProjection(prepared, default));
    }

    private SqliteConnection OpenGraphForPublicationTest()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(ServerDir, "context-graph.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private sealed class PublicationTestRestoreStream : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static void SaveConversation(ConversationStore store, string id, string title) =>
        store.Save(id, new ConversationUpsertRequest
        {
            Title = title, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, DocumentJson = "{}"
        });

    private static SqliteConnection CreateFixtureConnection(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());

    private static void AssertIntegrityOk(string dbPath)
    {
        using var c = CreateFixtureConnection(dbPath, SqliteOpenMode.ReadOnly);
        c.Open();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        Assert.Equal("ok", (string?)cmd.ExecuteScalar());
    }

    private static List<string> ConversationTitles(string dbPath)
    {
        var titles = new List<string>();
        using var c = CreateFixtureConnection(dbPath, SqliteOpenMode.ReadOnly);
        c.Open();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "SELECT title FROM conversations ORDER BY title;";
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read()) titles.Add(r.GetString(0));
        return titles;
    }

    private static void CreateClientHistory(string path, string id, string title)
    {
        using var c = CreateFixtureConnection(path, SqliteOpenMode.ReadWriteCreate);
        c.Open();
        using SqliteCommand create = c.CreateCommand();
        create.CommandText = @"CREATE TABLE conversations (
            id TEXT PRIMARY KEY, title TEXT NOT NULL, created_utc TEXT NOT NULL,
            updated_utc TEXT NOT NULL, document_json TEXT NOT NULL);
            INSERT INTO conversations VALUES ('" + id + "','" + title + "','2026-01-01','2026-01-01','{}');";
        create.ExecuteNonQuery();
    }

    private string ExtractEntry(byte[] zip, string entry)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        string path = Path.Combine(_root, "extract-" + Guid.NewGuid().ToString("N") + ".db");
        archive.GetEntry(entry)!.ExtractToFile(path);
        return path;
    }

    [Fact]
    public async Task Export_cancelled_before_or_during_snapshots_throws_and_leaves_live_stores_untouched()
    {
        using Instance app = Start();
        SaveConversation(app.Conversations, "c1", "keep-me");

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.Backups.ExportAsync(preCancelled.Token));

        // Cancel while the snapshot loop is running: repeat with growing delays so the token fires at
        // different points. Each attempt must either finish or cancel cleanly, never corrupt.
        for (int delayMs = 0; delayMs < 40; delayMs += 8)
        {
            using var cts = new CancellationTokenSource();
            Task<byte[]> export = Task.Run(() => app.Backups.ExportAsync(cts.Token));
            cts.CancelAfter(delayMs);
            try { await export; }
            catch (OperationCanceledException) { }
        }

        Assert.Equal("keep-me", app.Conversations.Get("c1")!.Title);
        byte[] fine = await app.Backups.ExportAsync(CancellationToken.None);
        Assert.Contains("keep-me", ConversationTitles(ExtractEntry(fine, "conversations.db")));
    }

    [Fact]
    public async Task Concurrent_writers_during_repeated_exports_still_produce_consistent_archives()
    {
        using Instance app = Start();
        using var stop = new CancellationTokenSource();
        int written = 0;
        Task writer = Task.Run(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                SaveConversation(app.Conversations, "w" + i, "chat-" + i);
                Interlocked.Increment(ref written);
            }
        });
        SpinWait.SpinUntil(() => Volatile.Read(ref written) > 5, TimeSpan.FromSeconds(10));

        var counts = new List<int>();
        for (int run = 0; run < 5; run++)
        {
            byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
            string db = ExtractEntry(zip, "conversations.db");
            AssertIntegrityOk(db);
            List<string> titles = ConversationTitles(db);
            counts.Add(titles.Count);
            Assert.Equal(titles.Count, titles.Distinct().Count());
        }

        stop.Cancel();
        await writer;
        Assert.True(counts[^1] >= counts[0], "later exports must not lose rows written before earlier ones: " + string.Join(",", counts));
        Assert.Equal(Volatile.Read(ref written), app.Conversations.List().Count);
    }

    [Fact]
    public async Task Import_cancelled_before_commit_changes_nothing()
    {
        using Instance app = Start();
        SaveConversation(app.Conversations, "a", "in-archive");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        SaveConversation(app.Conversations, "b", "added-after-backup");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => app.Backups.ImportAsync(new MemoryStream(zip), cts.Token));

        Assert.NotNull(app.Conversations.Get("b"));
        Assert.Empty(Directory.GetFiles(ServerDir, "*" + SqliteDatabaseFileReplacer.StagingSuffix));
    }

    [Fact]
    public async Task Cancellation_when_the_safety_snapshot_is_published_does_not_enter_commit()
    {
        using Instance app = Start();
        string settings = Path.Combine(ClientDir, "settings.json");
        File.WriteAllText(settings, "{\"theme\":\"Archive\"}");
        SaveConversation(app.Conversations, "archived", "in-archive");
        byte[] archive = await app.Backups.ExportAsync(CancellationToken.None);
        File.WriteAllText(settings, "{\"theme\":\"Live\"}");
        app.Conversations.Delete("archived");
        SaveConversation(app.Conversations, "live", "keep-existing");
        using var cancel = new CancellationTokenSource();

        string? published = null;
        app.Backups.PreRestoreSnapshotObserver = path =>
        {
            published = path;
            cancel.Cancel();
        };
        var commits = new List<string>();
        app.Backups.CommitStepObserver = commits.Add;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => app.Backups.ImportAsync(new MemoryStream(archive), cancel.Token));

        Assert.Empty(commits);
        Assert.Equal("keep-existing", app.Conversations.Get("live")!.Title);
        Assert.Null(app.Conversations.Get("archived"));
        Assert.Equal("{\"theme\":\"Live\"}", File.ReadAllText(settings));
        Assert.NotNull(published);
        using ZipArchive snapshot = ZipFile.OpenRead(published);
        using var snapshotSettings = new StreamReader(snapshot.GetEntry("settings.json")!.Open());
        Assert.Equal("{\"theme\":\"Live\"}", await snapshotSettings.ReadToEndAsync());
    }

    [Fact]
    public async Task Cancellation_requested_after_the_commit_boundary_is_ignored_so_no_partial_restore_results()
    {
        using Instance app = Start();
        SaveConversation(app.Conversations, "a", "in-archive");
        app.Memory.Add(new MemoryAddRequest { Scope = "User", Content = "memory-in-archive" });
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        app.Conversations.Delete("a");
        foreach (MemoryEntryDto m in app.Memory.List()) app.Memory.Delete(m.Id);

        using var cts = new CancellationTokenSource();
        var steps = new List<string>();
        app.Backups.CommitStepObserver = label =>
        {
            steps.Add(label);
            cts.Cancel(); // client disconnects as soon as the first replace step finishes
        };

        BackupImportResult result = await app.Backups.ImportAsync(new MemoryStream(zip), cts.Token);

        Assert.True(result.Success);
        Assert.True(steps.Count > 5, "every restore step must still run after cancellation: " + steps.Count);
        Assert.Equal("in-archive", app.Conversations.Get("a")!.Title);
        Assert.Contains(app.Memory.List(), m => m.Content == "memory-in-archive");
    }

    [Fact]
    public async Task Locked_client_history_fails_closed_before_any_store_is_replaced()
    {
        using Instance app = Start();
        SaveConversation(app.Conversations, "a", "in-archive");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        SaveConversation(app.Conversations, "b", "added-after-backup");

        string clientDb = Path.Combine(ClientDir, "parux.db");
        CreateClientHistory(clientDb, "client-1", "client-original");

        using var locker = new SqliteConnection("Data Source=" + clientDb + ";Mode=ReadWrite;Pooling=False");
        locker.Open();
        using (SqliteCommand lockCmd = locker.CreateCommand())
        {
            lockCmd.CommandText = "BEGIN EXCLUSIVE;";
            lockCmd.ExecuteNonQuery();
        }

        var sw = Stopwatch.StartNew();
        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));
        sw.Stop();

        Assert.Contains("nothing was changed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), "the lock probe must use a short bounded wait: " + sw.Elapsed);
        Assert.NotNull(app.Conversations.Get("b")); // server store untouched
        using (SqliteCommand rollback = locker.CreateCommand())
        {
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }
        Assert.Equal(new[] { "client-original" }, ConversationTitles(clientDb));
        Assert.Empty(Directory.GetFiles(ServerDir, "*" + SqliteDatabaseFileReplacer.StagingSuffix));
        Assert.Empty(Directory.GetFiles(ClientDir, "*" + SqliteDatabaseFileReplacer.StagingSuffix));

        // After the lock clears the same archive restores cleanly.
        BackupImportResult retry = await app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None);
        Assert.True(retry.Success);
        Assert.Null(app.Conversations.Get("b"));
    }

    [Fact]
    public async Task A_database_file_held_open_by_a_real_child_process_fails_the_replace_and_keeps_the_original()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows share-mode locking semantics.

        using Instance app = Start();
        SaveConversation(app.Conversations, "a", "in-archive");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        SaveConversation(app.Conversations, "b", "added-after-backup");
        SqliteConnection.ClearAllPools();

        string dbPath = Path.Combine(ServerDir, "conversations.db");
        Assert.True(File.Exists(dbPath), "precondition: conversations.db is the live server store file");
        string readyFile = Path.Combine(_root, "child-ready");
        string script =
            "$f=[System.IO.File]::Open('" + dbPath.Replace("'", "''") + "','Open','Read','Read');" +
            "Set-Content -Path '" + readyFile.Replace("'", "''") + "' -Value 1;" +
            "Start-Sleep -Seconds 60";
        using Process child = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(readyFile), TimeSpan.FromSeconds(20)), "child never took the lock");

            IOException error = await Assert.ThrowsAsync<IOException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));
            Assert.Contains("failed", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFiles(ServerDir, "*" + SqliteDatabaseFileReplacer.StagingSuffix));
        }
        finally
        {
            try { child.Kill(entireProcessTree: true); child.WaitForExit(5000); } catch { }
        }

        // The failed replace left the pre-restore database intact and still writable.
        SqliteConnection.ClearAllPools();
        AssertIntegrityOk(dbPath);
        Assert.Contains("added-after-backup", ConversationTitles(dbPath));
    }

    [Fact]
    public async Task Backup_and_restore_use_the_literal_desktop_history_directory_name()
    {
        string clientDirectory = Path.Combine(_root, "Cronologia locale; città");
        Directory.CreateDirectory(clientDirectory);
        string clientDb = Path.Combine(clientDirectory, "parux.db");
        CreateClientHistory(clientDb, "original", "saved desktop conversation");
        using Instance app = Build(ServerDir, clientDirectory, ModelsDir);
        SaveConversation(app.Conversations, "server-only", "not the desktop snapshot");

        byte[] archive = await app.Backups.ExportAsync(CancellationToken.None);
        string exportedDb = ExtractEntry(archive, "conversations.db");
        AssertIntegrityOk(exportedDb);
        Assert.Equal(new[] { "saved desktop conversation" }, ConversationTitles(exportedDb));

        File.Delete(clientDb);
        CreateClientHistory(clientDb, "later", "changed after export");
        Assert.Equal(new[] { "changed after export" }, ConversationTitles(clientDb));

        using var upload = new MemoryStream(archive);
        BackupImportResult result = await app.Backups.ImportAsync(upload, CancellationToken.None);
        Assert.True(result.Success, result.Message);
        BackupContents receipt = Assert.IsType<BackupContents>(result.Restored);
        Assert.True(receipt.ConversationsIncluded);
        Assert.Equal(1, receipt.ConversationCount);
        Assert.Empty(result.UnsnapshottableStores);
        Assert.NotNull(result.RollbackSnapshotPath);
        string rollbackDb = ExtractEntry(File.ReadAllBytes(result.RollbackSnapshotPath), "conversations.db");
        Assert.Equal(new[] { "changed after export" }, ConversationTitles(rollbackDb));
        AssertIntegrityOk(clientDb);
        Assert.Equal(new[] { "saved desktop conversation" }, ConversationTitles(clientDb));
        Assert.Equal("saved desktop conversation", app.Conversations.Get("original")?.Title);
    }

    [Fact]
    public async Task Restore_then_restart_yields_consistent_recoverable_data_and_no_stranded_staging_files()
    {
        List<string> expected;
        byte[] zip;
        using (Instance first = Start())
        {
            for (int i = 0; i < 20; i++) SaveConversation(first.Conversations, "c" + i, "chat-" + i);
            first.Memory.Add(new MemoryAddRequest { Scope = "User", Content = "restart-marker" });
            File.WriteAllText(Path.Combine(ClientDir, "settings.json"), "{\"theme\":\"Dark\"}");
            expected = first.Conversations.List().Select(c => c.Title).OrderBy(t => t).ToList();
            zip = await first.Backups.ExportAsync(CancellationToken.None);

            // Diverge the live state, then restore over it.
            first.Conversations.Delete("c0");
            SaveConversation(first.Conversations, "extra", "post-backup");
            File.WriteAllText(Path.Combine(ClientDir, "settings.json"), "{\"theme\":\"Light\"}");
            BackupImportResult result = await first.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None);
            Assert.True(result.Success);
        }

        SqliteConnection.ClearAllPools();

        // Restart: new instances over the same directories.
        using Instance second = Start();
        List<string> after = second.Conversations.List().Select(c => c.Title).OrderBy(t => t).ToList();
        Assert.Equal(expected, after);
        Assert.Contains(second.Memory.List(), m => m.Content == "restart-marker");
        Assert.Contains("Dark", File.ReadAllText(Path.Combine(ClientDir, "settings.json")));
        // The desktop client's own history file is recreated from the same archive.
        Assert.Equal(expected, ConversationTitles(Path.Combine(ClientDir, "parux.db")));

        SqliteConnection.ClearAllPools();
        foreach (string db in Directory.GetFiles(_root, "*.db", SearchOption.AllDirectories))
            AssertIntegrityOk(db);
        Assert.Empty(Directory.GetFiles(_root, "*" + SqliteDatabaseFileReplacer.StagingSuffix, SearchOption.AllDirectories));

        // The recovered instance is writable and a second backup round-trips.
        SaveConversation(second.Conversations, "post-restart", "post-restart");
        byte[] again = await second.Backups.ExportAsync(CancellationToken.None);
        Assert.Equal("post-restart", second.Conversations.Get("post-restart")!.Title);
        // The archive prefers the desktop client's authoritative history file (restored above),
        // so it holds the restored conversations; the new server-only row syncs later.
        string again2 = ExtractEntry(again, "conversations.db");
        AssertIntegrityOk(again2);
        Assert.Equal(expected, ConversationTitles(again2));
    }

    [Fact]
    public async Task A_mid_commit_failure_names_what_was_already_restored()
    {
        using Instance app = Start();
        SaveConversation(app.Conversations, "a", "in-archive");
        string settingsTarget = Path.Combine(ClientDir, "settings.json");
        File.WriteAllText(settingsTarget, "{\"theme\":\"Dark\"}");
        byte[] withSettings = await app.Backups.ExportAsync(CancellationToken.None);
        // A directory squatting where the settings file must be written makes that step fail for real.
        File.Delete(settingsTarget);
        Directory.CreateDirectory(settingsTarget);

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(withSettings), CancellationToken.None));
        Assert.Contains("app settings", error.Message);
        Assert.Contains("Already restored before the failure", error.Message);
        Assert.Contains("conversation history", error.Message);
    }

    private async Task<(Instance app, byte[] zip)> PrepareDivergedAsync()
    {
        Instance app = Start();
        SaveConversation(app.Conversations, "a", "in-archive");
        app.Memory.Add(new MemoryAddRequest { Scope = "User", Content = "mem-archive" });
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        app.Conversations.Delete("a");
        foreach (MemoryEntryDto m in app.Memory.List()) app.Memory.Delete(m.Id);
        SaveConversation(app.Conversations, "live", "live-chat");
        app.Memory.Add(new MemoryAddRequest { Scope = "User", Content = "mem-live" });
        return (app, zip);
    }

    private static void AssertPreRestoreState(Instance app)
    {
        Assert.Equal(new[] { "live-chat" }, app.Conversations.List().Select(c => c.Title).ToArray());
        Assert.Equal(new[] { "mem-live" }, app.Memory.List().Select(m => m.Content).ToArray());
    }

    [Fact]
    public async Task V2_restore_commits_the_archived_profile_and_stores_together()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            var profiles = new ExecutionProfileStore(ServerDir);
            profiles.SetQuality(ExecutionQualityProfile.Fast);
            var service = new ExecutionProfileBackupService(app.Backups, profiles);
            using var archive = new MemoryStream(WithArchivedProfile(zip));
            var result = await service.ImportAdmittedAsync(archive, default);

            Assert.True(result.Success);
            Assert.Equal(ExecutionQualityProfile.Overnight, profiles.Get().ActiveQualityProfile);
        }

        using var restarted = Start();
        Assert.Equal("in-archive", Assert.Single(restarted.Conversations.List()).Title);
        Assert.Equal("mem-archive", Assert.Single(restarted.Memory.List()).Content);
        Assert.Equal(ExecutionQualityProfile.Overnight, new ExecutionProfileStore(ServerDir).Get().ActiveQualityProfile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_v2_profile_publication_runs_the_existing_rollback_and_preserves_the_prior_profile(bool failRollback)
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            var stored = new ExecutionProfileStore(ServerDir);
            stored.SetQuality(ExecutionQualityProfile.Fast);
            string priorPath = Path.Combine(ServerDir, "execution-profiles.json");
            byte[] priorBytes = File.ReadAllBytes(priorPath);
            int attempts = 0;
            var rejected = new ExecutionProfileStore(_ =>
            {
                attempts++;
                // This is the final store: it observes the already replaced
                // databases and simulates an ordinary local write failure.
                Assert.Equal("in-archive", Assert.Single(app.Conversations.List()).Title);
                Assert.Equal("mem-archive", Assert.Single(app.Memory.List()).Content);
                if (failRollback)
                    File.WriteAllText(Assert.Single(Directory.GetFiles(Path.Combine(ClientDir, "backups"), "pre-restore-*.zip")), "incomplete fixture ZIP");
                throw new IOException("Execution profile fixture write failed.");
            });
            var service = new ExecutionProfileBackupService(app.Backups, rejected);
            using var archive = new MemoryStream(WithArchivedProfile(zip));

            IOException error = await Assert.ThrowsAsync<IOException>(() => service.ImportAdmittedAsync(archive, default));

            Assert.Equal(1, attempts);
            Assert.Contains("Restoring execution profiles failed", error.Message);
            Assert.Contains(failRollback ? "AUTOMATIC ROLLBACK ALSO FAILED" : "Rolled back automatically", error.Message);
            Assert.Contains(Assert.Single(Directory.GetFiles(Path.Combine(ClientDir, "backups"), "pre-restore-*.zip")), error.Message);
            Assert.Equal(priorBytes, File.ReadAllBytes(priorPath));
        }

        using var restarted = Start();
        if (failRollback)
            Assert.Equal("in-archive", Assert.Single(restarted.Conversations.List()).Title);
        else
            AssertPreRestoreState(restarted);
        Assert.Equal(ExecutionQualityProfile.Fast, new ExecutionProfileStore(ServerDir).Get().ActiveQualityProfile);
    }

    [Fact]
    public async Task V2_local_profile_move_failure_removes_the_created_temporary_file_and_rolls_back_databases()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            string profileFolder = Directory.CreateDirectory(Path.Combine(_root, "profile-files")).FullName;
            var profiles = new ExecutionProfileStore(profileFolder);
            profiles.SetQuality(ExecutionQualityProfile.Fast);
            string target = Path.Combine(profileFolder, "execution-profiles.json");
            string prior = Path.Combine(profileFolder, "prior-profile.json");
            File.Move(target, prior);
            Directory.CreateDirectory(target); // An incompatible target forces the actual atomic move to fail.
            var service = new ExecutionProfileBackupService(app.Backups, profiles);
            using var archive = new MemoryStream(WithArchivedProfile(zip));

            IOException error = await Assert.ThrowsAsync<IOException>(() => service.ImportAdmittedAsync(archive, default));

            Assert.Contains("Restoring execution profiles failed", error.Message);
            Assert.Contains("Rolled back automatically", error.Message);
            AssertPreRestoreState(app);
            Assert.Empty(Directory.GetFiles(profileFolder, "execution-profiles.json.tmp-*"));
            Assert.True(Directory.Exists(target));
            Assert.Equal(ExecutionQualityProfile.Fast, profiles.Get().ActiveQualityProfile);
            Directory.Delete(target);
            File.Move(prior, target);
            Assert.Equal(ExecutionQualityProfile.Fast, new ExecutionProfileStore(profileFolder).Get().ActiveQualityProfile);
        }
    }

    [Fact]
    public async Task Invalid_v2_profile_fails_before_snapshot_or_live_store_mutation()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            int steps = 0;
            app.Backups.CommitStepObserver = _ => steps++;
            var profiles = new ExecutionProfileStore(ServerDir);
            profiles.SetQuality(ExecutionQualityProfile.Fast);
            var service = new ExecutionProfileBackupService(app.Backups, profiles);
            using var archive = new MemoryStream();
            archive.Write(WithArchivedProfile(zip));
            archive.Position = 0;
            using (var bundle = new ZipArchive(archive, ZipArchiveMode.Update, leaveOpen: true))
            {
                bundle.GetEntry(ExecutionProfileBackupService.EntryName)!.Delete();
                using var entry = bundle.CreateEntry(ExecutionProfileBackupService.EntryName).Open();
                entry.Write("{\"activeQualityProfile\":\"unrecognized\"}"u8);
            }
            archive.Position = 0;

            await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportAdmittedAsync(archive, default));

            Assert.Equal(0, steps);
            Assert.False(Directory.Exists(Path.Combine(ClientDir, "backups")));
            AssertPreRestoreState(app);
            Assert.Equal(ExecutionQualityProfile.Fast, profiles.Get().ActiveQualityProfile);
        }
    }

    private static byte[] WithArchivedProfile(byte[] zip) =>
        ExecutionProfileBackupService.AddProfiles(zip, new ExecutionProfileStatus
        {
            ActiveQualityProfile = ExecutionQualityProfile.Overnight
        });

    [Fact]
    public async Task Failure_at_a_later_step_rolls_every_store_back_to_the_pre_restore_content()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            int seen = 0;
            app.Backups.CommitStepObserver = _ => { if (++seen == 3) throw new InvalidOperationException("injected"); };

            IOException error = await Assert.ThrowsAsync<IOException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

            Assert.True(seen >= 3);
            Assert.Contains("Rolled back automatically", error.Message);
            string archive = Directory.GetFiles(Path.Combine(ClientDir, "backups"), "pre-restore-*.zip").Single();
            Assert.Contains(archive, error.Message);
            AssertPreRestoreState(app);
        }
    }

    [Theory]
    [InlineData("absent", "none")]
    [InlineData("empty", "none")]
    [InlineData("nonempty", "none")]
    [InlineData("nonempty", "different-bytes")]
    [InlineData("nonempty", "same-bytes-new-stamp")]
    [InlineData("nonempty", "removed")]
    public async Task Failed_portable_restore_undoes_only_its_observed_model_label_writes(
        string initial, string laterEdit)
    {
        using var app = Start();
        string aliases = Path.Combine(ModelsDir, ".aliases.json");
        string repoIds = Path.Combine(ModelsDir, ".repo-ids.json");
        const string Model = "fixture.gguf";
        ModelDownloadService.ImportAliasesForBackup(new() { [Model] = "archived label" }, ModelsDir);
        ModelDownloadService.ImportRepoIdsForBackup(new() { [Model] = "fixture/archived" }, ModelsDir);
        SaveConversation(app.Conversations, "fixture-thread", "in-archive");
        byte[] zip = await app.Backups.ExportAsync(default);
        SaveConversation(app.Conversations, "fixture-thread", "before-restore");
        byte[]? oldAliases = initial switch
        {
            "empty" => "{ }"u8.ToArray(),
            "nonempty" => "{ \"fixture.gguf\": \"previous label\" }"u8.ToArray(),
            _ => null
        };
        byte[]? oldRepo = initial == "nonempty" ? "{ \"fixture.gguf\": \"fixture/previous\" }"u8.ToArray() : null;
        static void Set(string file, byte[]? bytes)
        {
            if (bytes is null) File.Delete(file); else File.WriteAllBytes(file, bytes);
        }
        Set(aliases, oldAliases);
        Set(repoIds, oldRepo);
        app.Backups.CommitStepObserver = name =>
        {
            if (name != "model repo-id labels") return;
            Assert.Equal("archived label", ModelDownloadService.ExportAliasesForBackup(ModelsDir)?[Model]);
            Assert.Equal("fixture/archived", ModelDownloadService.ExportRepoIdsForBackup(ModelsDir)?[Model]);
            switch (laterEdit)
            {
                case "different-bytes":
                    ModelDownloadService.ImportRepoIdsForBackup(new() { [Model] = "fixture/later" }, ModelsDir);
                    break;
                case "same-bytes-new-stamp":
                    File.SetLastWriteTimeUtc(repoIds, File.GetLastWriteTimeUtc(repoIds).AddMinutes(-1));
                    break;
                case "removed": File.Delete(repoIds); break;
            }
            throw new InvalidOperationException("synthetic commit failure");
        };

        IOException error = await Assert.ThrowsAsync<IOException>(() => app.Backups.ImportAsync(new MemoryStream(zip), default));
        Assert.Equal("before-restore", Assert.Single(app.Conversations.List()).Title);
        if (laterEdit != "none")
        {
            Assert.Equal(laterEdit switch
            {
                "removed" => null,
                "same-bytes-new-stamp" => "fixture/archived",
                _ => "fixture/later"
            }, ModelDownloadService.ExportRepoIdsForBackup(ModelsDir)?[Model]);
            Assert.Equal("archived label", ModelDownloadService.ExportAliasesForBackup(ModelsDir)?[Model]);
            Assert.Contains("model label rollback is unconfirmed", error.Message);
            Assert.DoesNotContain("Rolled back automatically", error.Message);
        }
        else
        {
            Assert.Equal(oldAliases, File.Exists(aliases) ? File.ReadAllBytes(aliases) : null);
            Assert.Equal(oldRepo, File.Exists(repoIds) ? File.ReadAllBytes(repoIds) : null);
            Assert.Contains("Rolled back automatically", error.Message);
        }
    }

    [Fact]
    public async Task Snapshot_failure_aborts_before_any_store_is_replaced()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            File.WriteAllText(Path.Combine(ClientDir, "backups"), "a file where the snapshot directory must be");
            int steps = 0;
            app.Backups.CommitStepObserver = _ => steps++;

            IOException error = await Assert.ThrowsAsync<IOException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

            Assert.Contains("nothing was changed", error.Message);
            Assert.Equal(0, steps);
            AssertPreRestoreState(app);
        }
    }

    [Fact]
    public async Task Double_failure_reports_the_rollback_failure_and_the_archive_path()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            int seen = 0;
            app.Backups.CommitStepObserver = _ =>
            {
                if (++seen != 2) return;
                // Corrupt rather than delete: the archive must still exist for manual recovery.
                foreach (string f in Directory.GetFiles(Path.Combine(ClientDir, "backups"), "pre-restore-*.zip"))
                    File.WriteAllText(f, "not a zip");
                throw new InvalidOperationException("injected");
            };

            IOException error = await Assert.ThrowsAsync<IOException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

            Assert.Contains("AUTOMATIC ROLLBACK ALSO FAILED", error.Message);
            string archive = Directory.GetFiles(Path.Combine(ClientDir, "backups"), "pre-restore-*.zip").Single();
            Assert.Contains(archive, error.Message);
        }
    }

    [Fact]
    public async Task An_independent_valid_archive_never_serves_as_the_automatic_rollback_snapshot()
    {
        (Instance app, byte[] portable) = await PrepareDivergedAsync();
        using (app)
        {
            string? snapshot = null;
            app.Backups.PreRestoreSnapshotObserver = path => snapshot = path;
            app.Backups.CommitStepObserver = label =>
            {
                if (label != "the server's conversation history") return;
                Assert.NotNull(snapshot);
                // Supply a structurally valid but different archive at the
                // same location via an independent disposable-fixture operation.
                File.WriteAllBytes(snapshot, portable);
                throw new IOException("Synthetic store commit failure.");
            };

            IOException error = await Assert.ThrowsAsync<IOException>(
                () => app.Backups.ImportAsync(new MemoryStream(portable), CancellationToken.None));

            Assert.Contains("AUTOMATIC ROLLBACK ALSO FAILED", error.Message);
            Assert.Contains("The original safety snapshot could not be verified", error.Message);
            Assert.DoesNotContain("Rolled back automatically", error.Message);
            Assert.Equal(portable, File.ReadAllBytes(snapshot!));
        }
    }

    [Fact]
    public async Task Pre_restore_snapshots_are_retained_up_to_the_limit()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            for (int i = 0; i < BackupService.PreRestoreSnapshotsToKeep + 2; i++)
            {
                await app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None);
                await Task.Delay(5);
            }
            Assert.Equal(BackupService.PreRestoreSnapshotsToKeep,
                Directory.GetFiles(Path.Combine(ClientDir, "backups"), "pre-restore-*.zip").Length);
        }
    }

    [Fact]
    public async Task An_entry_declaring_more_uncompressed_bytes_than_the_cap_is_refused_before_extraction()
    {
        string zipPath = Path.Combine(_root, "cap.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("big.db");
            using Stream stream = entry.Open();
            stream.Write(new byte[4096]);
        }
        using ZipArchive read = ZipFile.OpenRead(zipPath);
        string dest = Path.Combine(_root, "out.db");

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupService.ExtractEntryOrThrowAsync(read, "big.db", dest, default, maxBytes: 1024));
        Assert.Contains("refusing to extract", error.Message);
        Assert.False(File.Exists(dest));

        await BackupService.ExtractEntryOrThrowAsync(read, "big.db", dest, default, maxBytes: 4096); // exactly at the cap is allowed
        Assert.True(File.Exists(dest));
    }

    /// <summary>Deletes a live store's database files from underneath it, making it unexportable.</summary>
    private void BreakStore(string dbName)
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string path = Path.Combine(ServerDir, dbName + suffix);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task A_store_that_cannot_be_snapshotted_makes_restore_refuse_by_default_with_nothing_changed()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            BreakStore("model-benchmarks.db");
            int steps = 0;
            app.Backups.CommitStepObserver = _ => steps++;

            var refusal = await Assert.ThrowsAsync<BackupService.IncompleteRollbackSnapshotException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

            Assert.Contains("model-benchmarks.db", refusal.UnsnapshottableStores);
            Assert.Contains("nothing was changed", refusal.Message);
            Assert.Equal(0, steps);
            AssertPreRestoreState(app);
            string backups = Path.Combine(ClientDir, "backups");
            Assert.True(!Directory.Exists(backups) || Directory.GetFiles(backups).Length == 0,
                "a refused restore must not leave a snapshot behind");
        }
    }

    [Fact]
    public async Task Opt_in_restores_over_a_broken_store_and_reports_the_partial_snapshot()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            BreakStore("model-benchmarks.db");

            BackupImportResult result = await app.Backups.ImportAsync(
                new MemoryStream(zip), CancellationToken.None, allowIncompleteRollbackSnapshot: true);

            Assert.True(result.Success);
            Assert.Contains("model-benchmarks.db", result.UnsnapshottableStores);
            Assert.True(File.Exists(result.RollbackSnapshotPath));
            using var rollback = ZipFile.OpenRead(result.RollbackSnapshotPath!);
            Assert.NotNull(rollback.GetEntry("manifest.json"));
            Assert.NotNull(rollback.GetEntry("conversations.db"));
            Assert.Null(rollback.GetEntry("model-benchmarks.db"));
            Assert.Null(rollback.GetEntry("execution-profiles.json")); // Not a public v2 export.
            Assert.Equal("in-archive", app.Conversations.Get("a")!.Title);
        }
    }

    [Fact]
    public async Task Opt_in_failure_rolls_back_what_was_snapshotted_and_names_what_could_not_be()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            BreakStore("model-benchmarks.db");
            int seen = 0;
            app.Backups.CommitStepObserver = _ => { if (++seen == 3) throw new InvalidOperationException("injected"); };

            IOException error = await Assert.ThrowsAsync<IOException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None, allowIncompleteRollbackSnapshot: true));

            Assert.Contains("PARTIAL snapshot", error.Message);
            Assert.Contains("model-benchmarks.db", error.Message);
            Assert.Contains("CANNOT be rolled back", error.Message);
            AssertPreRestoreState(app);
        }
    }

    [Fact]
    public async Task A_corrupt_store_file_is_refused_by_default_and_its_bytes_are_never_rewritten()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            // Stale WAL/SHM sidecars could let SQLite read a valid page 1 from the log, so they go with the damaged file.
            SqliteConnection.ClearAllPools();
            string database = Path.Combine(ServerDir, "model-benchmarks.db");
            foreach (string suffix in new[] { "-wal", "-shm" })
                if (File.Exists(database + suffix)) File.Delete(database + suffix);
            byte[] damaged = "damaged by hand, not an SQLite database"u8.ToArray();
            File.WriteAllBytes(database, damaged);

            var refusal = await Assert.ThrowsAsync<BackupService.IncompleteRollbackSnapshotException>(
                () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

            Assert.Contains("model-benchmarks.db", refusal.UnsnapshottableStores);
            SqliteConnection.ClearAllPools(); // the refused backup left pooled handles open; release them before reading
            Assert.Equal(damaged, File.ReadAllBytes(database));
            AssertPreRestoreState(app);
        }
    }

    [Fact]
    public async Task Rollback_removes_a_settings_file_that_did_not_exist_before_the_restore()
    {
        using Instance app = Start();
        string settings = Path.Combine(ClientDir, "settings.json");
        File.WriteAllText(settings, "{\"theme\":\"Dark\"}");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        File.Delete(settings); // pre-restore state: no settings file

        app.Backups.CommitStepObserver = label =>
        {
            if (label == "app settings") throw new InvalidOperationException("injected after settings were written");
        };

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

        Assert.Contains("Rolled back automatically", error.Message);
        Assert.False(File.Exists(settings), "settings.json created by the failed restore must be removed by the rollback");
    }

    [Fact]
    public async Task A_role_config_file_created_by_failed_restore_does_not_survive_an_empty_snapshot()
    {
        using Instance app = Start();
        string roles = Path.Combine(ClientDir, "model-role-overrides.json");
        File.WriteAllText(roles, """{"fast":"fixture-archive.gguf"}""");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        File.Delete(roles);
        app.Backups.CommitStepObserver = label =>
        {
            if (label == "model role/candidate assignments") throw new IOException("Fixture failure after creating local role config.");
        };

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

        Assert.Contains("Rolled back automatically", error.Message);
        Assert.False(File.Exists(roles));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_role_config_restore_recovers_absence_valid_state_and_exact_corrupt_bytes(bool previouslyHadOverrides)
    {
        using Instance app = Start();
        string roles = Path.Combine(ClientDir, "model-role-overrides.json");
        string origins = Path.Combine(ClientDir, "model-role-override-origins.json");
        string pools = Path.Combine(ClientDir, "model-role-candidate-pools.json");
        string unrelated = Path.Combine(ClientDir, "component-skips.json");
        File.WriteAllText(roles, """{"fast":"fixture-archive.gguf"}""");
        File.WriteAllText(pools, """{"fast":["fixture-archive.gguf"]}""");
        SaveConversation(app.Conversations, "archived", "archive only");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);

        if (previouslyHadOverrides) File.WriteAllText(roles, """{"fast":"fixture-live.gguf"}""");
        else File.Delete(roles);
        // This old corrupt sidecar is local state, not accepted external archive input.
        byte[] corrupt = [0xFF, 0xFE, 0x00];
        File.WriteAllBytes(origins, corrupt);
        File.WriteAllText(pools, """{"fast":["fixture-live.gguf"]}""");
        File.WriteAllText(unrelated, """{"comfyui":"fixture-live"}""");
        app.Conversations.Delete("archived");
        SaveConversation(app.Conversations, "live", "keep live");
        app.Backups.CommitStepObserver = label =>
        {
            if (label != "model role/candidate assignments") return;
            Assert.Equal("""{"fast":"fixture-archive.gguf"}""", File.ReadAllText(roles));
            Assert.False(File.Exists(origins)); // the input has no origins by design
            throw new IOException("Fixture failure after the role configuration write.");
        };

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

        Assert.Contains("Rolled back automatically", error.Message);
        Assert.Equal(previouslyHadOverrides, File.Exists(roles));
        if (previouslyHadOverrides) Assert.Equal("""{"fast":"fixture-live.gguf"}""", File.ReadAllText(roles));
        Assert.Equal(corrupt, File.ReadAllBytes(origins));
        Assert.Equal("""{"fast":["fixture-live.gguf"]}""", File.ReadAllText(pools));
        Assert.Equal("""{"comfyui":"fixture-live"}""", File.ReadAllText(unrelated));
        Assert.Equal("keep live", app.Conversations.Get("live")!.Title);
        Assert.Null(app.Conversations.Get("archived"));
    }

    [Fact]
    public async Task A_newer_role_config_edit_is_left_untouched_and_partial_rollback_is_reported()
    {
        using Instance app = Start();
        string roles = Path.Combine(ClientDir, "model-role-overrides.json");
        File.WriteAllText(roles, """{"fast":"fixture-archive.gguf"}""");
        SaveConversation(app.Conversations, "archived", "archive only");
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);

        File.Delete(roles);
        app.Conversations.Delete("archived");
        SaveConversation(app.Conversations, "live", "keep live");
        app.Backups.CommitStepObserver = label =>
        {
            if (label != "model role/candidate assignments") return;
            File.WriteAllText(roles, """{"fast":"fixture-new-edit.gguf"}""");
            throw new IOException("Fixture failure after an independent role edit.");
        };

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

        Assert.Contains("ROLLBACK ALSO FAILED", error.Message);
        Assert.Contains("it was not overwritten by rollback", error.Message);
        Assert.DoesNotContain("Rolled back automatically", error.Message);
        Assert.Equal("""{"fast":"fixture-new-edit.gguf"}""", File.ReadAllText(roles));
        Assert.Equal("keep live", app.Conversations.Get("live")!.Title);
        Assert.Null(app.Conversations.Get("archived"));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    public async Task Corrupt_role_config_supplied_by_a_backup_still_refuses_before_commit(string invalidConfig)
    {
        using Instance app = Start();
        string roles = Path.Combine(ClientDir, "model-role-overrides.json");
        File.WriteAllText(roles, invalidConfig);
        byte[] zip = await app.Backups.ExportAsync(CancellationToken.None);
        File.WriteAllText(roles, """{"fast":"fixture-live.gguf"}""");
        bool started = false;
        app.Backups.CommitStepObserver = _ => started = true;

        await Assert.ThrowsAsync<InvalidDataException>(() => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

        Assert.False(started);
        Assert.Equal("""{"fast":"fixture-live.gguf"}""", File.ReadAllText(roles));
    }

    private sealed class LinuxRoleConfigPermissionFactAttribute : FactAttribute
    {
        public LinuxRoleConfigPermissionFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is not
                (System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64))
                Skip = "Requires the Linux x64/arm64 role configuration filesystem and POSIX permission bits.";
        }
    }

    [LinuxRoleConfigPermissionFact]
    public async Task Optional_role_config_remains_owner_only_across_forward_replacement_and_rollback()
    {
        using Instance app = Start();
        string path = Path.Combine(ClientDir, "model-role-overrides.json");
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.WriteAllText(path, """{"fast":"fixture-archive.gguf"}""");
        byte[] archive = await app.Backups.ExportAsync(CancellationToken.None);
        File.WriteAllText(path, """{"fast":"fixture-live.gguf"}""");
        File.SetUnixFileMode(path, privateMode);
        UnixFileMode? duringRestore = null;
        app.Backups.CommitStepObserver = label =>
        {
            if (label != "model role/candidate assignments") return;
            duringRestore = File.GetUnixFileMode(path);
            throw new IOException("Fixture failure during restore.");
        };

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(archive), CancellationToken.None));

        Assert.Contains("Rolled back automatically", error.Message);
        Assert.Equal(privateMode, duringRestore);
        Assert.Equal(privateMode, File.GetUnixFileMode(path));
        Assert.Equal("""{"fast":"fixture-live.gguf"}""", File.ReadAllText(path));
    }

    [Fact]
    public async Task A_directory_at_an_optional_role_config_leaf_refuses_restore_without_mutating_live_data()
    {
        using Instance app = Start();
        string path = Path.Combine(ClientDir, "model-role-overrides.json");
        File.WriteAllText(path, """{"fast":"fixture-archive.gguf"}""");
        byte[] archive = await app.Backups.ExportAsync(CancellationToken.None);
        File.Delete(path);
        Directory.CreateDirectory(path);
        string marker = Path.Combine(path, "untouched.txt");
        File.WriteAllText(marker, "Existing fixture data.");
        SaveConversation(app.Conversations, "live", "keep live");
        bool enteredCommit = false;
        app.Backups.CommitStepObserver = _ => enteredCommit = true;

        IOException error = await Assert.ThrowsAsync<IOException>(
            () => app.Backups.ImportAsync(new MemoryStream(archive), CancellationToken.None));

        Assert.Contains("not a regular file", error.Message);
        Assert.False(enteredCommit);
        Assert.Equal("keep live", app.Conversations.Get("live")!.Title);
        Assert.Equal("Existing fixture data.", File.ReadAllText(marker));
    }

    [Fact]
    public async Task Concurrent_restores_are_serialized()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            using var firstStepReached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            int stepsSeen = 0;
            app.Backups.CommitStepObserver = _ =>
            {
                if (Interlocked.Increment(ref stepsSeen) == 1)
                {
                    firstStepReached.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                }
            };

            Task<BackupImportResult> first = Task.Run(() => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));
            Assert.True(firstStepReached.Wait(TimeSpan.FromSeconds(30)));
            Task<BackupImportResult> second = Task.Run(() => app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None));

            await Task.Delay(1500); // plenty of time for an unserialized second restore to start replacing stores
            Assert.Equal(1, Volatile.Read(ref stepsSeen));
            Assert.False(second.IsCompleted);

            release.Set();
            Assert.True((await first).Success);
            Assert.True((await second).Success);
            Assert.True(stepsSeen > 2);
            Assert.Equal("in-archive", app.Conversations.Get("a")!.Title);
        }
    }

    [Fact]
    public async Task Retention_orders_by_write_time_and_never_prunes_the_snapshot_just_created()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            string dir = Path.Combine(ClientDir, "backups");
            Directory.CreateDirectory(dir);
            // Name order and write-time order deliberately disagree.
            string oldButNamedNewest = Path.Combine(dir, "pre-restore-99990101T000000000Z.zip");
            string[] recent = new[] { "b", "c", "d" }.Select(n => Path.Combine(dir, "pre-restore-20000101T00000000" + n + "Z.zip")).ToArray();
            foreach (string f in recent.Append(oldButNamedNewest)) File.WriteAllText(f, "x");
            File.SetLastWriteTimeUtc(oldButNamedNewest, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            for (int i = 0; i < recent.Length; i++)
                File.SetLastWriteTimeUtc(recent[i], DateTime.UtcNow.AddMinutes(-(i + 1)));

            BackupImportResult result = await app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None);

            Assert.True(File.Exists(result.RollbackSnapshotPath), "the just-created snapshot must survive pruning");
            Assert.False(File.Exists(oldButNamedNewest), "oldest by write time is pruned even though its name sorts newest");
            Assert.False(File.Exists(recent[2]));
            Assert.True(File.Exists(recent[0]));
            Assert.True(File.Exists(recent[1]));
            Assert.Equal(BackupService.PreRestoreSnapshotsToKeep, Directory.GetFiles(dir, "pre-restore-*.zip").Length);
        }
    }

    [Fact]
    public async Task Snapshot_directory_is_restricted_to_the_current_user_and_system()
    {
        if (!OperatingSystem.IsWindows()) return;
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            await app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None);

            var security = new DirectoryInfo(Path.Combine(ClientDir, "backups")).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected, "inheritance must be disabled");
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
            Assert.All(rules, r =>
            {
                Assert.Equal(System.Security.AccessControl.AccessControlType.Allow, r.AccessControlType);
                Assert.True(r.IdentityReference.Equals(me) || r.IdentityReference.Equals(system),
                    "unexpected principal on the safety snapshot folder: " + r.IdentityReference.Value);
            });
            Assert.Contains(rules, r => r.IdentityReference.Equals(me));
            Assert.Contains(rules, r => r.IdentityReference.Equals(system));
        }
    }

    [Fact]
    public async Task Clearing_safety_snapshots_deletes_them()
    {
        (Instance app, byte[] zip) = await PrepareDivergedAsync();
        using (app)
        {
            await app.Backups.ImportAsync(new MemoryStream(zip), CancellationToken.None);
            string dir = Path.Combine(ClientDir, "backups");
            Assert.NotEmpty(Directory.GetFiles(dir, "pre-restore-*.zip"));

            int removed = await app.Backups.ClearPreRestoreSnapshotsAsync(CancellationToken.None);

            Assert.True(removed >= 1);
            Assert.Empty(Directory.GetFiles(dir, "pre-restore-*"));
        }
    }
}
