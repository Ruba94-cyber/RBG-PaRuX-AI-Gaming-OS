using System.Buffers;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>
/// vNext Phase 21/22 - the Local Context Graph's storage. SQLite, same convention as every other
/// vNext store (WAL, lazy schema, test-injectable directory) - deliberately not a dedicated graph
/// database (directive section 41: "Do NOT add a heavyweight database without justification").
/// Two tables (entities, relations) are enough to represent the directive's example relations
/// ("project USES model", "task MODIFIES repository", ...) with plain SQL joins; a real graph
/// engine would only earn its complexity at a scale/traversal-depth this local, single-user store
/// has no reason to expect.
///
/// Entirely local, per directive section 42 - nothing here ever leaves this machine on its own.
/// Explicit deletion, a versioned inspectable export, one-hop neighborhood retrieval and bounded
/// multi-hop traversal are all first-class store operations; callers cannot request an unbounded
/// whole-graph traversal through the retrieval API.
/// </summary>
public sealed partial class ContextGraphStore
{
    private static readonly object LiveGate = new();
    private readonly object _gate;
    private const int MaximumTraversalDepth = 4;
    private const int MaximumTraversalEntities = 200;
    private bool _initialized;

    private readonly string _databaseDirectory;

    public ContextGraphStore() : this(ServerState.StateDirectory) { }
    public ContextGraphStore(string databaseDirectory) : this(databaseDirectory, stageScope: null) { }

    private ContextGraphStore(string databaseDirectory, string? stageScope)
    {
        _databaseDirectory = databaseDirectory;
        _stageScope = stageScope;
        _stageRevision = stageScope == null ? null : Guid.NewGuid().ToString("N");
        _gate = IsIsolatedRepoStage ? new object() : LiveGate;
    }

    private readonly string? _stageScope;
    private readonly string? _stageRevision;
    internal bool IsIsolatedRepoStage => _stageScope != null;

    internal void RequireIsolatedRepoStageScope(string scope)
    {
        if (!IsIsolatedRepoStage || !string.Equals(scope, _stageScope, StringComparison.Ordinal))
            throw new InvalidOperationException("Repository projection requires its exact isolated stage scope.");
    }

