using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexV2ServiceTests : IDisposable
{
    private readonly string _stateDir = Path.Combine(Path.GetTempPath(), "parux-semantic-v2-state-" + Guid.NewGuid().ToString("N"));
    private readonly string _repoOne = Path.Combine(Path.GetTempPath(), "parux-semantic-v2-repo1-" + Guid.NewGuid().ToString("N"));
    private readonly string _repoTwo = Path.Combine(Path.GetTempPath(), "parux-semantic-v2-repo2-" + Guid.NewGuid().ToString("N"));

    public SemanticIndexV2ServiceTests()
    {
        Directory.CreateDirectory(_stateDir);
        Directory.CreateDirectory(_repoOne);
        Directory.CreateDirectory(_repoTwo);
    }

    public void Dispose()
    {
        DeleteBestEffort(_stateDir);
        DeleteBestEffort(_repoOne);
        DeleteBestEffort(_repoTwo);
    }

    [Fact]
    public void First_sync_builds_index_and_persists_registration_across_service_instances()
    {
        Write(_repoOne, "src/AlphaService.cs", "public sealed class AlphaService { public void AlphaOperation() {} }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "alpha", RepositoryRoot = _repoOne });

        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "alpha" }
        }).Repositories.Single();

        Assert.True(sync.FullRebuild);
        Assert.Equal(1, sync.AddedFiles);
        Assert.Equal(1, sync.IndexedFiles);

        SemanticIndexV2Service reopened = new(_stateDir, index);
        SemanticRepositoryRegistrationDto registration = reopened.ListRepositories().Single();
        Assert.Equal("alpha", registration.Alias);
        Assert.Equal(1, registration.IndexedFiles);
        Assert.NotNull(registration.LastSyncedUtc);
    }

    [Fact]
    public void Version_two_indexes_TypeScript_module_files_and_preserves_incremental_removal_and_rename()
    {
        const string esm = "src/entry.mts";
        const string cjs = "src/compat.cts";
        const string renamed = "src/adapter.mts";
        Write(_repoOne, esm, "export function ModuleEntry(value: string) { return value; }");
        Write(_repoOne, cjs, "export class CommonAdapter {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "modules", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "modules" }, VerifyAllHashes = true };

        SemanticRepositorySyncResult initial = Assert.Single(service.Sync(request).Repositories);
        Assert.True(initial.FullRebuild);
        Assert.Equal(2, initial.IndexedFiles);
        Assert.Contains(esm, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "ModuleEntry").MetadataJson);
        Assert.Contains(cjs, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "CommonAdapter").MetadataJson);

        Write(_repoOne, esm, "export function UpdatedEntry(value: string) { return value; }");
        File.Move(Path.Combine(_repoOne, cjs), Path.Combine(_repoOne, renamed));
        SemanticRepositorySyncResult edited = Assert.Single(service.Sync(request).Repositories);
        Assert.False(edited.FullRebuild);
        Assert.Equal(1, edited.AddedFiles);
        Assert.Equal(1, edited.RemovedFiles);
        Assert.Equal(1, edited.ChangedFiles);
        Assert.Equal(2, edited.IndexedFiles);
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Name == "ModuleEntry");
        Assert.Contains(renamed, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "CommonAdapter").MetadataJson);
        Assert.Contains(esm, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "UpdatedEntry").MetadataJson);
        Assert.DoesNotContain(graph.ListEntities("file"), file => file.Name == cjs);
    }

    [Fact]
    public void Content_only_change_remains_incremental_when_hash_verification_detects_it()
    {
        Write(_repoOne, "src/Widget.cs", "public sealed class Widget\n{\n    public void OldName() {}\n}\n");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } });

        Write(_repoOne, "src/Widget.cs", "public sealed class Widget\n{\n    public void NewName() {}\n}\n");
        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "one" },
            VerifyAllHashes = true
        }).Repositories.Single();

        Assert.False(sync.FullRebuild);
        Assert.Equal(0, sync.AddedFiles);
        Assert.Equal(0, sync.RemovedFiles);
        Assert.Equal(1, sync.ChangedFiles);
        Assert.Contains(index.SearchContext(_repoOne, "new name").RelevantSymbols, value => value.Contains("NewName"));
        Assert.DoesNotContain(index.SearchContext(_repoOne, "old name").RelevantSymbols, value => value.Contains("OldName"));
    }

    public sealed class LinuxCaseAliasTheoryAttribute : TheoryAttribute
    {
        public LinuxCaseAliasTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires the case-sensitive Linux repository fixture.";
        }
    }

    [LinuxCaseAliasTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Scan_refuses_case_aliased_files_before_publishing_any_changes(bool forceFull, bool oversizedAlias)
    {
        Write(_repoOne, "src/Widget.cs", "public sealed class PreviouslyIndexedWidget {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } };
        service.Sync(request);
        string previousId = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "PreviouslyIndexedWidget").Id;

        if (oversizedAlias)
        {
            using var alias = File.Create(Path.Combine(_repoOne, "src", "widget.cs"));
            alias.SetLength(SemanticIndexV2Service.MaximumIndexedFileBytes + 1);
        }
        else Write(_repoOne, "src/widget.cs", "public sealed class ConflictingAlias {}");
        Write(_repoOne, "src/Unrelated.cs", "public sealed class UnrelatedNewSymbol {}");
        var effects = new List<string>();
        index.AfterFileProjectedForTest = effects.Add;
        request.ForceFull = forceFull;
        Assert.Contains("ambiguous case-insensitive file paths",
            Assert.Throws<InvalidDataException>(() => service.Sync(request)).Message);
        Assert.Empty(effects);
        Assert.Equal(previousId, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "PreviouslyIndexedWidget").Id);
        Assert.DoesNotContain(graph.ListEntities("symbol"), item => item.Name is "ConflictingAlias" or "UnrelatedNewSymbol");
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));
        Assert.Equal(1, service.ListRepositories().Single().IndexedFiles);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Incremental_scan_refuses_case_only_rename_without_publishing(
        bool verifyAllHashes, bool changeBytesAfterRename)
    {
        const string original = "src/Widget.cs";
        const string renamed = "src/widget.cs";
        Write(_repoOne, original, "public sealed class PreviouslyIndexedWidget {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } };
        service.Sync(request);
        ContextEntityDto originalFile = Assert.Single(graph.ListEntities("file"));
        string originalSymbolId = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "PreviouslyIndexedWidget").Id;
        var note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Fixture owner note", Source = "owner" });
        var link = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = originalSymbolId, RelationType = "USES", Source = "owner" });
        DateTime? lastSynced = service.ListRepositories().Single().LastSyncedUtc;

        RenameViaIntermediate(original, renamed);
        if (changeBytesAfterRename)
            Write(_repoOne, renamed, "public sealed class ChangedWidget {}");
        Write(_repoOne, "src/Unrelated.cs", "public sealed class UnrelatedNewSymbol {}");
        var effects = new List<string>();
        index.AfterFileProjectedForTest = effects.Add;
        request.VerifyAllHashes = verifyAllHashes;

        Assert.Equal("Repository file path casing changed. Restore the exact previous spelling, then retry. "
            + "An explicit full rebuild may replace indexed file and symbol identities and drop their attached relationships.",
            Assert.Throws<InvalidDataException>(() => service.Sync(request)).Message);
        Assert.Empty(effects);
        Assert.Equal(originalFile.Id, Assert.Single(graph.ListEntities("file"), file => file.Name == original).Id);
        Assert.Equal(originalSymbolId, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "PreviouslyIndexedWidget").Id);
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Name is "ChangedWidget" or "UnrelatedNewSymbol");
        Assert.Equal(original, ExecuteSemanticSql("SELECT relative_path FROM semantic_files;"));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));
        Assert.Equal(lastSynced, service.ListRepositories().Single().LastSyncedUtc);

        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);

        request.ForceFull = true;
        Assert.True(Assert.Single(service.Sync(request).Repositories).FullRebuild);
        Assert.DoesNotContain(graph.ListEntities("file"), file => file.Name == original);
        Assert.Single(graph.ListEntities("file"), file => file.Name == renamed);
        Assert.DoesNotContain(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
    }

    [Fact]
    public void Incremental_scan_refuses_case_only_rename_of_a_pending_only_path()
    {
        const string pending = "src/Pending.cs";
        const string renamed = "src/pending.cs";
        Write(_repoOne, "src/Saved.cs", "public sealed class StableSymbol {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" }, VerifyAllHashes = true };
        service.Sync(request);
        DateTime? lastSynced = service.ListRepositories().Single().LastSyncedUtc;

        // Mimic interruption after projecting a newly journaled file but before the manifest commit.
        Write(_repoOne, pending, "public sealed class PendingOnlyWidget {}");
        ExecuteSemanticSql("INSERT INTO semantic_pending(alias,relative_path) VALUES('one','src/Pending.cs');");
        index.ReindexFile(_repoOne, pending);
        string previousId = Assert.Single(graph.ListEntities("file"), file => file.Name == pending).Id;
        RenameViaIntermediate(pending, renamed);

        Assert.Contains("path casing changed", Assert.Throws<InvalidDataException>(() => service.Sync(request)).Message);
        Assert.Equal(previousId, Assert.Single(graph.ListEntities("file"), file => file.Name == pending).Id);
        Assert.DoesNotContain(graph.ListEntities("file"), file => file.Name == renamed);
        Assert.Equal("src/Saved.cs", ExecuteSemanticSql("SELECT relative_path FROM semantic_files;"));
        Assert.Equal(pending, ExecuteSemanticSql("SELECT relative_path FROM semantic_pending;"));
        Assert.Equal(lastSynced, service.ListRepositories().Single().LastSyncedUtc);
    }

    [Fact]
    public void Incremental_scan_never_collapses_two_exact_spellings_in_the_pending_journal()
    {
        Write(_repoOne, "src/Widget.cs", "public sealed class StableWidget {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } };
        service.Sync(request);
        string originalId = Assert.Single(graph.ListEntities("file")).Id;
        ExecuteSemanticSql("INSERT INTO semantic_pending(alias,relative_path) VALUES('one','src/Widget.cs'),('one','src/widget.cs');");

        Assert.Contains("pending journal contains ambiguous paths", Assert.Throws<InvalidDataException>(() => service.Sync(request)).Message);
        Assert.Equal(originalId, Assert.Single(graph.ListEntities("file")).Id);
        Assert.Equal(2L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));

        request.ForceFull = true;
        Assert.True(Assert.Single(service.Sync(request).Repositories).FullRebuild);
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));
    }

    private void RenameViaIntermediate(string original, string renamed)
    {
        string intermediate = Path.Combine(_repoOne, "rename-fixture.tmp");
        File.Move(Path.Combine(_repoOne, original), intermediate);
        File.Move(intermediate, Path.Combine(_repoOne, renamed));
    }

    [Fact]
    public void An_explicit_full_rebuild_replaces_ambiguous_historical_manifest_rows_only_from_a_unique_scan()
    {
        Write(_repoOne, "src/Widget.cs", "public sealed class VerifiedWidget {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } };
        service.Sync(request);
        ExecuteSemanticSql("INSERT INTO semantic_files SELECT alias,'src/widget.cs',length_bytes,last_write_ticks,sha256 FROM semantic_files;");
        Assert.Equal(2, service.ListRepositories().Single().IndexedFiles);

        Assert.Contains("a verified full rebuild is required",
            Assert.Throws<InvalidDataException>(() => service.Sync(request)).Message);
        Assert.Equal(2, service.ListRepositories().Single().IndexedFiles);
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));

        request.ForceFull = true;
        Assert.True(service.Sync(request).Repositories.Single().FullRebuild);
        Assert.Equal(1, service.ListRepositories().Single().IndexedFiles);
        Assert.Single(graph.ListEntities("symbol"), item => item.Name == "VerifiedWidget");
    }

    [Theory]
    [InlineData(0, "import /* side effect */", "mjs", "';")]
    [InlineData(1, "import { configure as init } from", "mjs", "';")]
    [InlineData(2, "import configure from", "mjs", "';")]
    [InlineData(2, "import * as configured from", "mjs", "';")]
    [InlineData(3, "const configured = require(", "cjs", "');")]
    [InlineData(4, "const configured = await import(", "mjs", "');")]
    [InlineData(5, "const { setup: configure } = require(", "cjs", "');")]
    public void Missing_or_old_JavaScript_topology_witness_refreshes_exact_unchanged_bytes_without_replacing_symbols(
        int priorEpoch, string moduleDeclaration, string importerExtension, string importSuffix)
    {
        string importer = "src/main." + importerExtension;
        const string imported = "src/configure.mjs";
        string sourceText = moduleDeclaration + "\n './configure.mjs" + importSuffix + (importerExtension == "cjs"
            ? "\nfunction retained() {}"
            : "\nexport function retained() {}");
        Write(_repoOne, importer, sourceText);
        Write(_repoOne, imported, "export function configure() {}");
        const string stableImporter = "src/stable.mjs";
        const string stableTarget = "src/stable-target.mjs";
        Write(_repoOne, stableImporter, "import './stable-target.mjs';");
        Write(_repoOne, stableTarget, "export function stable() {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } };
        service.Sync(request);
        service.Sync(request);
        ContextEntityDto source = Assert.Single(graph.ListEntities("file"), file => file.Name == importer);
        ContextEntityDto target = Assert.Single(graph.ListEntities("file"), file => file.Name == imported);
        string symbolId = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "retained").Id;
        string scope = source.Source![..^importer.Length];
        string stableSourceId = Assert.Single(graph.ListEntities("file"), file => file.Name == stableImporter).Id;
        string stableTargetId = Assert.Single(graph.ListEntities("file"), file => file.Name == stableTarget).Id;
        string stableEdgeId = Assert.Single(graph.GetNeighborhood(stableSourceId)!.OutgoingRelations,
            edge => edge.RelationType == "DEPENDS_ON" && edge.Source == scope && edge.ToEntityId == stableTargetId).Id;
        string dependencyId = Assert.Single(graph.GetNeighborhood(source.Id)!.OutgoingRelations,
            edge => edge.RelationType == "DEPENDS_ON" && edge.Source == scope && edge.ToEntityId == target.Id).Id;
        Assert.True(graph.DeleteRelation(dependencyId));
        ContextEntityDto note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Fixture owner note", Source = "owner" });
        var ownerEdge = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = source.Id, ToEntityId = note.Id, RelationType = "DEPENDS_ON", Source = "owner" });
        ExecuteGraphSql("UPDATE repo_topology_inputs SET imports_json='[]' WHERE entity_id=$file;");
        if (priorEpoch != 0) ExecuteSemanticSql(FormattableString.Invariant($"UPDATE semantic_javascript_topology SET epoch={priorEpoch};"));
        else ExecuteSemanticSql("DROP TABLE semantic_javascript_topology;");
        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;

        // A same-size edit after scanning cannot refresh old graph inputs, even with its timestamp restored.
        string inputFile = Path.Combine(_repoOne, importer);
        DateTime scannedWriteTime = File.GetLastWriteTimeUtc(inputFile);
        var raced = new SemanticIndexV2Service(_stateDir, index)
        {
            BeforePublishForTests = () =>
            {
                Write(_repoOne, importer, sourceText.Replace("configure", "configurx", StringComparison.Ordinal));
                File.SetLastWriteTimeUtc(inputFile, scannedWriteTime);
            }
        };
        Assert.Throws<IOException>(() => raced.Sync(request));
        Assert.Equal("[]", ExecuteGraphSql("SELECT imports_json FROM repo_topology_inputs WHERE entity_id=$file;"));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_javascript_topology WHERE epoch=6;"));
        Write(_repoOne, importer, sourceText);
        File.SetLastWriteTimeUtc(inputFile, scannedWriteTime);

        // A failure inserting the derived edge rolls back its ImportsJson update too.
        ExecuteGraphSql(@"CREATE TRIGGER fixture_abort_dependency BEFORE INSERT ON context_relations
 WHEN NEW.relation_type='DEPENDS_ON' BEGIN SELECT RAISE(ABORT,'fixture refusal'); END;");
        Assert.Throws<SqliteException>(() => service.Sync(request));
        Assert.Equal("[]", ExecuteGraphSql("SELECT imports_json FROM repo_topology_inputs WHERE entity_id=$file;"));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_javascript_topology WHERE epoch=6;"));
        ExecuteGraphSql("DROP TRIGGER fixture_abort_dependency;");

        SemanticRepositorySyncResult migrated = Assert.Single(service.Sync(request).Repositories);
        Assert.False(migrated.FullRebuild);
        Assert.Equal(0, migrated.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(symbolId, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "retained").Id);
        Assert.Equal("[\"./configure.mjs\"]", ExecuteGraphSql("SELECT imports_json FROM repo_topology_inputs WHERE entity_id=$file;"));
        Assert.Equal(1L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_javascript_topology WHERE epoch=6;"));
        Assert.Contains(graph.GetNeighborhood(source.Id)!.OutgoingRelations, relation => relation.Id == ownerEdge.Id);
        Assert.Contains(graph.GetNeighborhood(stableSourceId)!.OutgoingRelations,
            edge => edge.Id == stableEdgeId && edge.ToEntityId == stableTargetId);
        string restored = Assert.Single(graph.GetNeighborhood(source.Id)!.OutgoingRelations, relation =>
            relation.RelationType == "DEPENDS_ON" && relation.Source == scope && relation.ToEntityId == target.Id).Id;
        Assert.Equal(0, Assert.Single(service.Sync(request).Repositories).ChangedFiles);
        Assert.Empty(projected);
        Assert.Contains(graph.GetNeighborhood(source.Id)!.OutgoingRelations, relation => relation.Id == restored);
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Id == symbolId);

        object? ExecuteGraphSql(string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(_stateDir, "context-graph.db"), Pooling = false }.ToString());
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            if (sql.Contains("$file", StringComparison.Ordinal)) command.Parameters.AddWithValue("$file", source.Id);
            return command.ExecuteScalar();
        }
    }

    [Fact]
    public void Side_effect_import_has_detached_stage_and_legacy_edge_parity()
    {
        const string importer = "src/main.js";
        const string imported = "src/configure.mjs";
        Write(_repoOne, importer, "import\n './configure.mjs';\nexport function retained() {}");
        Write(_repoOne, imported, "export function configure() {}");
        var graph = new ContextGraphStore(_stateDir);
        new RepoIndexService(graph).ReindexFiles(_repoOne, [importer, imported]);

        DirectoryInfo stageRoot = Directory.CreateDirectory(Path.Combine(_stateDir, "stage"));
        Assert.True(LocalFileProtection.RestrictToCurrentUser(stageRoot.FullName));
        ContextGraphStore stage = ContextGraphStore.CreateIsolatedRepoStage(stageRoot, _repoOne);
        var files = new[] { importer, imported }.Select(path =>
        {
            string full = Path.Combine(_repoOne, path);
            return new RepoIndexStageEvidence.CapturedFile(path, File.ReadAllBytes(full), File.ReadAllLines(full));
        }).ToArray();
        RepoIndexResult projection = RepoIndexService.ProjectSnapshotForStage(stage, _repoOne, files, default);

        Assert.Equal(1, projection.DependencyRelationsFound);
        Assert.Equal(ReadEdge(graph), ReadEdge(stage));

        (string Target, string? Metadata) ReadEdge(ContextGraphStore store)
        {
            var all = store.ListEntities("file");
            string id = Assert.Single(all, file => file.Name == importer).Id;
            var edge = Assert.Single(store.GetNeighborhood(id)!.OutgoingRelations, relation => relation.RelationType == "DEPENDS_ON");
            return (Assert.Single(all, file => file.Id == edge.ToEntityId).Name, edge.MetadataJson);
        }
    }

    [Fact]
    public void Missing_python_topology_witness_reconciles_old_links_without_replacing_symbols()
    {
        const string importer = "pkg/consumer.py";
        const string misleading = "pkg/helper.go";
        Write(_repoOne, importer, "from .helper import exported\ndef local(): pass\n");
        Write(_repoOne, misleading, "func exported() {}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "python-fixture", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "python-fixture" } };
        service.Sync(request);
        // The initial full rebuild leaves some parser witnesses to the next incremental sync.
        service.Sync(request);
        ContextEntityDto source = Assert.Single(graph.ListEntities("file"), file => file.Name == importer);
        ContextEntityDto unmatched = Assert.Single(graph.ListEntities("file"), file => file.Name == misleading);
        string symbolId = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "local").Id;
        string scope = source.Source![..^importer.Length];
        // Model the stale automatically generated link of a previous projection.
        var stale = graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = source.Id, ToEntityId = unmatched.Id, RelationType = "DEPENDS_ON", Source = scope
        });
        ContextEntityDto ownerNote = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Fixture owner note", Source = "owner" });
        var owner = graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = source.Id, ToEntityId = ownerNote.Id, RelationType = "DEPENDS_ON", Source = "owner"
        });
        ExecuteSemanticSql("DROP TABLE semantic_python_topology;");
        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;

        SemanticRepositorySyncResult migrated = Assert.Single(new SemanticIndexV2Service(_stateDir, index).Sync(request).Repositories);

        Assert.False(migrated.FullRebuild);
        Assert.Equal(0, migrated.ChangedFiles);
        Assert.Empty(projected);
        Assert.Equal(symbolId, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "local").Id);
        Assert.DoesNotContain(graph.GetNeighborhood(source.Id)!.OutgoingRelations, relation => relation.Id == stale.Id);
        Assert.Contains(graph.GetNeighborhood(source.Id)!.OutgoingRelations, relation => relation.Id == owner.Id);
        Assert.Equal(1L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_python_topology;"));
    }

    [Fact]
    public void Missing_parser_witness_projects_unchanged_CSharp_without_reprojecting_other_languages()
    {
        Write(_repoOne, "src/Widget.cs", "public class Widget { public int Gauge { get; set; } }");
        Write(_repoOne, "src/helpers.py", "def retained_helper(): pass");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } };
        service.Sync(request);
        string fileId = Assert.Single(graph.ListEntities("file"), file => file.Name == "src/Widget.cs").Id;
        string symbolId = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "Widget").Id;
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "Gauge").Id));
        var user = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "note", Name = "Fixture owner note", Source = "owner" });
        var fileLink = graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = fileId, ToEntityId = user.Id, RelationType = "DEPENDS_ON", Source = "owner"
        });
        var symbolLink = graph.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = user.Id, ToEntityId = symbolId, RelationType = "USES", Source = "owner"
        });
        ExecuteSemanticSql("DROP TABLE semantic_csharp_projection;");

        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_stateDir, index);
        SemanticRepositorySyncResult migrated = Assert.Single(reopened.Sync(request).Repositories);

        Assert.False(migrated.FullRebuild);
        Assert.Equal(0, migrated.ChangedFiles);
        Assert.Equal(new[] { "src/Widget.cs" }, projected);
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Name == "Gauge");
        Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), file => file.Name == "src/Widget.cs").Id);
        Assert.Equal(symbolId, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "Widget").Id);
        Assert.Contains(graph.GetNeighborhood(user.Id)!.IncomingRelations, link => link.Id == fileLink.Id);
        Assert.Contains(graph.GetNeighborhood(user.Id)!.OutgoingRelations, link => link.Id == symbolLink.Id);
        Assert.Equal(1L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));
        projected.Clear();
        reopened.Sync(request);
        Assert.Empty(projected);

        // A prior binary can replace a projection and write an ordinary sync
        // timestamp, but cannot update this build's parser witness.
        ExecuteSemanticSql("UPDATE semantic_repositories SET last_synced_utc='2000-01-01T00:00:00.0000000Z';");
        reopened.Sync(request);
        Assert.Equal(new[] { "src/Widget.cs" }, projected);
    }

    [Fact]
    public void Interrupted_parser_refresh_keeps_pending_paths_without_crossing_the_rebuild_threshold()
    {
        for (int i = 0; i < SemanticIndexV2Service.FullRebuildMinimumFiles; i++)
            Write(_repoOne, $"src/Widget{i}.cs", $"class Widget{i} {{ public int Gauge {{ get; set; }} }}");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } };
        service.Sync(request);
        CheckLegacyRefresh();

        using var stop = new CancellationTokenSource();
        index.AfterFileProjectedForTest = _ => stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => service.Sync(request, stop.Token));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;")); // Append-only retry is idempotent.

        index.AfterFileProjectedForTest = null;
        var reopened = new SemanticIndexV2Service(_stateDir, index);
        SemanticRepositorySyncResult migrated = Assert.Single(reopened.Sync(request).Repositories);
        Assert.False(migrated.FullRebuild);
        Assert.Equal(0, migrated.ChangedFiles);
        Assert.Equal(1L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));

        // Genuine edits still use the existing full-rebuild threshold.
        CheckLegacyRefresh();
        reopened.FullRebuildChangeRatio = 0.001;
        Write(_repoOne, "src/Widget0.cs", "class Widget0 { public int RealEdit { get; set; } }");
        SemanticRepositorySyncResult changed = Assert.Single(reopened.Sync(request).Repositories);
        Assert.True(changed.FullRebuild);
        Assert.Equal(1, changed.ChangedFiles);

        void CheckLegacyRefresh() => ExecuteSemanticSql("DELETE FROM semantic_csharp_projection;");
    }

    [Fact]
    public void Same_size_after_scan_change_during_parser_refresh_cannot_commit_its_witness()
    {
        const string relative = "src/Widget.cs";
        const string source = "public class Widget { public int Gauge { get; set; } }";
        Write(_repoOne, relative, source);
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } };
        service.Sync(request);
        ExecuteSemanticSql("DELETE FROM semantic_csharp_projection;");
        string path = Path.Combine(_repoOne, "src", "Widget.cs");
        DateTime priorWriteTime = File.GetLastWriteTimeUtc(path);
        var racing = new SemanticIndexV2Service(_stateDir, index)
        {
            BeforePublishForTests = () =>
            {
                Write(_repoOne, relative, source.Replace("Gauge", "Moved", StringComparison.Ordinal));
                File.SetLastWriteTimeUtc(path, priorWriteTime);
            }
        };
        Assert.ThrowsAny<IOException>(() => racing.Sync(request));
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Name == "Gauge");
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Name == "Moved");
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_pending;"));

        Assert.False(Assert.Single(service.Sync(request).Repositories).FullRebuild);
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Name == "Gauge");
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Name == "Moved");
        Assert.Equal(1L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));
    }

    [Fact]
    public void Ambiguous_existing_same_source_symbol_keeps_graph_and_blocks_parser_witness()
    {
        Write(_repoOne, "src/Widget.cs", "public class Widget { public int Gauge { get; set; } }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } };
        service.Sync(request);
        ContextEntityDto symbol = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Widget");
        ContextEntityDto ambiguous = graph.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = symbol.EntityType, Name = symbol.Name, Source = symbol.Source, MetadataJson = symbol.MetadataJson
        });

        Assert.Throws<InvalidDataException>(() => service.Sync(request));
        Assert.NotNull(graph.GetEntity(symbol.Id));
        Assert.NotNull(graph.GetEntity(ambiguous.Id));
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));
    }

    [Fact]
    public void Cancellation_before_append_commit_rolls_back_new_symbol_and_containment()
    {
        Write(_repoOne, "src/Widget.cs", "public class Widget { public int Gauge { get; set; } }");
        using var stop = new CancellationTokenSource();
        bool interrupt = false;
        ContextGraphStore graph = new(_stateDir)
        {
            BeforeFileProjectionCommitForTests = _ => { if (interrupt) stop.Cancel(); }
        };
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } };
        service.Sync(request);
        string fileId = Assert.Single(graph.ListEntities("file")).Id;
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Gauge").Id));

        interrupt = true;
        Assert.ThrowsAny<OperationCanceledException>(() => service.Sync(request, stop.Token));
        Assert.DoesNotContain(graph.ListEntities("symbol"), item => item.Name == "Gauge");
        Assert.Single(graph.GetNeighborhood(fileId)!.OutgoingRelations, relation => relation.RelationType == "CONTAINS");
        Assert.Equal(0L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_csharp_projection;"));

        interrupt = false;
        Assert.False(Assert.Single(service.Sync(request).Repositories).FullRebuild);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Name == "Gauge");
        Assert.Equal(2, graph.GetNeighborhood(fileId)!.OutgoingRelations.Count(relation => relation.RelationType == "CONTAINS"));
    }

    private object? ExecuteSemanticSql(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_stateDir, "semantic-index-v2.db"), Pooling = false
        }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public void Changed_CSharp_declarations_replace_only_the_changed_files_projection()
    {
        Write(_repoOne, "src/Widget.cs", "public class Widget { public int OldGauge { get; set; } }");
        Write(_repoOne, "src/Unchanged.cs", "public class Unchanged { public int SavedGauge { get; set; } }");
        ContextGraphStore graph = new(_stateDir);
        var service = new SemanticIndexV2Service(_stateDir, new RepoIndexService(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" }, VerifyAllHashes = true };
        service.Sync(request);
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Name == "OldGauge");
        string stableId = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "SavedGauge").Id;

        Write(_repoOne, "src/Widget.cs", "public class Widget { public int NewGauge { get; set; } }");
        SemanticRepositorySyncResult updated = Assert.Single(service.Sync(request).Repositories);

        Assert.False(updated.FullRebuild);
        Assert.Equal(1, updated.ChangedFiles);
        Assert.Equal(0, updated.AddedFiles);
        Assert.Equal(0, updated.RemovedFiles);
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Name == "OldGauge");
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Name == "NewGauge");
        Assert.Equal(stableId, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "SavedGauge").Id);
    }

    [Fact]
    public void Missing_JavaScript_witness_appends_to_exact_unchanged_sources_and_preserves_owner_relations()
    {
        const string relative = "src/widget.js";
        const string legacySignature = "export class Widget { restoreGauge() {} }";
        Write(_repoOne, relative, legacySignature);
        Write(_repoOne, "src/stable.cs", "public class Stable {}");
        Write(_repoOne, "src/skipped.ts", "export function stableTs() {}");
        ContextGraphStore graph = new(_stateDir);
        var index = new RepoIndexService(graph);
        var service = new SemanticIndexV2Service(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" } };
        service.Sync(request);
        service.Sync(request);
        string fileId = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string widgetId = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Widget").Id;
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "restoreGauge").Id));
        // The pre-AST projector recorded the raw declaration line, not the
        // new compact signature. Keep the same witnessed file and entity IDs.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_stateDir, "context-graph.db"), Pooling = false }.ToString()))
        {
            connection.Open();
            using SqliteCommand previous = connection.CreateCommand();
            previous.CommandText = "UPDATE context_entities SET metadata_json=$metadata WHERE id=$id;";
            previous.Parameters.AddWithValue("$id", widgetId);
            previous.Parameters.AddWithValue("$metadata", System.Text.Json.JsonSerializer.Serialize(new
                { relativePath = relative, signature = legacySignature, line = 1 }));
            Assert.Equal(1, previous.ExecuteNonQuery());
        }
        ContextEntityDto note = graph.CreateEntity(new CreateContextEntityRequest
            { EntityType = "note", Name = "Fixture owner note", Source = "owner" });
        var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
            { FromEntityId = note.Id, ToEntityId = widgetId, RelationType = "USES", Source = "owner" });
        ExecuteSemanticSql("DROP TABLE semantic_javascript_projection;");

        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;
        var reopened = new SemanticIndexV2Service(_stateDir, index);
        SemanticRepositorySyncResult result = Assert.Single(reopened.Sync(request).Repositories);

        Assert.False(result.FullRebuild);
        Assert.Equal(0, result.ChangedFiles);
        Assert.Equal(new[] { relative }, projected);
        Assert.Contains(graph.ListEntities("symbol"), item => item.Name == "restoreGauge");
        ContextEntityDto retained = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Widget");
        Assert.Equal(widgetId, retained.Id);
        Assert.Contains(legacySignature, retained.MetadataJson);
        Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id);
        Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
        Assert.Equal(1L, ExecuteSemanticSql("SELECT COUNT(*) FROM semantic_javascript_projection;"));
        projected.Clear();
        reopened.Sync(request);
        Assert.Empty(projected);
    }

    [Fact]
    public void Older_JavaScript_epoch_appends_callable_fields_without_replacing_existing_symbols()
    {
        const string relative = "src/widget.mjs";
        Write(_repoOne, relative, "export class Widget { keep() {} restore = () => true; }");
        Write(_repoOne, "src/unrelated.py", "def untouched(): pass");
        ContextGraphStore graph = new(_stateDir);
        var index = new RepoIndexService(graph);
        var service = new SemanticIndexV2Service(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" }, VerifyAllHashes = true };
        service.Sync(request);

        // Emulate a completed epoch-1 projection: it had the class/method,
        // but no callable-field symbol for these same bytes.
        string fileId = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        string keptId = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "keep").Id;
        string unrelatedId = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "untouched").Id;
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "restore").Id));
        ExecuteSemanticSql("UPDATE semantic_javascript_projection SET epoch=1 WHERE alias='one';");

        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;
        SemanticRepositorySyncResult refreshed = Assert.Single(service.Sync(request).Repositories);

        Assert.False(refreshed.FullRebuild);
        Assert.Equal(0, refreshed.ChangedFiles);
        Assert.Equal(new[] { relative }, projected);
        Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id);
        Assert.Equal(keptId, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "keep").Id);
        Assert.Equal(unrelatedId, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "untouched").Id);
        Assert.Contains("callable field restore", Assert.Single(graph.ListEntities("symbol"),
            item => item.Name == "restore").MetadataJson);
        Assert.Equal(12L, ExecuteSemanticSql("SELECT epoch FROM semantic_javascript_projection WHERE alias='one';"));
        projected.Clear();
        service.Sync(request);
        Assert.Empty(projected);
        Assert.Single(graph.ListEntities("symbol"), item => item.Name == "restore");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Older_JavaScript_epochs_refresh_class_bindings_methods_and_fields_without_replacing_prior_symbols(int priorEpoch)
    {
        const string relative = "src/panel.mjs";
        Write(_repoOne, relative, """
            export class OriginalPanel { keep() {} restore = () => true; }
            export const
                LocalThermostat =
                    class PrivateImplementation {
                        calibrateLocal() {}
                        readLocal = () => true;
                    };
            """);
        Write(_repoOne, "src/unrelated.py", "def untouched(): pass");
        ContextGraphStore graph = new(_stateDir);
        var index = new RepoIndexService(graph);
        var service = new SemanticIndexV2Service(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" }, VerifyAllHashes = true };
        service.Sync(request);

        string fileId = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
        if (priorEpoch == 2)
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "LocalThermostat").Id));
        if (priorEpoch < 4)
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "calibrateLocal").Id));
        Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "readLocal").Id));
        var retainedIds = graph.ListEntities("symbol").Select(row => row.Id).Order(StringComparer.Ordinal).ToArray();
        // Instance methods also have an owner-qualified alias since 77a0e202f.
        Assert.Equal(new[] { "LocalThermostat.prototype.calibrateLocal", "OriginalPanel.prototype.keep" },
            graph.ListEntities("symbol").Select(row => row.Name).Where(name => name.Contains('.'))
                .Order(StringComparer.Ordinal));
        Assert.Equal(priorEpoch + 4, retainedIds.Length);
        Assert.DoesNotContain(index.SearchContext(_repoOne, "readLocal").RelevantSymbols,
            row => row.Contains("callable field readLocal", StringComparison.Ordinal));
        ExecuteSemanticSql($"UPDATE semantic_javascript_projection SET epoch={priorEpoch} WHERE alias='one';");

        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;
        SemanticRepositorySyncResult refreshed = Assert.Single(service.Sync(request).Repositories);
        Assert.False(refreshed.FullRebuild);
        Assert.Equal(0, refreshed.ChangedFiles);
        Assert.Equal(new[] { relative }, projected);
        Assert.Equal(fileId, Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id);
        var restoredBinding = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "LocalThermostat");
        var restoredMethod = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "calibrateLocal");
        Assert.Contains("\"line\":3", restoredBinding.MetadataJson);
        Assert.Contains("\"line\":5", restoredMethod.MetadataJson);
        var restoredField = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "readLocal");
        Assert.Contains("\"line\":6", restoredField.MetadataJson);
        Assert.Equal(retainedIds, graph.ListEntities("symbol")
            .Where(row => row.Id != restoredField.Id && (priorEpoch == 4 || row.Id != restoredMethod.Id)
                && (priorEpoch > 2 || row.Id != restoredBinding.Id))
            .Select(row => row.Id).Order(StringComparer.Ordinal));
        Assert.Contains(index.SearchContext(_repoOne, "LocalThermostat").RelevantSymbols,
            row => row.Contains("class LocalThermostat", StringComparison.Ordinal));
        Assert.Contains(index.SearchContext(_repoOne, "calibrateLocal").RelevantSymbols,
            row => row.Contains("method calibrateLocal", StringComparison.Ordinal));
        Assert.Equal(12L, ExecuteSemanticSql("SELECT epoch FROM semantic_javascript_projection WHERE alias='one';"));

        projected.Clear();
        service.Sync(request);
        Assert.Empty(projected);
        Assert.Equal(restoredBinding.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "LocalThermostat").Id);
        Assert.Equal(restoredMethod.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "calibrateLocal").Id);
        Assert.Equal(restoredField.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "readLocal").Id);
    }

    [Fact]
    public void JavaScript_epoch_five_refreshes_literal_members_and_keeps_existing_symbol_ids()
    {
        const string relative = "src/literal-panel.mjs";
        Write(_repoOne, relative, """
            export class Panel {
                oldMethod() {}
                ['refresh-view']() {}
            }
            """);
        ContextGraphStore graph = new(_stateDir);
        var index = new RepoIndexService(graph);
        var service = new SemanticIndexV2Service(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" }, VerifyAllHashes = true };
        service.Sync(request);
        var existing = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "oldMethod");
        var literal = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "refresh-view");
        Assert.True(graph.DeleteEntity(literal.Id));
        ExecuteSemanticSql("UPDATE semantic_javascript_projection SET epoch=5 WHERE alias='one';");

        var projected = new List<string>();
        index.AfterFileProjectedForTest = projected.Add;
        var refreshed = Assert.Single(service.Sync(request).Repositories);
        Assert.False(refreshed.FullRebuild);
        Assert.Equal(0, refreshed.ChangedFiles);
        Assert.Equal(new[] { relative }, projected);
        Assert.Equal(existing.Id, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "oldMethod").Id);
        Assert.Contains("\"line\":3", Assert.Single(graph.ListEntities("symbol"),
            item => item.Name == "refresh-view").MetadataJson);
        Assert.Equal(12L, ExecuteSemanticSql("SELECT epoch FROM semantic_javascript_projection WHERE alias='one';"));
    }

    [Fact]
    public void Changed_JavaScript_projection_keeps_an_unrelated_indexed_file_stable()
    {
        Write(_repoOne, "src/widget.mjs", "export class\n Widget { oldGauge() {} }");
        Write(_repoOne, "src/unchanged.py", "def retained_helper(): pass");
        ContextGraphStore graph = new(_stateDir);
        var service = new SemanticIndexV2Service(_stateDir, new RepoIndexService(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "one", RepositoryRoot = _repoOne });
        var request = new SemanticIndexSyncRequest { Aliases = new List<string> { "one" }, VerifyAllHashes = true };
        service.Sync(request);
        var old = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "oldGauge");
        Assert.Contains("\"line\":2", old.MetadataJson);
        string stableId = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "retained_helper").Id;

        Write(_repoOne, "src/widget.mjs", "export class\n Widget { newGauge() {} }");
        SemanticRepositorySyncResult updated = Assert.Single(service.Sync(request).Repositories);

        Assert.False(updated.FullRebuild);
        Assert.Equal(1, updated.ChangedFiles);
        Assert.DoesNotContain(graph.ListEntities("symbol"), symbol => symbol.Name == "oldGauge");
        Assert.Contains(graph.ListEntities("symbol"), symbol => symbol.Name == "newGauge");
        Assert.Equal(stableId, Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "retained_helper").Id);
    }

    [Fact]
    public void Adding_a_test_file_is_incremental_and_creates_tests_relation_without_replacing_unchanged_entity()
    {
        Write(_repoOne, "src/TaskStore.cs", "public sealed class TaskStore { public void Create() {} }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } });
        string originalSourceId = graph.ListEntities("file")
            .Single(entity => string.Equals(entity.Name, "src/TaskStore.cs", StringComparison.OrdinalIgnoreCase)).Id;

        Write(_repoOne, "tests/TaskStoreTests.cs", "public sealed class TaskStoreTests { public void Create_works() {} }");
        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "repo" }
        }).Repositories.Single();

        Assert.False(sync.FullRebuild);
        Assert.Equal(1, sync.AddedFiles);
        Assert.Equal(originalSourceId, graph.ListEntities("file")
            .Single(entity => string.Equals(entity.Name, "src/TaskStore.cs", StringComparison.OrdinalIgnoreCase)).Id);

        ContextEntityDto testEntity = graph.ListEntities("file")
            .Single(entity => string.Equals(entity.Name, "tests/TaskStoreTests.cs", StringComparison.OrdinalIgnoreCase));
        ContextNeighborhoodResponse neighborhood = graph.GetNeighborhood(testEntity.Id)!;
        Assert.Contains(neighborhood.OutgoingRelations, relation => relation.RelationType == "TESTS");
        Assert.Contains(neighborhood.NeighborEntities, entity =>
            string.Equals(entity.Name, "src/TaskStore.cs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Removing_a_file_is_incremental_and_removes_stale_graph_entities_without_replacing_survivors()
    {
        Write(_repoOne, "src/TaskStore.cs", "public sealed class TaskStore { public void Create() {} }");
        Write(_repoOne, "tests/TaskStoreTests.cs", "public sealed class TaskStoreTests { public void Create_works() {} }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } });
        string originalSourceId = graph.ListEntities("file")
            .Single(entity => string.Equals(entity.Name, "src/TaskStore.cs", StringComparison.OrdinalIgnoreCase)).Id;

        File.Delete(Path.Combine(_repoOne, "tests", "TaskStoreTests.cs"));
        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "repo" }
        }).Repositories.Single();

        Assert.False(sync.FullRebuild);
        Assert.Equal(1, sync.RemovedFiles);
        Assert.DoesNotContain(graph.ListEntities("file"), entity =>
            string.Equals(entity.Name, "tests/TaskStoreTests.cs", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(originalSourceId, graph.ListEntities("file")
            .Single(entity => string.Equals(entity.Name, "src/TaskStore.cs", StringComparison.OrdinalIgnoreCase)).Id);
    }

    [Fact]
    public void Rename_is_one_incremental_add_remove_batch_and_survives_service_restart()
    {
        Write(_repoOne, "src/OldName.cs", "public sealed class RenamedService { public void Run() {} }");
        Write(_repoOne, "src/Stable.cs", "public sealed class Stable { }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } });
        string stableId = graph.ListEntities("file").Single(entity => entity.Name == "src/Stable.cs").Id;

        string oldPath = Path.Combine(_repoOne, "src", "OldName.cs");
        string newPath = Path.Combine(_repoOne, "src", "NewName.cs");
        File.Move(oldPath, newPath);
        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "repo" },
            VerifyAllHashes = true
        }).Repositories.Single();

        Assert.False(sync.FullRebuild);
        Assert.Equal(1, sync.AddedFiles);
        Assert.Equal(1, sync.RemovedFiles);
        Assert.DoesNotContain(graph.ListEntities("file"), entity => entity.Name == "src/OldName.cs");
        Assert.Contains(graph.ListEntities("file"), entity => entity.Name == "src/NewName.cs");
        Assert.Equal(stableId, graph.ListEntities("file").Single(entity => entity.Name == "src/Stable.cs").Id);

        SemanticIndexV2Service reopened = new(_stateDir, index);
        SemanticRepositorySyncResult afterRestart = reopened.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "repo" },
            VerifyAllHashes = true
        }).Repositories.Single();
        Assert.False(afterRestart.FullRebuild);
        Assert.Equal(0, afterRestart.AddedFiles);
        Assert.Equal(0, afterRestart.RemovedFiles);
        Assert.Equal(0, afterRestart.ChangedFiles);
        Assert.Equal(2, afterRestart.IndexedFiles);
    }

    [Theory]
    [InlineData("ui/Main.qml")]
    [InlineData("Views/MainWindow.xaml")]
    [InlineData("cmake/toolchain.cmake")]
    [InlineData("cmake/CMakeLists.txt")]
    [InlineData("config/appsettings.json")]
    [InlineData("Directory.Build.props")]
    [InlineData("frontend/build.gradle.kts")]
    public void Project_and_configuration_files_are_in_index_policy(string relativePath)
    {
        Assert.True(SemanticIndexV2Service.IsIndexableFile(relativePath));
    }

    [Fact]
    public void Project_and_configuration_files_are_persisted_as_searchable_file_evidence()
    {
        Write(_repoOne, "ui/Main.qml", "import QtQuick\nItem { objectName: \"dashboardRoot\" }");
        Write(_repoOne, "Views/MainWindow.xaml", "<Window><Grid x:Name=\"RuntimeDashboard\" /></Window>");
        Write(_repoOne, "cmake/CMakeLists.txt", "add_executable(parux_native main.cpp)");
        Write(_repoOne, "config/appsettings.json", "{ \"runtimeMode\": \"local\" }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "project", RepositoryRoot = _repoOne });

        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "project" }
        }).Repositories.Single();

        Assert.Equal(4, sync.IndexedFiles);
        string[] names = graph.ListEntities("file").Select(entity => entity.Name).ToArray();
        Assert.Contains("ui/Main.qml", names);
        Assert.Contains("Views/MainWindow.xaml", names);
        Assert.Contains("cmake/CMakeLists.txt", names);
        Assert.Contains("config/appsettings.json", names);

        SemanticIndexSearchResponse search = service.Search(new SemanticIndexSearchRequest
        {
            Query = "CMake MainWindow appsettings qml",
            Aliases = new List<string> { "project" },
            MaxFiles = 10,
            MaxSymbols = 10
        });
        Assert.Contains(search.RelevantFiles, value => value.Contains("CMakeLists", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(search.RelevantFiles, value => value.Contains("MainWindow", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Force_full_remains_explicit_and_rebuilds_graph_from_current_manifest_scope()
    {
        Write(_repoOne, "src/Alpha.cs", "public sealed class Alpha { }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = _repoOne });
        service.Sync(new SemanticIndexSyncRequest { Aliases = new List<string> { "repo" } });
        string before = graph.ListEntities("file").Single().Id;

        SemanticRepositorySyncResult forced = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "repo" },
            ForceFull = true
        }).Repositories.Single();

        Assert.True(forced.FullRebuild);
        Assert.NotEqual(before, graph.ListEntities("file").Single().Id);
    }

    [Fact]
    public void Search_without_alias_filter_merges_registered_repositories_with_alias_provenance()
    {
        Write(_repoOne, "src/AlphaBackup.cs", "public sealed class AlphaBackup { public void ExportArchive() {} }");
        Write(_repoTwo, "src/BetaBackup.cs", "public sealed class BetaBackup { public void VerifyArchive() {} }");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "alpha", RepositoryRoot = _repoOne });
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "beta", RepositoryRoot = _repoTwo });
        service.Sync(new SemanticIndexSyncRequest());

        SemanticIndexSearchResponse result = service.Search(new SemanticIndexSearchRequest
        {
            Query = "backup archive",
            MaxFiles = 10,
            MaxSymbols = 20
        });

        Assert.Equal(new[] { "alpha", "beta" }, result.RepositoriesSearched.OrderBy(x => x).ToArray());
        Assert.Contains(result.RelevantFiles, value => value.StartsWith("alpha:", StringComparison.Ordinal));
        Assert.Contains(result.RelevantFiles, value => value.StartsWith("beta:", StringComparison.Ordinal));
    }

    [Fact]
    public void Sync_and_search_include_cpp_headers_sources_and_rust_modules()
    {
        Write(_repoOne, "native/RuntimeEngine.hpp", "struct RuntimeEngine {};\nResult buildNativeRuntime(const Config& config);\n");
        Write(_repoOne, "native/RuntimeEngine.cpp", "Result buildNativeRuntime(const Config& config) { return {}; }\n");
        Write(_repoOne, "rust/runtime.rs", "pub struct RustRuntime {}\npub fn verify_runtime_device() -> bool { true }\n");
        ContextGraphStore graph = new(_stateDir);
        RepoIndexService index = new(graph);
        SemanticIndexV2Service service = new(_stateDir, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "native", RepositoryRoot = _repoOne });

        SemanticRepositorySyncResult sync = service.Sync(new SemanticIndexSyncRequest
        {
            Aliases = new List<string> { "native" }
        }).Repositories.Single();

        Assert.Equal(3, sync.IndexedFiles);
        SemanticIndexSearchResponse result = service.Search(new SemanticIndexSearchRequest
        {
            Query = "native runtime device",
            Aliases = new List<string> { "native" },
            MaxFiles = 10,
            MaxSymbols = 20
        });
        Assert.Contains(result.RelevantFiles, value => value.Contains("RuntimeEngine", StringComparison.Ordinal));
        Assert.Contains(result.RelevantSymbols, value => value.Contains("buildNativeRuntime", StringComparison.Ordinal)
            || value.Contains("verify_runtime_device", StringComparison.Ordinal));
    }

    private static void Write(string root, string relativePath, string content)
    {
        string full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void DeleteBestEffort(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