    /// <summary>For a newly owned, protected empty directory only. Never opens a live graph.</summary>
    internal static ContextGraphStore CreateIsolatedRepoStage(DirectoryInfo directory, string repositoryRoot)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
            Directory.EnumerateFileSystemEntries(directory.FullName).Any() ||
            !PaRuX.Server.Knowledge.LocalFileProtection.IsRestricted(directory.FullName))
            throw new InvalidDataException("A fresh private repository staging directory is required.");
        return new(directory.FullName, stageScope: RepoIndexService.RepoScope(repositoryRoot));
    }

    private string DatabasePath => Path.Combine(_databaseDirectory, "context-graph.db");

    internal SavedRepoSymbolSearchResult BrowseSavedSymbols(string repoKey, string query, CancellationToken ct,
        string? exactRelativePath = null, bool filterFile = false, int? startLine = null, SavedRepoSymbolLineCursor? cursor = null) =>
        SavedRepoSymbolReader.Read(DatabasePath, repoKey, query, ct, exactRelativePath, filterFile, startLine, cursor);

    private SqliteConnection Open(bool shortBusyTimeout = false)
    {
        Directory.CreateDirectory(_databaseDirectory);
        string connectionString = SqlitePoolIsolation.BuildConnectionString(
            DatabasePath, SqliteOpenMode.ReadWriteCreate, SqliteCacheMode.Shared);
        if (IsIsolatedRepoStage || shortBusyTimeout)
            connectionString = new SqliteConnectionStringBuilder(connectionString) { Pooling = false, DefaultTimeout = 1 }.ToString();
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            // WAL + synchronous=NORMAL: consistent after any crash except when persistent data
            // was not flushed on an OS or power failure; unchanged for live graphs.
            using (SqliteCommand pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA synchronous=NORMAL;";
                pragma.ExecuteNonQuery();
            }
            EnsureSchema(connection);
            return connection;
        }
        catch when (IsIsolatedRepoStage || shortBusyTimeout)
        {
            connection.Dispose();
            throw;
        }
    }

    private void EnsureSchema(SqliteConnection connection)
    {
        lock (_gate)
        {
            if (_initialized && SqliteSchemaGuard.HasAllTables(connection, "context_entities", "context_relations",
                    "repo_topology_inputs", "repo_topology_import_refs", "repo_topology_call_refs", "repo_topology_ref_migrations")) return;
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS context_entities (
    id TEXT PRIMARY KEY,
    entity_type TEXT NOT NULL,
    name TEXT NOT NULL,
    metadata_json TEXT,
    source TEXT,
    created_utc TEXT NOT NULL,
    updated_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_context_entities_type ON context_entities(entity_type);
CREATE INDEX IF NOT EXISTS ix_context_entities_type_name ON context_entities(entity_type, name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS ix_context_entities_source ON context_entities(source);
CREATE TABLE IF NOT EXISTS context_relations (
    id TEXT PRIMARY KEY,
    from_entity_id TEXT NOT NULL,
    relation_type TEXT NOT NULL,
    to_entity_id TEXT NOT NULL,
    metadata_json TEXT,
    source TEXT,
    created_utc TEXT NOT NULL,
    FOREIGN KEY (from_entity_id) REFERENCES context_entities(id) ON DELETE CASCADE,
    FOREIGN KEY (to_entity_id) REFERENCES context_entities(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS ix_context_relations_from ON context_relations(from_entity_id);
CREATE INDEX IF NOT EXISTS ix_context_relations_to ON context_relations(to_entity_id);
CREATE TABLE IF NOT EXISTS repo_topology_inputs (
    source TEXT PRIMARY KEY,
    entity_id TEXT NOT NULL,
    imports_json TEXT NOT NULL,
    calls_json TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_repo_topology_inputs_entity ON repo_topology_inputs(entity_id);
CREATE TABLE IF NOT EXISTS repo_topology_import_refs (
    source TEXT NOT NULL,
    entity_id TEXT NOT NULL,
    import_spec TEXT NOT NULL,
    PRIMARY KEY(source, import_spec)
);
CREATE INDEX IF NOT EXISTS ix_repo_topology_import_refs_spec ON repo_topology_import_refs(import_spec COLLATE NOCASE, source);
CREATE INDEX IF NOT EXISTS ix_repo_topology_import_refs_entity ON repo_topology_import_refs(entity_id);
CREATE TABLE IF NOT EXISTS repo_topology_call_refs (
    source TEXT NOT NULL,
    entity_id TEXT NOT NULL,
    call_name TEXT NOT NULL,
    PRIMARY KEY(source, call_name)
);
CREATE INDEX IF NOT EXISTS ix_repo_topology_call_refs_name ON repo_topology_call_refs(call_name COLLATE NOCASE, source);
CREATE INDEX IF NOT EXISTS ix_repo_topology_call_refs_entity ON repo_topology_call_refs(entity_id);
CREATE TABLE IF NOT EXISTS repo_topology_ref_migrations (
    id INTEGER PRIMARY KEY CHECK (id = 1)
);
CREATE TRIGGER IF NOT EXISTS trg_repo_topology_inputs_insert AFTER INSERT ON repo_topology_inputs
BEGIN
    DELETE FROM repo_topology_import_refs WHERE source = NEW.source;
    DELETE FROM repo_topology_call_refs WHERE source = NEW.source;
    INSERT OR IGNORE INTO repo_topology_import_refs(source, entity_id, import_spec)
        SELECT NEW.source, NEW.entity_id, value FROM json_each(CASE WHEN json_valid(NEW.imports_json) THEN NEW.imports_json ELSE '[]' END);
    INSERT OR IGNORE INTO repo_topology_call_refs(source, entity_id, call_name)
        SELECT NEW.source, NEW.entity_id, value FROM json_each(CASE WHEN json_valid(NEW.calls_json) THEN NEW.calls_json ELSE '[]' END);
END;
CREATE TRIGGER IF NOT EXISTS trg_repo_topology_inputs_update AFTER UPDATE ON repo_topology_inputs
BEGIN
    DELETE FROM repo_topology_import_refs WHERE source = OLD.source;
    DELETE FROM repo_topology_call_refs WHERE source = OLD.source;
    INSERT OR IGNORE INTO repo_topology_import_refs(source, entity_id, import_spec)
        SELECT NEW.source, NEW.entity_id, value FROM json_each(CASE WHEN json_valid(NEW.imports_json) THEN NEW.imports_json ELSE '[]' END);
    INSERT OR IGNORE INTO repo_topology_call_refs(source, entity_id, call_name)
        SELECT NEW.source, NEW.entity_id, value FROM json_each(CASE WHEN json_valid(NEW.calls_json) THEN NEW.calls_json ELSE '[]' END);
END;
CREATE TRIGGER IF NOT EXISTS trg_repo_topology_inputs_delete AFTER DELETE ON repo_topology_inputs
BEGIN
    DELETE FROM repo_topology_import_refs WHERE source = OLD.source;
    DELETE FROM repo_topology_call_refs WHERE source = OLD.source;
END;";
            command.ExecuteNonQuery();
            if (IsIsolatedRepoStage)
            {
                command.CommandText = @"CREATE TABLE stage_repo_membership (
    kind TEXT NOT NULL CHECK (kind IN ('file', 'symbol', 'CONTAINS', 'topology', 'TESTS', 'DEPENDS_ON', 'CALLS')),
    member_id TEXT NOT NULL,
    source TEXT NOT NULL,
    scope TEXT NOT NULL,
    revision TEXT NOT NULL,
    from_id TEXT,
    to_id TEXT,
    CHECK (CASE WHEN kind IN ('TESTS', 'DEPENDS_ON', 'CALLS')
        THEN from_id IS NOT NULL AND to_id IS NOT NULL
        ELSE from_id IS NULL AND to_id IS NULL END),
    PRIMARY KEY (kind, member_id));";
                command.ExecuteNonQuery();
            }
            EnsureTopologyRefIndexes(connection);
            _initialized = true;
        }
    }

    private static void EnsureTopologyRefIndexes(SqliteConnection connection)
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand migrated = connection.CreateCommand();
        migrated.Transaction = transaction;
        migrated.CommandText = "SELECT 1 FROM repo_topology_ref_migrations WHERE id = 1;";
        if (migrated.ExecuteScalar() == null)
        {
            using SqliteCommand backfill = connection.CreateCommand();
            backfill.Transaction = transaction;
            backfill.CommandText = @"
INSERT OR IGNORE INTO repo_topology_import_refs(source, entity_id, import_spec)
    SELECT t.source, t.entity_id, j.value FROM repo_topology_inputs t, json_each(CASE WHEN json_valid(t.imports_json) THEN t.imports_json ELSE '[]' END) j;
INSERT OR IGNORE INTO repo_topology_call_refs(source, entity_id, call_name)
    SELECT t.source, t.entity_id, j.value FROM repo_topology_inputs t, json_each(CASE WHEN json_valid(t.calls_json) THEN t.calls_json ELSE '[]' END) j;
INSERT INTO repo_topology_ref_migrations(id) VALUES (1);";
            backfill.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public ContextEntityDto CreateEntity(CreateContextEntityRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.EntityType)) throw new InvalidDataException("An entity type is required.");
        if (string.IsNullOrWhiteSpace(request.Name)) throw new InvalidDataException("An entity name is required.");

        DateTime now = DateTime.UtcNow;
        var dto = new ContextEntityDto
        {
            Id = Guid.NewGuid().ToString("N"),
            EntityType = request.EntityType,
            Name = request.Name,
            MetadataJson = request.MetadataJson,
            Source = request.Source,
            CreatedUtc = now,
            UpdatedUtc = now
        };

        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"INSERT INTO context_entities
(id, entity_type, name, metadata_json, source, created_utc, updated_utc)
VALUES ($id, $type, $name, $metadata, $source, $created, $updated);";
            command.Parameters.AddWithValue("$id", dto.Id);
            command.Parameters.AddWithValue("$type", dto.EntityType);
            command.Parameters.AddWithValue("$name", dto.Name);
            command.Parameters.AddWithValue("$metadata", (object?)dto.MetadataJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$source", (object?)dto.Source ?? DBNull.Value);
            command.Parameters.AddWithValue("$created", dto.CreatedUtc.ToString("O"));
            command.Parameters.AddWithValue("$updated", dto.UpdatedUtc.ToString("O"));
            command.ExecuteNonQuery();
        }
        return dto;
    }

    // Observation only: no access to the transaction or SQLite connection.
    internal Action<string>? BeforeFileProjectionCommitForTests { get; init; }

    /// <summary>
    /// Atomically replaces one source's file/symbol entities and CONTAINS relations. Removing the
    /// old source and publishing the new projection share a transaction, so readers cannot observe
    /// a half-indexed file and relations from other sources cannot retain deleted IDs.
    /// </summary>
    internal IReadOnlyList<ContextEntityDto> ReplaceSourceEntitiesWithContainment(
        string source,
        IReadOnlyList<CreateContextEntityRequest> requests,
        TopologyInputs? topologyInputs = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) throw new ArgumentException("At least one file entity is required.", nameof(requests));
        if (!string.Equals(requests[0].EntityType, "file", StringComparison.Ordinal)
            || requests.Skip(1).Any(request => !string.Equals(request.EntityType, "symbol", StringComparison.Ordinal)))
            throw new InvalidDataException("A source projection must contain one file entity followed by zero or more symbol entities.");

        DateTime now = DateTime.UtcNow;
        var entities = new List<ContextEntityDto>(requests.Count);
        foreach (CreateContextEntityRequest request in requests)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(request.EntityType)) throw new InvalidDataException("An entity type is required.");
            if (string.IsNullOrWhiteSpace(request.Name)) throw new InvalidDataException("An entity name is required.");
            entities.Add(new ContextEntityDto
            {
                Id = Guid.NewGuid().ToString("N"),
                EntityType = request.EntityType,
                Name = request.Name,
                MetadataJson = request.MetadataJson,
                Source = source,
                CreatedUtc = now,
                UpdatedUtc = now
            });
        }

        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            ct.ThrowIfCancellationRequested();
            if (IsIsolatedRepoStage)
            {
                if (!source.StartsWith(_stageScope!, StringComparison.Ordinal) || source.Length == _stageScope!.Length ||
                    topologyInputs == null)
                    throw new InvalidDataException("A fresh scoped repository projection and topology inputs are required.");
                using var existing = connection.CreateCommand();
                existing.Transaction = transaction;
                existing.CommandText = @"SELECT EXISTS(SELECT 1 FROM context_entities WHERE source = $source
    UNION ALL SELECT 1 FROM repo_topology_inputs WHERE source = $source
    UNION ALL SELECT 1 FROM stage_repo_membership WHERE source = $source);";
                existing.Parameters.AddWithValue("$source", source);
                if (Convert.ToInt64(existing.ExecuteScalar()) != 0)
                    throw new InvalidDataException("The private repository stage cannot replace an existing source.");
            }
            else
            {
                RefuseWitnessedLegacyFileMutation(connection, transaction, source, ct);
                DeleteSourceEntitiesInternal(connection, transaction, source);
            }

            for (int i = 0; i < entities.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ContextEntityDto entity = entities[i];
                using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = @"INSERT INTO context_entities
(id, entity_type, name, metadata_json, source, created_utc, updated_utc)
VALUES ($id, $type, $name, $metadata, $source, $created, $updated);";
                insert.Parameters.AddWithValue("$id", entity.Id);
                insert.Parameters.AddWithValue("$type", entity.EntityType);
                insert.Parameters.AddWithValue("$name", entity.Name);
                insert.Parameters.AddWithValue("$metadata", (object?)entity.MetadataJson ?? DBNull.Value);
                insert.Parameters.AddWithValue("$source", source);
                insert.Parameters.AddWithValue("$created", now.ToString("O"));
                insert.Parameters.AddWithValue("$updated", now.ToString("O"));
                insert.ExecuteNonQuery();
                RecordStageMembership(connection, transaction, entity.EntityType, entity.Id, source);

                if (i == 0) continue;
                using SqliteCommand relation = connection.CreateCommand();
                relation.Transaction = transaction;
                relation.CommandText = @"INSERT INTO context_relations
(id, from_entity_id, relation_type, to_entity_id, metadata_json, source, created_utc)
VALUES ($id, $from, 'CONTAINS', $to, NULL, $source, $created);";
                string relationId = Guid.NewGuid().ToString("N");
                relation.Parameters.AddWithValue("$id", relationId);
                relation.Parameters.AddWithValue("$from", entities[0].Id);
                relation.Parameters.AddWithValue("$to", entity.Id);
                relation.Parameters.AddWithValue("$source", source);
                relation.Parameters.AddWithValue("$created", now.ToString("O"));
                relation.ExecuteNonQuery();
                RecordStageMembership(connection, transaction, "CONTAINS", relationId, source);
            }

            ct.ThrowIfCancellationRequested();
            if (topologyInputs != null)
            {
                UpsertTopologyInputRow(connection, transaction, source, entities[0].Id, topologyInputs);
                RecordStageMembership(connection, transaction, "topology", entities[0].Id, source);
            }

            BeforeFileProjectionCommitForTests?.Invoke(source);
            // Everything for this source (old-row deletion, new entities, edges and
            // topology inputs) rolls back together if stop wins before commit.
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        return entities;
    }

    /// <summary>Extends a witnessed-by-bytes legacy projection without replacing identities.
    /// No existing entity, relation, or topology row is changed. Ambiguous continuity fails closed.</summary>
    internal string AppendUnchangedSourceDeclarations(string source,
        IReadOnlyList<CreateContextEntityRequest> requests, string contentHash, CancellationToken ct,
        IReadOnlyCollection<(string Name, string Signature, int LineNumber)>? exactPreviousDeclarations = null)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (IsIsolatedRepoStage || requests.Count == 0 || requests[0].EntityType != "file"
            || requests.Any(request => request.Source != source)
            || ReadFileHash(requests[0].MetadataJson) != contentHash)
            throw UndeterminedProjection();

        var missing = new Dictionary<(string Name, string Signature, int Line), CreateContextEntityRequest>();
        foreach (CreateContextEntityRequest request in requests.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            if (request.EntityType != "symbol" || !missing.TryAdd(
                DeclarationKey(request.Name, request.MetadataJson, requests[0].Name), request))
                throw UndeterminedProjection();
        }

        var allowedPrevious = exactPreviousDeclarations?.ToHashSet();
        var replacementKeys = allowedPrevious is null ? null : missing.Keys.ToLookup(key => (key.Name, key.Line));
        var seenKeys = new HashSet<(string Name, string Signature, int Line)>();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            RefuseWitnessedLegacyFileMutation(connection, transaction, source, ct);
            string? fileId = null;
            var retainedSymbols = new HashSet<string>(StringComparer.Ordinal);
            using (SqliteCommand read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = @"SELECT id,entity_type,name,metadata_json FROM context_entities
WHERE source=$source;";
                read.Parameters.AddWithValue("$source", source);
                using SqliteDataReader reader = read.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    string id = reader.GetString(0);
                    string name = reader.GetString(2);
                    string? metadata = reader.IsDBNull(3) ? null : reader.GetString(3);
                    switch (reader.GetString(1))
                    {
                        case "file":
                            if (fileId is not null || name != requests[0].Name
                                || !string.Equals(ReadFileHash(metadata), contentHash, StringComparison.OrdinalIgnoreCase))
                                throw UndeterminedProjection();
                            fileId = id;
                            break;
                        case "symbol":
                            var key = DeclarationKey(name, metadata, requests[0].Name);
                            if (!seenKeys.Add(key) || !retainedSymbols.Add(id))
                                throw UndeterminedProjection();
                            if (missing.Remove(key)) break;
                            if (allowedPrevious?.Contains(key) != true) throw UndeterminedProjection();

                            // The old entry was derived from these exact bytes. Keep its ID and
                            // graph relations, without adding a second same-line declaration.
                            var compatible = replacementKeys![(key.Name, key.Line)].Take(2).ToArray();
                            if (compatible.Length > 1 || (compatible.Length == 1 && !missing.Remove(compatible[0])))
                                throw UndeterminedProjection();
                            break;
                        default:
                            throw UndeterminedProjection();
                    }
                }
            }

            // Require existing repository-owned topology and containment witnesses.
            // Never adopt arbitrary same-source rows or repair ambiguous historic links.
            if (fileId is null) throw UndeterminedProjection();
            using (SqliteCommand topology = connection.CreateCommand())
            {
                topology.Transaction = transaction;
                topology.CommandText = "SELECT entity_id FROM repo_topology_inputs WHERE source=$source;";
                topology.Parameters.AddWithValue("$source", source);
                if (topology.ExecuteScalar() as string != fileId) throw UndeterminedProjection();
            }
            using (SqliteCommand owned = connection.CreateCommand())
            {
                owned.Transaction = transaction;
                owned.CommandText = @"SELECT to_entity_id FROM context_relations
WHERE from_entity_id=$file AND source=$source AND relation_type='CONTAINS';";
                owned.Parameters.AddWithValue("$file", fileId);
                owned.Parameters.AddWithValue("$source", source);
                using SqliteDataReader reader = owned.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!retainedSymbols.Remove(reader.GetString(0))) throw UndeterminedProjection();
                }
            }
            if (retainedSymbols.Count != 0) throw UndeterminedProjection();

            if (missing.Count > 0)
            {
                using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = @"INSERT INTO context_entities
(id,entity_type,name,metadata_json,source,created_utc,updated_utc)
VALUES($symbol,'symbol',$name,$metadata,$source,$now,$now);
INSERT INTO context_relations
(id,from_entity_id,relation_type,to_entity_id,metadata_json,source,created_utc)
VALUES($edge,$file,'CONTAINS',$symbol,NULL,$source,$now);";
                var symbol = insert.Parameters.Add("$symbol", SqliteType.Text);
                var edge = insert.Parameters.Add("$edge", SqliteType.Text);
                var name = insert.Parameters.Add("$name", SqliteType.Text);
                var metadata = insert.Parameters.Add("$metadata", SqliteType.Text);
                insert.Parameters.AddWithValue("$source", source);
                insert.Parameters.AddWithValue("$file", fileId);
                insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                foreach (CreateContextEntityRequest request in missing.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    symbol.Value = Guid.NewGuid().ToString("N");
                    edge.Value = Guid.NewGuid().ToString("N");
                    name.Value = request.Name;
                    metadata.Value = request.MetadataJson!;
                    insert.ExecuteNonQuery();
                }
                BeforeFileProjectionCommitForTests?.Invoke(source);
            }
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return fileId;
        }

        static string? ReadFileHash(string? metadata)
        {
            using var document = ReadProjectionMetadata(metadata);
            return document.RootElement.TryGetProperty("contentHash", out var hash)
                && hash.ValueKind == System.Text.Json.JsonValueKind.String ? hash.GetString() : null;
        }

        static (string Name, string Signature, int Line) DeclarationKey(string name, string? metadata, string path)
        {
            using var document = ReadProjectionMetadata(metadata);
            var root = document.RootElement;
            if (!root.TryGetProperty("relativePath", out var relative)
                || relative.ValueKind != System.Text.Json.JsonValueKind.String || relative.GetString() != path
                || !root.TryGetProperty("signature", out var signature)
                || signature.ValueKind != System.Text.Json.JsonValueKind.String || string.IsNullOrEmpty(signature.GetString())
                || !root.TryGetProperty("line", out var line) || line.ValueKind != System.Text.Json.JsonValueKind.Number
                || !line.TryGetInt32(out int number) || number < 1)
                throw UndeterminedProjection();
            return (name, signature.GetString()!, number);
        }

        static System.Text.Json.JsonDocument ReadProjectionMetadata(string? metadata)
        {
            if (metadata is null) throw UndeterminedProjection();
            try
            {
                var document = System.Text.Json.JsonDocument.Parse(metadata,
                    new System.Text.Json.JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
                if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object) return document;
                document.Dispose();
                throw UndeterminedProjection();
            }
            catch (System.Text.Json.JsonException) { throw UndeterminedProjection(); }
        }

        static InvalidDataException UndeterminedProjection() =>
            new("The existing repository projection cannot be safely extended in place.");
    }

    private void RecordStageMembership(SqliteConnection connection, SqliteTransaction transaction,
        string kind, string id, string source, string? from = null, string? to = null)
    {
        if (_stageScope == null) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"INSERT INTO stage_repo_membership (kind, member_id, source, scope, revision, from_id, to_id)
VALUES ($kind, $id, $source, $scope, $revision, $from, $to);";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$scope", _stageScope);
        command.Parameters.AddWithValue("$revision", _stageRevision!);
        command.Parameters.AddWithValue("$from", (object?)from ?? DBNull.Value);
        command.Parameters.AddWithValue("$to", (object?)to ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    internal sealed record StageMembership(string Kind, string Id, string Source, string? From = null, string? To = null);

    internal IEnumerable<StageMembership> ReadStageMembership(string scope)
    {
        RequireIsolatedRepoStageScope(scope);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, member_id, source, scope, revision, from_id, to_id FROM stage_repo_membership;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(3) != _stageScope || reader.GetString(4) != _stageRevision)
                throw new InvalidDataException("Repository stage membership has an unexpected scope or revision.");
            yield return new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6));
        }
    }

    internal Action<string>? BeforeFileDeletionCommitForTests { get; init; }

    internal void DeleteSourceEntities(string source, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            if (!IsIsolatedRepoStage)
                RefuseWitnessedLegacyFileMutation(connection, transaction, source, ct);
            DeleteSourceEntitiesInternal(connection, transaction, source);
            BeforeFileDeletionCommitForTests?.Invoke(source);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }
    }

    // Live Chat run: the context graph had grown to 1.4 GB (every coding task's worktree index) and
    // substr()/full-type scans made a 3-file repository take 35 s to index and 19 s to search. A
    // prefix range on the indexed `source` column touches only the requested repository scope.
    private const string ScopeRangeSql = "source >= $lo AND source < $hi AND substr(source, 1, length($lo)) = $lo";

    private static void AddScopeRange(SqliteCommand command, string sourcePrefix)
    {
        command.Parameters.AddWithValue("$lo", sourcePrefix);
        // U+10FFFF (UTF-8 F4 8F BF BF) is the largest code point, so paths with supplementary characters
        // (e.g. emoji, UTF-8 F0..F4) still fall inside the range; "\uffff" (EF BF BF) excluded them.
        command.Parameters.AddWithValue("$hi", sourcePrefix + "\U0010FFFF\U0010FFFF");
    }

    internal enum PrefixDeletionOutcome { NoRows, Removed, Protected }

    internal PrefixDeletionOutcome DeleteSourcePrefix(string sourcePrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            if (OverlapsFreshPublication(connection, transaction, sourcePrefix))
                return PrefixDeletionOutcome.Protected;
            int removed = 0;
            using (SqliteCommand deleteRelations = connection.CreateCommand())
            {
                deleteRelations.Transaction = transaction;
                // Two statements, one per indexed column: "from IN (..) OR to IN (..)" made SQLite scan
                // the whole relations table (live: minutes on a 1.4 GB graph).
                deleteRelations.CommandText = @"DELETE FROM context_relations
WHERE from_entity_id IN (SELECT id FROM context_entities WHERE +entity_type IN ('file','symbol') AND " + ScopeRangeSql + @");
DELETE FROM context_relations
WHERE to_entity_id IN (SELECT id FROM context_entities WHERE +entity_type IN ('file','symbol') AND " + ScopeRangeSql + ");";
                AddScopeRange(deleteRelations, sourcePrefix);
                removed += deleteRelations.ExecuteNonQuery();
            }

            using (SqliteCommand deleteInputs = connection.CreateCommand())
            {
                deleteInputs.Transaction = transaction;
                deleteInputs.CommandText = "DELETE FROM repo_topology_inputs WHERE " + ScopeRangeSql + ";";
                AddScopeRange(deleteInputs, sourcePrefix);
                removed += deleteInputs.ExecuteNonQuery();
            }

            using (SqliteCommand deleteEntities = connection.CreateCommand())
            {
                deleteEntities.Transaction = transaction;
                deleteEntities.CommandText = "DELETE FROM context_entities WHERE +entity_type IN ('file','symbol') AND " + ScopeRangeSql + ";";
                AddScopeRange(deleteEntities, sourcePrefix);
                removed += deleteEntities.ExecuteNonQuery();
            }

            transaction.Commit();
            return removed > 0 ? PrefixDeletionOutcome.Removed : PrefixDeletionOutcome.NoRows;
        }
    }

    // Existing symbol metadata, not a second store or schema. This marker
    // describes an Acornima binding location, never a proven call target.
    internal const string JavaScriptNavigationBindingMarker = "\"jsBindingNavigationOnly\":true";
    private const string CallCandidateFilterSql = " AND lower(substr(source, -4)) NOT IN ('.pyi','.csx')"
        + " AND NOT ((lower(substr(source, -3)) = '.js' OR lower(substr(source, -4)) IN ('.mjs','.cjs'))"
        + " AND instr(coalesce(metadata_json,''), '" + JavaScriptNavigationBindingMarker + "') > 0)";

    internal static bool IsJavaScriptNavigationBinding(ContextEntityDto row) =>
        JavaScriptDeclarationIndex.SupportsExtension(Path.GetExtension(row.Source ?? string.Empty).ToLowerInvariant())
        && row.MetadataJson?.Contains(JavaScriptNavigationBindingMarker, StringComparison.Ordinal) == true;

    /// <summary>Entities of one type whose source starts with <paramref name="sourcePrefix"/>, via the source index.</summary>
    internal List<ContextEntityDto> ListEntitiesBySourcePrefix(string entityType, string sourcePrefix) =>
        ListEntitiesBySourcePrefixCore(entityType, sourcePrefix, callCandidatesOnly: false);

    internal List<ContextEntityDto> ListCallCandidatesBySourcePrefix(string sourcePrefix) =>
        ListEntitiesBySourcePrefixCore("symbol", sourcePrefix, callCandidatesOnly: true);

    private List<ContextEntityDto> ListEntitiesBySourcePrefixCore(string entityType, string sourcePrefix,
        bool callCandidatesOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT id, entity_type, name, metadata_json, source, created_utc, updated_utc
FROM context_entities WHERE +entity_type = $type AND " + ScopeRangeSql
                + (callCandidatesOnly ? CallCandidateFilterSql : "") + " ORDER BY created_utc DESC;";
            command.Parameters.AddWithValue("$type", entityType);
            AddScopeRange(command, sourcePrefix);
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<ContextEntityDto>();
            while (reader.Read())
            {
                result.Add(new ContextEntityDto
                {
                    Id = reader.GetString(0),
                    EntityType = reader.GetString(1),
                    Name = reader.GetString(2),
                    MetadataJson = reader.IsDBNull(3) ? null : reader.GetString(3),
                    Source = reader.IsDBNull(4) ? null : reader.GetString(4),
                    CreatedUtc = DateTime.Parse(reader.GetString(5)).ToUniversalTime(),
                    UpdatedUtc = DateTime.Parse(reader.GetString(6)).ToUniversalTime()
                });
            }
            return result;
        }
    }

    internal readonly record struct RepoSearchRow(string Name, string? MetadataJson, string Source, int? LexicalHits = null);

    /// <summary>Same scoped order as the general entity reader. When supplied, the pure lexical matcher
    /// runs on the name before managed metadata/source strings are created. Semantic ranking requests every row.</summary>
    internal List<RepoSearchRow> ListRepoSearchRows(string entityType, string sourcePrefix,
        Func<string, int>? measureLexical = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT name, metadata_json, source
FROM context_entities WHERE +entity_type = $type AND " + ScopeRangeSql + " ORDER BY created_utc DESC;";
            command.Parameters.AddWithValue("$type", entityType);
            AddScopeRange(command, sourcePrefix);
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<RepoSearchRow>();
            while (reader.Read())
            {
                string name = reader.GetString(0);
                int? hits = measureLexical?.Invoke(name);
                if (hits is <= 0) continue;
                result.Add(new RepoSearchRow(name, reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2), hits));
            }
            return result;
        }
    }

    /// <summary>Gets one entity by its exact indexed source without loading the rest of its repository scope.</summary>
    internal ContextEntityDto? GetEntityBySource(string entityType, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT id, entity_type, name, metadata_json, source, created_utc, updated_utc
FROM context_entities WHERE +entity_type = $type AND source = $source ORDER BY created_utc DESC LIMIT 1;";
            command.Parameters.AddWithValue("$type", entityType);
            command.Parameters.AddWithValue("$source", source);
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            return new ContextEntityDto
            {
                Id = reader.GetString(0),
                EntityType = reader.GetString(1),
                Name = reader.GetString(2),
                MetadataJson = reader.IsDBNull(3) ? null : reader.GetString(3),
                Source = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedUtc = DateTime.Parse(reader.GetString(5)).ToUniversalTime(),
                UpdatedUtc = DateTime.Parse(reader.GetString(6)).ToUniversalTime()
            };
        }
    }

    internal List<ContextEntityDto> ListEntitiesBySource(string entityType, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT id, entity_type, name, metadata_json, source, created_utc, updated_utc
FROM context_entities WHERE +entity_type = $type AND source = $source ORDER BY created_utc DESC;";
            command.Parameters.AddWithValue("$type", entityType);
            command.Parameters.AddWithValue("$source", source);
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<ContextEntityDto>();
            while (reader.Read()) result.Add(ReadEntity(reader));
            return result;
        }
    }

    /// <summary>Returns only file records whose stored history differs from the supplied current Git evidence.</summary>
    internal List<ContextEntityDto> ListFilesWithHistoryMismatch(
        string sourcePrefix,
        IEnumerable<(string RelativePath, int CommitCount, long LastCommitUnix)> history)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using (SqliteCommand prepare = connection.CreateCommand())
            {
                prepare.CommandText = @"CREATE TEMP TABLE IF NOT EXISTS current_repo_git_history (
    source TEXT PRIMARY KEY,
    commit_count INTEGER NOT NULL,
    last_commit_unix INTEGER NOT NULL
);
DELETE FROM current_repo_git_history;";
                prepare.ExecuteNonQuery();
            }

            using (SqliteTransaction transaction = connection.BeginTransaction())
            {
                // Three bound values per entry, below SQLite's historical
                // 999-parameter limit; keep the existing staging transaction.
                const int batchSize = 128;
                var batch = new (string Source, int Commits, long Last)[batchSize];
                int count = 0;
                foreach ((string relativePath, int commitCount, long lastCommitUnix) in history)
                {
                    batch[count++] = (sourcePrefix + relativePath.Replace('\\', '/'),
                        Math.Max(0, commitCount), Math.Max(0L, lastCommitUnix));
                    if (count == batchSize) WriteBatch();
                }
                WriteBatch();
                transaction.Commit();

                void WriteBatch()
                {
                    if (count == 0) return;
                    using SqliteCommand insert = connection.CreateCommand();
                    insert.Transaction = transaction;
                    var values = new string[count];
                    for (int i = 0; i < count; i++)
                    {
                        string ordinal = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        values[i] = "($source" + ordinal + ",$commits" + ordinal + ",$last" + ordinal + "," + ordinal + ")";
                        insert.Parameters.AddWithValue("$source" + ordinal, batch[i].Source);
                        insert.Parameters.AddWithValue("$commits" + ordinal, batch[i].Commits);
                        insert.Parameters.AddWithValue("$last" + ordinal, batch[i].Last);
                    }
                    // Ordered input is significant for normalized duplicates:
                    // INSERT OR REPLACE must keep the original last observation.
                    insert.CommandText = @"INSERT OR REPLACE INTO current_repo_git_history(source, commit_count, last_commit_unix)
SELECT column1, column2, column3 FROM (VALUES " + string.Join(",", values) + ") ORDER BY column4;";
                    insert.ExecuteNonQuery();
                    count = 0;
                }
            }

            using SqliteCommand query = connection.CreateCommand();
            string storedCommitCount = "CASE WHEN json_valid(f.metadata_json) THEN CASE WHEN json_type(f.metadata_json, '$.gitCommitCount') = 'integer' THEN json_extract(f.metadata_json, '$.gitCommitCount') ELSE 0 END ELSE 0 END";
            string storedLastCommit = "CASE WHEN json_valid(f.metadata_json) THEN CASE WHEN json_type(f.metadata_json, '$.gitLastCommitUnix') = 'integer' THEN json_extract(f.metadata_json, '$.gitLastCommitUnix') ELSE 0 END ELSE 0 END";
            query.CommandText = @"SELECT f.id, f.entity_type, f.name, f.metadata_json, f.source, f.created_utc, f.updated_utc
FROM context_entities f
LEFT JOIN current_repo_git_history h ON h.source = f.source
WHERE +f.entity_type = 'file' AND " + ScopeRangeSql.Replace("source", "f.source", StringComparison.Ordinal) + @"
AND ((" + storedCommitCount + @") <> COALESCE(h.commit_count, 0)
OR (" + storedLastCommit + @") <> COALESCE(h.last_commit_unix, 0));";
            AddScopeRange(query, sourcePrefix);
            using SqliteDataReader reader = query.ExecuteReader();
            var result = new List<ContextEntityDto>();
            while (reader.Read()) result.Add(ReadEntity(reader));
            return result;
        }
    }

    /// <summary>Loads only file entities for the requested paths in one repository scope.</summary>
    internal List<ContextEntityDto> ListFileEntitiesByRelativePaths(string sourcePrefix, IEnumerable<string> relativePaths)
    {
        string[] sources = relativePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => sourcePrefix + path.Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var result = new List<ContextEntityDto>();
        if (sources.Length == 0) return result;
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            for (int offset = 0; offset < sources.Length; offset += 800)
            {
                string[] batch = sources.Skip(offset).Take(800).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] parameters = batch.Select((_, index) => "$s" + index).ToArray();
                command.CommandText = @"SELECT id, entity_type, name, metadata_json, source, created_utc, updated_utc
FROM context_entities WHERE +entity_type = 'file' AND source IN (" + string.Join(",", parameters) + ");";
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) result.Add(ReadEntity(reader));
            }
        }
        return result;
    }

    internal List<string> ListFilePathsByRelativePaths(string sourcePrefix, IEnumerable<string> relativePaths)
    {
        string[] sources = relativePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => sourcePrefix + path.Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var result = new List<string>();
        if (sources.Length == 0) return result;
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            for (int offset = 0; offset < sources.Length; offset += 800)
            {
                string[] batch = sources.Skip(offset).Take(800).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] parameters = batch.Select((_, index) => "$s" + index).ToArray();
                command.CommandText = @"SELECT name FROM context_entities WHERE +entity_type = 'file' AND source IN (" + string.Join(",", parameters) + ");";
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) result.Add(reader.GetString(0));
            }
        }
        return result;
    }

    internal List<string> ListFilePathsByName(string sourcePrefix, string fileName, int limit = 2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT name FROM context_entities
WHERE +entity_type = 'file' AND " + ScopeRangeSql + @"
AND length(name) >= length($name)
AND lower(substr(name, length(name) - length($name) + 1)) = lower($name)
AND (length(name) = length($name) OR substr(name, length(name) - length($name), 1) = '/')
LIMIT $limit;";
            AddScopeRange(command, sourcePrefix);
            command.Parameters.AddWithValue("$name", fileName);
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2));
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<string>();
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    internal List<string> ListJvmFilePathsByLeaf(string scope, string leaf, string extension)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT name FROM context_entities
WHERE +entity_type='file' AND " + ScopeRangeSql + @"
AND length(name) >= $length
AND substr(name,length(name)-$length+1,length($leaf)) = $leaf COLLATE BINARY
AND lower(substr(name,-length($extension))) = $extension
AND (length(name)=$length OR substr(name,length(name)-$length,1)='/')
LIMIT $limit;";
            AddScopeRange(command, scope);
            command.Parameters.AddWithValue("$leaf", leaf);
            command.Parameters.AddWithValue("$extension", extension);
            command.Parameters.AddWithValue("$length", leaf.Length + extension.Length);
            command.Parameters.AddWithValue("$limit", JvmDirectImportEvidence.MaximumLeafCandidates + 1);
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<string>();
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    internal bool IsCurrentTopologyFile(string source, string entityId)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT 1 FROM repo_topology_inputs WHERE source=$source AND entity_id=$id;";
            command.Parameters.AddWithValue("$source", source);
            command.Parameters.AddWithValue("$id", entityId);
            return command.ExecuteScalar() is not null;
        }
    }

    internal List<ContextEntityDto> ListSymbolCandidatesByName(string sourcePrefix, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT id, entity_type, name, metadata_json, source, created_utc, updated_utc
FROM context_entities WHERE entity_type = 'symbol' AND " + ScopeRangeSql + @"
AND name = $name COLLATE NOCASE" + CallCandidateFilterSql + " LIMIT 2;";
            AddScopeRange(command, sourcePrefix);
            command.Parameters.AddWithValue("$name", name);
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<ContextEntityDto>();
            while (reader.Read()) result.Add(ReadEntity(reader));
            return result;
        }
    }

    /// <summary>
    /// Returns the names that can still change a CALLS edge when the files in <paramref name="excludedSources"/>
    /// change: a name has an edge only while it has exactly one symbol, so a name with two or more symbols
    /// outside the changed files is ambiguous before and after and is skipped. Each probe reads at most
    /// excludedSources.Count + 2 rows, independent of repository size.
    /// </summary>
    internal List<string> FilterNamesStillResolvable(string sourcePrefix, IEnumerable<string> names, IReadOnlySet<string> excludedSources)
    {
        var result = new List<string>();
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            foreach (string name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = @"SELECT source FROM context_entities WHERE entity_type = 'symbol' AND " + ScopeRangeSql + @"
AND name = $name COLLATE NOCASE" + CallCandidateFilterSql + " LIMIT " + (excludedSources.Count + 2) + ";";
                AddScopeRange(command, sourcePrefix);
                command.Parameters.AddWithValue("$name", name);
                int outside = 0;
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) if (!excludedSources.Contains(reader.GetString(0))) outside++;
                if (outside <= 1) result.Add(name);
            }
        }
        return result;
    }

    internal int CountFilesMissingTopologyInputs(string sourcePrefix)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT COUNT(*) FROM context_entities f
WHERE +f.entity_type = 'file' AND " + ScopeRangeSql + @"
AND NOT EXISTS (SELECT 1 FROM repo_topology_inputs t WHERE t.source = f.source AND t.entity_id = f.id);";
            AddScopeRange(command, sourcePrefix);
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    internal List<TopologyInputRow> ListTopologyInputsByRelativePaths(string sourcePrefix, IEnumerable<string> relativePaths)
    {
        string[] sources = relativePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => sourcePrefix + path.Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var result = new List<TopologyInputRow>();
        if (sources.Length == 0) return result;
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            for (int offset = 0; offset < sources.Length; offset += 800)
            {
                string[] batch = sources.Skip(offset).Take(800).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] parameters = batch.Select((_, index) => "$s" + index).ToArray();
                command.CommandText = "SELECT source, entity_id, imports_json, calls_json FROM repo_topology_inputs WHERE source IN ("
                    + string.Join(",", parameters) + ");";
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) result.Add(new TopologyInputRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }
        return result;
    }

    internal List<string> FindTopologyCallReferrers(string sourcePrefix, IEnumerable<string> callNames)
    {
        string[] names = callNames.Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (names.Length == 0) return result.ToList();
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            for (int offset = 0; offset < names.Length; offset += 800)
            {
                string[] batch = names.Skip(offset).Take(800).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] parameters = batch.Select((_, index) => "$n" + index).ToArray();
                command.CommandText = "SELECT DISTINCT source FROM repo_topology_call_refs WHERE " + ScopeRangeSql
                    + " AND call_name COLLATE NOCASE IN (" + string.Join(",", parameters) + ");";
                AddScopeRange(command, sourcePrefix);
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) result.Add(reader.GetString(0));
            }
        }
        return result.ToList();
    }

    internal List<TopologyImportReferrer> FindTopologyImportReferrers(string sourcePrefix, IEnumerable<string> tokens)
    {
        string[] values = tokens.Where(token => !string.IsNullOrWhiteSpace(token))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new HashSet<TopologyImportReferrer>();
        if (values.Length == 0) return result.ToList();
        var matcher = CreateLargeImportReferrerMatcher(values);
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            if (matcher is not null)
            {
                connection.CreateFunction<string, int>("parux_topology_import_batch", matcher, isDeterministic: true);
                // SQLite instr() can see beyond an embedded NUL whereas a
                // managed function argument may be marshalled only to that
                // boundary. Sort a detected NUL before any ordinary match and
                // use the literal SQL path for the entire scope in that case.
                const string match = "CASE WHEN instr(CAST(import_spec AS BLOB), X'00') > 0 THEN -2 "
                    + "ELSE parux_topology_import_batch(lower(import_spec)) END";
                using SqliteCommand command = connection.CreateCommand();
                // One scoped pass. Accepted rows sort by their earliest legacy
                // batch then by the same binary source/spec key as that query.
                command.CommandText = "SELECT source, import_spec, " + match + " AS matched_batch "
                    + "FROM repo_topology_import_refs WHERE " + ScopeRangeSql + " AND " + match + " <> -1 "
                    + "ORDER BY matched_batch, source COLLATE BINARY, import_spec COLLATE BINARY;";
                AddScopeRange(command, sourcePrefix);
                using SqliteDataReader reader = command.ExecuteReader();
                var matched = new List<TopologyImportReferrer>();
                if (!reader.Read()) return matched;
                if (reader.GetInt32(2) >= 0)
                {
                    do { matched.Add(new TopologyImportReferrer(reader.GetString(0), reader.GetString(1))); }
                    while (reader.Read());
                    return matched;
                }
            }

            for (int offset = 0; offset < values.Length; offset += ImportReferrerBatchSize)
            {
                string[] batch = values.Skip(offset).Take(ImportReferrerBatchSize).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] parameters = batch.Select((_, index) => "$t" + index).ToArray();
                command.CommandText = "SELECT DISTINCT source, import_spec FROM repo_topology_import_refs WHERE " + ScopeRangeSql + " AND ("
                    + string.Join(" OR ", parameters.Select(parameter => "instr(lower(import_spec), lower(" + parameter + ")) > 0"))
                    + ");";
                AddScopeRange(command, sourcePrefix);
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(parameters[index], batch[index]);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) result.Add(new TopologyImportReferrer(reader.GetString(0), reader.GetString(1)));
            }
        }
        return result.ToList();
    }

    private const int ImportReferrerBatchSize = 200;

    // SQLite's built-in lower() only case-folds ASCII. Use that same lowered
    // input, and admit only printable ASCII terms whose invariant lower is
    // identical. All other terms retain the original SQLite comparison.
    private static Func<string, int>? CreateLargeImportReferrerMatcher(string[] values)
    {
        if (values.Length <= ImportReferrerBatchSize || values.Length > 4096) return null;
        int chars = 0;
        foreach (string value in values)
        {
            if (value.Length > 256 || (chars += value.Length) > 65536) return null;
            foreach (char character in value)
                if (character is < ' ' or > '~') return null;
        }

        string[] lowered = values.Select(value => value.ToLowerInvariant()).ToArray();
        var all = SearchValues.Create(lowered, StringComparison.Ordinal);
        SearchValues<string>[] batches = lowered.Chunk(ImportReferrerBatchSize)
            .Select(batch => SearchValues.Create(batch, StringComparison.Ordinal)).ToArray();
        return value =>
        {
            ReadOnlySpan<char> text = value.AsSpan();
            if (!text.ContainsAny(all)) return -1;
            for (int batch = 0; batch < batches.Length; batch++)
                if (text.ContainsAny(batches[batch])) return batch;
            return -1;
        };
    }

    internal sealed record TopologyImportReferrer(string Source, string ImportSpec);

    internal List<string> ListTopologyNeighborSources(string sourcePrefix, IEnumerable<string> entityIds, IReadOnlyCollection<string> relationTypes)
    {
        string[] ids = entityIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Length == 0 || relationTypes.Count == 0) return result.ToList();
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            for (int offset = 0; offset < ids.Length; offset += 400)
            {
                string[] batch = ids.Skip(offset).Take(400).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] entityParameters = batch.Select((_, index) => "$e" + index).ToArray();
                string[] typeParameters = relationTypes.Select((_, index) => "$r" + index).ToArray();
                string fromIn = string.Join(",", entityParameters);
                command.CommandText = @"SELECT DISTINCT CASE WHEN r.from_entity_id IN (" + fromIn + @") THEN t.source ELSE f.source END
FROM context_relations r
JOIN context_entities f ON f.id = r.from_entity_id
JOIN context_entities t ON t.id = r.to_entity_id
WHERE r.relation_type IN (" + string.Join(",", typeParameters) + @")
AND (r.from_entity_id IN (" + fromIn + ") OR r.to_entity_id IN (" + fromIn + @"))
AND ((r.from_entity_id IN (" + fromIn + ") AND " + ScopeRangeSql.Replace("source", "t.source", StringComparison.Ordinal)
                    + ") OR (r.to_entity_id IN (" + fromIn + ") AND " + ScopeRangeSql.Replace("source", "f.source", StringComparison.Ordinal) + "));";
                AddScopeRange(command, sourcePrefix);
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(entityParameters[index], batch[index]);
                for (int index = 0; index < relationTypes.Count; index++) command.Parameters.AddWithValue(typeParameters[index], relationTypes.ElementAt(index));
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) if (!reader.IsDBNull(0)) result.Add(reader.GetString(0));
            }
        }
        return result.ToList();
    }

    internal List<ScopedRelation> ListFileRelationsByFromEntityIds(string sourcePrefix, IEnumerable<string> entityIds, IReadOnlyCollection<string> relationTypes)
    {
        string[] ids = entityIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var result = new List<ScopedRelation>();
        if (ids.Length == 0 || relationTypes.Count == 0) return result;
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            for (int offset = 0; offset < ids.Length; offset += 800)
            {
                string[] batch = ids.Skip(offset).Take(800).ToArray();
                using SqliteCommand command = connection.CreateCommand();
                string[] entityParameters = batch.Select((_, index) => "$e" + index).ToArray();
                string[] typeParameters = relationTypes.Select((_, index) => "$r" + index).ToArray();
                command.CommandText = "SELECT id, from_entity_id, relation_type, to_entity_id FROM context_relations WHERE source = $scope AND from_entity_id IN ("
                    + string.Join(",", entityParameters) + ") AND relation_type IN (" + string.Join(",", typeParameters) + ");";
                command.Parameters.AddWithValue("$scope", sourcePrefix);
                for (int index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(entityParameters[index], batch[index]);
                for (int index = 0; index < relationTypes.Count; index++) command.Parameters.AddWithValue(typeParameters[index], relationTypes.ElementAt(index));
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read()) result.Add(new ScopedRelation(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }
        return result;
    }

    private static ContextEntityDto ReadEntity(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        EntityType = reader.GetString(1),
        Name = reader.GetString(2),
        MetadataJson = reader.IsDBNull(3) ? null : reader.GetString(3),
        Source = reader.IsDBNull(4) ? null : reader.GetString(4),
        CreatedUtc = DateTime.Parse(reader.GetString(5)).ToUniversalTime(),
        UpdatedUtc = DateTime.Parse(reader.GetString(6)).ToUniversalTime()
    };

    /// <summary>Distinct "&lt;prefix&gt;&lt;key&gt;::" scopes of file entities under a source prefix such as "repo-index:".</summary>
    internal List<string> ListSourceScopes(string scopePrefix, string separator)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"SELECT DISTINCT substr(source, 1, instr(substr(source, length($lo) + 1), $sep) + length($lo) + length($sep) - 1)
FROM context_entities WHERE +entity_type = 'file' AND " + ScopeRangeSql + ";";
            AddScopeRange(command, scopePrefix);
            command.Parameters.AddWithValue("$sep", separator);
            using SqliteDataReader reader = command.ExecuteReader();
            var scopes = new List<string>();
            while (reader.Read())
                if (!reader.IsDBNull(0)) scopes.Add(reader.GetString(0));
            return scopes.Where(scope => scope.EndsWith(separator, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Resolution-independent per-file topology inputs (raw import specifiers, call identifiers) as JSON arrays.</summary>
    internal sealed record TopologyInputs(string ImportsJson, string CallsJson);
    internal sealed record TopologyInputRow(string Source, string EntityId, string ImportsJson, string CallsJson);

    private static void UpsertTopologyInputRow(
        SqliteConnection connection, SqliteTransaction transaction, string source, string entityId, TopologyInputs inputs)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"INSERT OR REPLACE INTO repo_topology_inputs(source, entity_id, imports_json, calls_json)
VALUES ($source, $entity, $imports, $calls);";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$entity", entityId);
        command.Parameters.AddWithValue("$imports", inputs.ImportsJson);
        command.Parameters.AddWithValue("$calls", inputs.CallsJson);
        command.ExecuteNonQuery();
    }

    /// <summary>Streams stored topology inputs of one source scope via the primary-key range (no materialization).</summary>
    internal IEnumerable<TopologyInputRow> EnumerateTopologyInputs(string sourcePrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT source, entity_id, imports_json, calls_json FROM repo_topology_inputs WHERE " + ScopeRangeSql + ";";
        AddScopeRange(command, sourcePrefix);
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            yield return new TopologyInputRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    internal void UpsertTopologyInputs(IReadOnlyCollection<(string Source, string EntityId, TopologyInputs Inputs)> rows)
    {
        if (rows.Count == 0) return;
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            if (!IsIsolatedRepoStage)
                RefuseWitnessedTopologyInputs(connection, transaction, rows);
            foreach ((string source, string entityId, TopologyInputs inputs) in rows)
                UpsertTopologyInputRow(connection, transaction, source, entityId, inputs);
            transaction.Commit();
        }
    }

    internal sealed record ScopedRelation(string Id, string FromEntityId, string RelationType, string ToEntityId);

    /// <summary>
    /// Relations of the given types whose origin is a file entity in the source scope. Uses the
    /// indexed source range plus the from_entity_id index (never a full relation-table scan), so the
    /// incremental topology pass can diff desired edges against the stored ones for one repository.
    /// </summary>
    internal List<ScopedRelation> ListFileRelationsByScope(string sourcePrefix, IReadOnlyCollection<string> relationTypes,
        bool ownSourceOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePrefix);
        ArgumentNullException.ThrowIfNull(relationTypes);
        var result = new List<ScopedRelation>();
        if (relationTypes.Count == 0) return result;
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            string[] names = relationTypes.Select((_, i) => "$t" + i).ToArray();
            command.CommandText = @"SELECT id, from_entity_id, relation_type, to_entity_id FROM context_relations
WHERE relation_type IN (" + string.Join(",", names) + @")
AND from_entity_id IN (SELECT id FROM context_entities WHERE +entity_type = 'file' AND " + ScopeRangeSql + ")"
                + (ownSourceOnly ? " AND source = $relationScope" : string.Empty) + ";";
            if (ownSourceOnly) command.Parameters.AddWithValue("$relationScope", sourcePrefix);
            int index = 0;
            foreach (string type in relationTypes) command.Parameters.AddWithValue(names[index++], type);
            AddScopeRange(command, sourcePrefix);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
                result.Add(new ScopedRelation(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        return result;
    }

    internal sealed record VerifiedTopologyRefresh(string Scope, string Source, string RelativePath, string FileEntityId,
        string Sha256, TopologyInputs Inputs, IReadOnlySet<string> DependencyTargets);

    internal void RefreshVerifiedImportTopology(VerifiedTopologyRefresh refresh, CancellationToken ct) =>
        ApplyRelationDelta([], [], refresh, ct);

    internal void ApplyRelationDelta(
        IReadOnlyCollection<string> deleteRelationIds,
        IReadOnlyCollection<CreateContextRelationRequest> creates) =>
        ApplyRelationDelta(deleteRelationIds, creates, null, default);

    /// <summary>
    /// Applies a relation delta atomically: stale relations are deleted and missing ones inserted in a
    /// single transaction, so a crash or cancellation leaves either the old or the new edge set.
    /// Endpoints that no longer exist are skipped rather than failing the whole batch.
    /// </summary>
    private void ApplyRelationDelta(
        IReadOnlyCollection<string> deleteRelationIds,
        IReadOnlyCollection<CreateContextRelationRequest> creates,
        VerifiedTopologyRefresh? verifiedRefresh, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deleteRelationIds);
        ArgumentNullException.ThrowIfNull(creates);
        ct.ThrowIfCancellationRequested();
        if (deleteRelationIds.Count == 0 && creates.Count == 0 && verifiedRefresh == null) return;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            if (IsIsolatedRepoStage)
            {
                if (deleteRelationIds.Count != 0 || verifiedRefresh != null)
                    throw new InvalidDataException("A private repository stage cannot replace topology.");
                AppendStageTopology(connection, transaction, creates);
                transaction.Commit();
                return;
            }
            if (verifiedRefresh is { } refresh)
            {
                RefuseWitnessedLegacyFileMutation(connection, transaction, refresh.Source, ct);
                using (SqliteCommand check = connection.CreateCommand())
                {
                    check.Transaction = transaction;
                    check.CommandText = @"SELECT id, name, CASE WHEN json_valid(metadata_json)
 THEN json_extract(metadata_json,'$.contentHash') END
FROM context_entities WHERE entity_type='file' AND source=$source;";
                    check.Parameters.AddWithValue("$source", refresh.Source);
                    using var reader = check.ExecuteReader();
                    if (!reader.Read() || reader.GetString(0) != refresh.FileEntityId
                        || reader.GetString(1) != refresh.RelativePath || reader.IsDBNull(2)
                        || !string.Equals(reader.GetString(2), refresh.Sha256, StringComparison.OrdinalIgnoreCase)
                        || reader.Read())
                        throw new IOException("Repository topology no longer matches the verified file projection.");
                }
                ct.ThrowIfCancellationRequested();
                UpsertTopologyInputRow(connection, transaction, refresh.Source, refresh.FileEntityId, refresh.Inputs);
                var remaining = refresh.DependencyTargets.ToHashSet(StringComparer.Ordinal);
                var stale = new List<string>();
                using (SqliteCommand owned = connection.CreateCommand())
                {
                    owned.Transaction = transaction;
                    owned.CommandText = @"SELECT id, to_entity_id FROM context_relations
WHERE from_entity_id=$from AND source=$scope AND relation_type='DEPENDS_ON' ORDER BY id;";
                    owned.Parameters.AddWithValue("$from", refresh.FileEntityId);
                    owned.Parameters.AddWithValue("$scope", refresh.Scope);
                    using var reader = owned.ExecuteReader();
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!remaining.Remove(reader.GetString(1))) stale.Add(reader.GetString(0));
                    }
                }
                deleteRelationIds = stale;
                creates = remaining.Select(target => new CreateContextRelationRequest
                {
                    FromEntityId = refresh.FileEntityId, ToEntityId = target, Source = refresh.Scope,
                    RelationType = "DEPENDS_ON", MetadataJson = "{\"heuristic\":\"resolved-local-import\"}"
                }).ToArray();
            }
            RefuseWitnessedTopologyDelta(connection, transaction, deleteRelationIds, creates);
            using (SqliteCommand delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM context_relations WHERE id = $id;";
                SqliteParameter id = delete.Parameters.Add("$id", SqliteType.Text);
                foreach (string relationId in deleteRelationIds)
                {
                    ct.ThrowIfCancellationRequested();
                    id.Value = relationId;
                    delete.ExecuteNonQuery();
                }
            }

            using (SqliteCommand insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = @"INSERT INTO context_relations
(id, from_entity_id, relation_type, to_entity_id, metadata_json, source, created_utc)
SELECT $id, $from, $type, $to, $metadata, $source, $created
WHERE EXISTS (SELECT 1 FROM context_entities WHERE id = $from)
  AND EXISTS (SELECT 1 FROM context_entities WHERE id = $to);";
                SqliteParameter id = insert.Parameters.Add("$id", SqliteType.Text);
                SqliteParameter from = insert.Parameters.Add("$from", SqliteType.Text);
                SqliteParameter type = insert.Parameters.Add("$type", SqliteType.Text);
                SqliteParameter to = insert.Parameters.Add("$to", SqliteType.Text);
                SqliteParameter metadata = insert.Parameters.Add("$metadata", SqliteType.Text);
                SqliteParameter source = insert.Parameters.Add("$source", SqliteType.Text);
                SqliteParameter created = insert.Parameters.Add("$created", SqliteType.Text);
                string now = DateTime.UtcNow.ToString("O");
                foreach (CreateContextRelationRequest request in creates)
                {
                    ct.ThrowIfCancellationRequested();
                    id.Value = Guid.NewGuid().ToString("N");
                    from.Value = request.FromEntityId;
                    type.Value = request.RelationType;
                    to.Value = request.ToEntityId;
                    metadata.Value = (object?)request.MetadataJson ?? DBNull.Value;
                    source.Value = (object?)request.Source ?? DBNull.Value;
                    created.Value = now;
                    if (insert.ExecuteNonQuery() != 1 && verifiedRefresh != null)
                        throw new IOException("Repository dependency endpoint no longer matches the verified topology.");
                }
            }

            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }
    }

    // The revision belongs to this private store from construction; no stale external
    // capability or live membership is adopted. Each relation and its proof commit together.
    private void AppendStageTopology(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyCollection<CreateContextRelationRequest> creates)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = @"INSERT INTO context_relations
(id, from_entity_id, relation_type, to_entity_id, metadata_json, source, created_utc)
SELECT $id, $from, $type, $to, $metadata, $scope, $created
WHERE EXISTS (
    SELECT 1 FROM stage_repo_membership m JOIN context_entities e ON e.id = m.member_id
    WHERE m.scope = $scope AND m.revision = $revision AND m.member_id = $from AND m.kind = 'file'
      AND e.entity_type = m.kind AND e.source = m.source
      AND substr(m.source, 1, length($scope)) = $scope AND length(m.source) > length($scope))
AND EXISTS (
    SELECT 1 FROM stage_repo_membership m JOIN context_entities e ON e.id = m.member_id
    JOIN stage_repo_membership origin ON origin.member_id = $from AND origin.kind = 'file'
        AND origin.scope = m.scope AND origin.revision = m.revision
    WHERE m.scope = $scope AND m.revision = $revision AND m.member_id = $to AND m.kind = $toKind
      AND e.entity_type = m.kind AND e.source = m.source AND m.source <> origin.source
      AND substr(m.source, 1, length($scope)) = $scope AND length(m.source) > length($scope));";
        var id = insert.Parameters.Add("$id", SqliteType.Text);
        var from = insert.Parameters.Add("$from", SqliteType.Text);
        var to = insert.Parameters.Add("$to", SqliteType.Text);
        var type = insert.Parameters.Add("$type", SqliteType.Text);
        var toKind = insert.Parameters.Add("$toKind", SqliteType.Text);
        var metadata = insert.Parameters.Add("$metadata", SqliteType.Text);
        insert.Parameters.AddWithValue("$scope", _stageScope!);
        insert.Parameters.AddWithValue("$revision", _stageRevision!);
        insert.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
        foreach (var edge in creates)
        {
            if (!string.Equals(edge.Source, _stageScope, StringComparison.Ordinal) ||
                edge.RelationType is not ("TESTS" or "DEPENDS_ON" or "CALLS") ||
                !Guid.TryParseExact(edge.FromEntityId, "N", out _) || !Guid.TryParseExact(edge.ToEntityId, "N", out _))
                throw new InvalidDataException("A staged topology edge must use exact scope, type and endpoint IDs.");

            string relationId = Guid.NewGuid().ToString("N");
            id.Value = relationId;
            from.Value = edge.FromEntityId;
            to.Value = edge.ToEntityId;
            type.Value = edge.RelationType;
            toKind.Value = edge.RelationType == "CALLS" ? "symbol" : "file";
            metadata.Value = (object?)edge.MetadataJson ?? DBNull.Value;
            if (insert.ExecuteNonQuery() != 1)
                throw new InvalidDataException("A staged topology edge has no exact revision endpoint proof.");
            RecordStageMembership(connection, transaction, edge.RelationType, relationId, _stageScope!,
                edge.FromEntityId, edge.ToEntityId);
        }
    }

    private static void DeleteSourceEntitiesInternal(SqliteConnection connection, SqliteTransaction transaction, string source)
    {
        using (SqliteCommand deleteRelations = connection.CreateCommand())
        {
            deleteRelations.Transaction = transaction;
            deleteRelations.CommandText = @"DELETE FROM context_relations
WHERE from_entity_id IN (SELECT id FROM context_entities WHERE +entity_type IN ('file','symbol') AND source = $source);
DELETE FROM context_relations
WHERE to_entity_id IN (SELECT id FROM context_entities WHERE +entity_type IN ('file','symbol') AND source = $source);";
            deleteRelations.Parameters.AddWithValue("$source", source);
            deleteRelations.ExecuteNonQuery();
        }

        using (SqliteCommand deleteInputs = connection.CreateCommand())
        {
            deleteInputs.Transaction = transaction;
            deleteInputs.CommandText = "DELETE FROM repo_topology_inputs WHERE source = $source;";
            deleteInputs.Parameters.AddWithValue("$source", source);
            deleteInputs.ExecuteNonQuery();
        }

        using (SqliteCommand deleteEntities = connection.CreateCommand())
        {
            deleteEntities.Transaction = transaction;
            deleteEntities.CommandText = "DELETE FROM context_entities WHERE +entity_type IN ('file','symbol') AND source = $source;";
            deleteEntities.Parameters.AddWithValue("$source", source);
            deleteEntities.ExecuteNonQuery();
        }
    }

    public ContextEntityDto? GetEntity(string id)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            return GetEntityInternal(connection, id);
        }
    }

    public List<ContextEntityDto> ListEntities(string? entityType = null)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = entityType == null
                ? "SELECT id FROM context_entities ORDER BY created_utc DESC;"
                : "SELECT id FROM context_entities WHERE entity_type = $type ORDER BY created_utc DESC;";
            if (entityType != null) command.Parameters.AddWithValue("$type", entityType);
            using SqliteDataReader reader = command.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            reader.Close();
            return ids.Select(id => GetEntityInternal(connection, id)!).ToList();
        }
    }

    /// <summary>Finds entities whose name appears in free text (e.g. a chat message) - the
    /// primitive that resolves a user's message into candidate entity ids before
    /// <see cref="GetNeighborhood"/> can run. Deliberately simple, case-insensitive whole-name
    /// matching over what is expected to stay a small, local, single-user graph - scans
    /// in-memory rather than adding a new SQL shape, matching this store's "no heavyweight
    /// machinery" convention. Longer name matches are preferred first (more specific).</summary>
    public List<ContextEntityDto> FindEntitiesMentionedIn(string text, int maxResults = 3)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<ContextEntityDto>();
        return ListEntities()
            .Where(e => !string.IsNullOrWhiteSpace(e.Name) && ContainsWholeName(text, e.Name))
            .OrderByDescending(e => e.Name.Length)
            .Take(maxResults)
            .ToList();
    }

    private static bool ContainsWholeName(string text, string name)
    {
        for (int start = 0; start <= text.Length - name.Length; start++)
        {
            if (string.Compare(text, start, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0)
                continue;
            bool leftBoundary = start == 0 || !IsNameCharacter(text[start - 1]);
            int end = start + name.Length;
            bool rightBoundary = end == text.Length || !IsNameCharacter(text[end]);
            if (leftBoundary && rightBoundary) return true;
        }
        return false;
    }

    private static bool IsNameCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

    /// <summary>Deletes an entity and every relation touching it (explicit cleanup, not relying
    /// solely on the FK cascade, since Microsoft.Data.Sqlite requires "PRAGMA foreign_keys=ON"
    /// per-connection to actually enforce cascade behavior and this store doesn't set that -
    /// simpler and more obviously correct to just delete relations directly).</summary>
    public bool DeleteEntity(string id)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            using (SqliteCommand deleteRelations = connection.CreateCommand())
            {
                deleteRelations.Transaction = transaction;
                deleteRelations.CommandText = "DELETE FROM context_relations WHERE from_entity_id = $id; DELETE FROM context_relations WHERE to_entity_id = $id;";
                deleteRelations.Parameters.AddWithValue("$id", id);
                deleteRelations.ExecuteNonQuery();
            }

            int affected;
            using (SqliteCommand deleteEntity = connection.CreateCommand())
            {
                deleteEntity.Transaction = transaction;
                deleteEntity.CommandText = "DELETE FROM context_entities WHERE id = $id;";
                deleteEntity.Parameters.AddWithValue("$id", id);
                affected = deleteEntity.ExecuteNonQuery();
            }

            transaction.Commit();
            return affected > 0;
        }
    }

    public ContextRelationDto CreateRelation(CreateContextRelationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RelationType)) throw new InvalidDataException("A relation type is required.");

        lock (_gate)
        {
            using SqliteConnection connection = Open();
            if (GetEntityInternal(connection, request.FromEntityId) == null)
                throw new InvalidDataException("fromEntityId does not reference an existing entity.");
            if (GetEntityInternal(connection, request.ToEntityId) == null)
                throw new InvalidDataException("toEntityId does not reference an existing entity.");

            var dto = new ContextRelationDto
            {
                Id = Guid.NewGuid().ToString("N"),
                FromEntityId = request.FromEntityId,
                RelationType = request.RelationType,
                ToEntityId = request.ToEntityId,
                MetadataJson = request.MetadataJson,
                Source = request.Source,
                CreatedUtc = DateTime.UtcNow
            };

            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"INSERT INTO context_relations
(id, from_entity_id, relation_type, to_entity_id, metadata_json, source, created_utc)
VALUES ($id, $from, $type, $to, $metadata, $source, $created);";
            command.Parameters.AddWithValue("$id", dto.Id);
            command.Parameters.AddWithValue("$from", dto.FromEntityId);
            command.Parameters.AddWithValue("$type", dto.RelationType);
            command.Parameters.AddWithValue("$to", dto.ToEntityId);
            command.Parameters.AddWithValue("$metadata", (object?)dto.MetadataJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$source", (object?)dto.Source ?? DBNull.Value);
            command.Parameters.AddWithValue("$created", dto.CreatedUtc.ToString("O"));
            command.ExecuteNonQuery();
            return dto;
        }
    }

    public bool DeleteRelation(string id)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM context_relations WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Real retrieval primitive (directive section 43): a small, explainable slice
    /// around one entity - its direct relations both directions plus the entities on the other
    /// end of each - never the whole graph. Multi-hop callers use <see cref="Traverse"/>, which
    /// remains bounded independently by depth and entity count.</summary>
    public ContextNeighborhoodResponse? GetNeighborhood(string entityId)
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            ContextEntityDto? center = GetEntityInternal(connection, entityId);
            if (center == null) return null;

            List<ContextRelationDto> outgoing = QueryRelations(connection, "from_entity_id", entityId);
            List<ContextRelationDto> incoming = QueryRelations(connection, "to_entity_id", entityId);

            var neighborIds = outgoing.Select(r => r.ToEntityId)
                .Concat(incoming.Select(r => r.FromEntityId))
                .Distinct()
                .ToList();
            List<ContextEntityDto> neighbors = neighborIds
                .Select(id => GetEntityInternal(connection, id))
                .Where(e => e != null)
                .Select(e => e!)
                .ToList();

            return new ContextNeighborhoodResponse
            {
                Center = center,
                OutgoingRelations = outgoing,
                IncomingRelations = incoming,
                NeighborEntities = neighbors
            };
        }
    }

    /// <summary>
    /// Breadth-first multi-hop retrieval with hard Core-owned limits. Distances are shortest-hop
    /// distances from the center. Once maxEntities is reached the traversal stops admitting unseen
    /// nodes and marks the response truncated; it never silently turns the cap into an unbounded
    /// relation dump.
    /// </summary>
    public ContextTraversalResponse? Traverse(string entityId, int maxDepth = 2, int maxEntities = 64)
    {
        if (string.IsNullOrWhiteSpace(entityId)) throw new InvalidDataException("entityId is required.");
        if (maxDepth is < 1 or > MaximumTraversalDepth)
            throw new InvalidDataException("Context Graph traversal depth must be between 1 and " + MaximumTraversalDepth + ".");
        if (maxEntities is < 2 or > MaximumTraversalEntities)
            throw new InvalidDataException("Context Graph traversal maxEntities must be between 2 and " + MaximumTraversalEntities + ".");

        lock (_gate)
        {
            using SqliteConnection connection = Open();
            ContextEntityDto? center = GetEntityInternal(connection, entityId.Trim());
            if (center == null) return null;

            var entities = new Dictionary<string, ContextEntityDto>(StringComparer.Ordinal)
            {
                [center.Id] = center
            };
            var depths = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [center.Id] = 0
            };
            var relations = new Dictionary<string, ContextRelationDto>(StringComparer.Ordinal);
            var queue = new Queue<(string EntityId, int Depth)>();
            queue.Enqueue((center.Id, 0));
            bool truncated = false;

            while (queue.Count > 0)
            {
                (string currentId, int depth) = queue.Dequeue();
                if (depth >= maxDepth) continue;

                IEnumerable<ContextRelationDto> touching = QueryRelations(connection, "from_entity_id", currentId)
                    .Concat(QueryRelations(connection, "to_entity_id", currentId))
                    .OrderBy(relation => relation.CreatedUtc)
                    .ThenBy(relation => relation.Id, StringComparer.Ordinal);

                foreach (ContextRelationDto relation in touching)
                {
                    string neighborId = string.Equals(relation.FromEntityId, currentId, StringComparison.Ordinal)
                        ? relation.ToEntityId
                        : relation.FromEntityId;

                    if (!entities.ContainsKey(neighborId))
                    {
                        if (entities.Count >= maxEntities)
                        {
                            truncated = true;
                            continue;
                        }

                        ContextEntityDto? neighbor = GetEntityInternal(connection, neighborId);
                        if (neighbor == null) continue;
                        entities[neighbor.Id] = neighbor;
                        depths[neighbor.Id] = depth + 1;
                        queue.Enqueue((neighbor.Id, depth + 1));
                    }

                    if (entities.ContainsKey(relation.FromEntityId) && entities.ContainsKey(relation.ToEntityId))
                        relations.TryAdd(relation.Id, relation);
                }
            }

            return new ContextTraversalResponse
            {
                Center = center,
                MaxDepth = maxDepth,
                MaxEntities = maxEntities,
                Truncated = truncated,
                Entities = entities.Values
                    .OrderBy(entity => depths[entity.Id])
                    .ThenBy(entity => entity.CreatedUtc)
                    .ThenBy(entity => entity.Id, StringComparer.Ordinal)
                    .ToList(),
                Relations = relations.Values
                    .OrderBy(relation => relation.CreatedUtc)
                    .ThenBy(relation => relation.Id, StringComparer.Ordinal)
                    .ToList(),
                DepthByEntityId = depths
            };
        }
    }

    /// <summary>
    /// Lossless, inspectable export contract. This intentionally exports DTOs rather than the
    /// SQLite file so the format is stable across future schema migrations and can be consumed by
    /// external local tooling without SQLite implementation knowledge.
    /// </summary>
    public ContextGraphExportDto ExportSnapshot()
    {
        lock (_gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand entityIdsCommand = connection.CreateCommand();
            entityIdsCommand.CommandText = "SELECT id FROM context_entities ORDER BY created_utc ASC, id ASC;";
            using SqliteDataReader reader = entityIdsCommand.ExecuteReader();
            var entityIds = new List<string>();
            while (reader.Read()) entityIds.Add(reader.GetString(0));
            reader.Close();

            List<ContextEntityDto> entities = entityIds
                .Select(id => GetEntityInternal(connection, id))
                .Where(entity => entity != null)
                .Select(entity => entity!)
                .ToList();
            List<ContextRelationDto> relations = QueryAllRelations(connection);

            return new ContextGraphExportDto
            {
                SchemaVersion = 1,
                ExportedUtc = DateTime.UtcNow,
                Entities = entities,
                Relations = relations
            };
        }
    }

    private static List<ContextRelationDto> QueryRelations(SqliteConnection connection, string column, string entityId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $@"SELECT id, from_entity_id, relation_type, to_entity_id, metadata_json, source, created_utc
FROM context_relations WHERE {column} = $id ORDER BY created_utc ASC;";
        command.Parameters.AddWithValue("$id", entityId);
        using SqliteDataReader reader = command.ExecuteReader();
        return ReadRelations(reader);
    }

    private static List<ContextRelationDto> QueryAllRelations(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = @"SELECT id, from_entity_id, relation_type, to_entity_id, metadata_json, source, created_utc
FROM context_relations ORDER BY created_utc ASC, id ASC;";
        using SqliteDataReader reader = command.ExecuteReader();
        return ReadRelations(reader);
    }

    private static List<ContextRelationDto> ReadRelations(SqliteDataReader reader)
    {
        var results = new List<ContextRelationDto>();
        while (reader.Read())
        {
            results.Add(new ContextRelationDto
            {
                Id = reader.GetString(0),
                FromEntityId = reader.GetString(1),
                RelationType = reader.GetString(2),
                ToEntityId = reader.GetString(3),
                MetadataJson = reader.IsDBNull(4) ? null : reader.GetString(4),
                Source = reader.IsDBNull(5) ? null : reader.GetString(5),
                CreatedUtc = DateTime.Parse(reader.GetString(6)).ToUniversalTime()
            });
        }
        return results;
    }

    private static ContextEntityDto? GetEntityInternal(SqliteConnection connection, string id)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = @"SELECT id, entity_type, name, metadata_json, source, created_utc, updated_utc
FROM context_entities WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new ContextEntityDto
        {
            Id = reader.GetString(0),
            EntityType = reader.GetString(1),
            Name = reader.GetString(2),
            MetadataJson = reader.IsDBNull(3) ? null : reader.GetString(3),
            Source = reader.IsDBNull(4) ? null : reader.GetString(4),
            CreatedUtc = DateTime.Parse(reader.GetString(5)).ToUniversalTime(),
            UpdatedUtc = DateTime.Parse(reader.GetString(6)).ToUniversalTime()
        };
    }

    /// <summary>Same backup-API convention as MemoryStore/ConversationStore - see BackupService
    /// for why the Local Context Graph (entities/relations learned from chat) is part of the
    /// Backup &amp; Restore archive rather than being silently dropped.</summary>
    public void BackupDatabaseTo(string destinationPath)
    {
        lock (_gate)
        {
            SqliteSchemaGuard.ThrowIfInitializedDatabaseIsMissing(DatabasePath, _initialized);
            using SqliteConnection source = Open();
            SqlitePoolIsolation.CopyToBackupStaging(source, destinationPath);
            SqliteConnection.ClearPool(source);
        }
    }

    public void ReplaceDatabaseFile(string sourceFilePath)
    {
        lock (_gate)
        {
            SqliteDatabaseFileReplacer.Replace(DatabasePath, _databaseDirectory, sourceFilePath);
            _initialized = false;
        }
    }
}
