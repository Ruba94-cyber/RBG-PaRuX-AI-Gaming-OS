using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.ContextGraph;

public sealed partial class ContextGraphStore
{
    // Commit witness only: existing public CRUD can later change rows, and backup can
    // legitimately replace this database. Never use this by itself to infer ownership.
    internal sealed record FreshRepoPublication(string Scope, string SnapshotSha256, string PublicationId,
        int Entities, int Relations, int TopologyInputs);

    internal FreshRepoPublication? TryInsertFreshRepoProjection(BackupService.RepoPublicationAdmission admission,
        RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct) =>
        InsertFreshRepoProjection(admission, prepared, Guid.NewGuid().ToString("N"), ct);

    internal FreshRepoPublication? TryInsertReservedFreshRepoProjection(BackupService.RepoPublicationAdmission admission,
        SemanticIndexV2Service.FreshGraphAdmission intent, CancellationToken ct) =>
        intent.IsForStateDirectory(_databaseDirectory)
            ? InsertFreshRepoProjection(admission, intent.Prepared, intent.PublicationId, ct)
            : null;

    private FreshRepoPublication? InsertFreshRepoProjection(BackupService.RepoPublicationAdmission admission,
        RepoIndexStageEvidence.PreparedRepoProjection prepared, string publicationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!admission.IsHeldFor(this) || IsIsolatedRepoStage)
            throw new InvalidOperationException("A live graph and its backup restore exclusion are required.");
        ct.ThrowIfCancellationRequested();
        if (!Monitor.TryEnter(_gate)) return null;

        try
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open(shortBusyTimeout: true);
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            string scope = RepoIndexService.RepoScope(prepared.Evidence.RepositoryRoot);

            // This key is used only to *refuse*. On non-Windows, old cache versions
            // lowercased repository roots; refuse that spelling too, without adopting it.
            if (HasScopeRows(scope) ||
                (!OperatingSystem.IsWindows() && !string.Equals(scope, scope.ToLowerInvariant(), StringComparison.Ordinal)
                    && HasScopeRows(scope.ToLowerInvariant())))
                return null;

            Execute(@"CREATE TABLE IF NOT EXISTS repo_fresh_publications (
scope TEXT PRIMARY KEY, snapshot_sha256 TEXT NOT NULL, publication_id TEXT NOT NULL UNIQUE,
entity_count INTEGER NOT NULL, relation_count INTEGER NOT NULL, topology_count INTEGER NOT NULL);");
            using (var prior = Command("SELECT 1 FROM repo_fresh_publications WHERE scope IN ($scope,$legacy) OR publication_id=$id LIMIT 1;"))
            {
                prior.Parameters.AddWithValue("$scope", scope);
                prior.Parameters.AddWithValue("$legacy", scope.ToLowerInvariant());
                prior.Parameters.AddWithValue("$id", publicationId);
                if (prior.ExecuteScalar() != null) return null;
            }

            string now = DateTime.UtcNow.ToString("O");
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            var membership = new List<(string Kind, string StageId, string LiveId)>();
            using var entity = Command(@"INSERT INTO context_entities
(id,entity_type,name,metadata_json,source,created_utc,updated_utc)
VALUES ($id,$kind,$name,$metadata,$source,$now,$now);");
            using var edge = Command(@"INSERT INTO context_relations
(id,from_entity_id,to_entity_id,relation_type,metadata_json,source,created_utc)
VALUES ($id,$from,$to,$kind,$metadata,$source,$now);");
            using var topology = Command(@"INSERT INTO repo_topology_inputs
(source,entity_id,imports_json,calls_json) VALUES ($source,$id,$imports,$calls);");
            foreach (var row in prepared.Entities)
            {
                ct.ThrowIfCancellationRequested();
                string id = Guid.NewGuid().ToString("N");
                ids.Add(row.StageId, id);
                membership.Add(("entity", row.StageId, id));
                Insert(entity, ("$id", id), ("$kind", row.Kind switch
                {
                    RepoIndexStageEvidence.EntityKind.File => "file",
                    RepoIndexStageEvidence.EntityKind.Symbol => "symbol",
                    _ => throw new InvalidDataException("Unexpected prepared repository entity.")
                }), ("$name", row.Name), ("$metadata", row.MetadataJson), ("$source", row.Source), ("$now", now));
            }

            foreach (var row in prepared.Edges)
            {
                ct.ThrowIfCancellationRequested();
                string id = Guid.NewGuid().ToString("N");
                membership.Add(("relation", row.StageId, id));
                Insert(edge, ("$id", id),
                    ("$from", ids[row.FromStageId]), ("$to", ids[row.ToStageId]), ("$kind", row.Kind switch
                    {
                        RepoIndexStageEvidence.EdgeKind.Contains => "CONTAINS",
                        RepoIndexStageEvidence.EdgeKind.Tests => "TESTS",
                        RepoIndexStageEvidence.EdgeKind.DependsOn => "DEPENDS_ON",
                        RepoIndexStageEvidence.EdgeKind.Calls => "CALLS",
                        _ => throw new InvalidDataException("Unexpected prepared repository relation.")
                    }), ("$metadata", row.MetadataJson), ("$source", row.Source), ("$now", now));
            }

            foreach (var row in prepared.Topology)
            {
                ct.ThrowIfCancellationRequested();
                membership.Add(("topology", row.FileStageId, ids[row.FileStageId]));
                Insert(topology, ("$source", row.Source), ("$id", ids[row.FileStageId]),
                    ("$imports", row.ImportsJson), ("$calls", row.CallsJson));
            }

            var witness = new FreshRepoPublication(scope, prepared.Evidence.SnapshotSha256, publicationId,
                prepared.Entities.Count, prepared.Edges.Count, prepared.Topology.Count);
            using var receipt = Command(@"INSERT INTO repo_fresh_publications
(scope,snapshot_sha256,publication_id,entity_count,relation_count,topology_count)
VALUES ($scope,$sha,$id,$entities,$relations,$topology);");
            Insert(receipt, ("$scope", scope), ("$sha", witness.SnapshotSha256), ("$id", witness.PublicationId),
                ("$entities", witness.Entities), ("$relations", witness.Relations), ("$topology", witness.TopologyInputs));
            Execute(@"CREATE TABLE IF NOT EXISTS repo_fresh_publication_members (
publication_id TEXT NOT NULL, kind TEXT NOT NULL, stage_id TEXT NOT NULL, live_id TEXT NOT NULL,
PRIMARY KEY(publication_id,kind,stage_id), UNIQUE(publication_id,kind,live_id));
CREATE TABLE IF NOT EXISTS repo_fresh_publication_proof (
publication_id TEXT PRIMARY KEY, graph_sha256 TEXT NOT NULL);");
            using var member = Command(@"INSERT INTO repo_fresh_publication_members
(publication_id,kind,stage_id,live_id) VALUES ($publication,$kind,$stage,$live);");
            foreach (var row in membership)
            {
                ct.ThrowIfCancellationRequested();
                Insert(member, ("$publication", witness.PublicationId), ("$kind", row.Kind),
                    ("$stage", row.StageId), ("$live", row.LiveId));
            }

            string graphHash = ReadFreshPublicationGraphHash(connection, transaction, witness, ct)
                ?? throw new InvalidDataException("Fresh repository rows did not match their publication mapping.");
            using var proof = Command(@"INSERT INTO repo_fresh_publication_proof
(publication_id,graph_sha256) VALUES ($publication,$sha);");
            Insert(proof, ("$publication", witness.PublicationId), ("$sha", graphHash));
            BeforeFreshPublicationCommitForTests?.Invoke();
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return witness;

            bool HasScopeRows(string candidate)
            {
                using var check = Command(@"SELECT 1 FROM (
SELECT 1 FROM context_entities WHERE " + ScopeRangeSql + @"
UNION ALL SELECT 1 FROM context_relations WHERE " + ScopeRangeSql + @"
UNION ALL SELECT 1 FROM repo_topology_inputs WHERE " + ScopeRangeSql + @"
UNION ALL SELECT 1 FROM repo_topology_import_refs WHERE " + ScopeRangeSql + @"
UNION ALL SELECT 1 FROM repo_topology_call_refs WHERE " + ScopeRangeSql + @") LIMIT 1;");
                AddScopeRange(check, candidate);
                return check.ExecuteScalar() != null;
            }

            SqliteCommand Command(string sql)
            {
                var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                return cmd;
            }

            void Execute(string sql)
            {
                using var cmd = Command(sql);
                cmd.ExecuteNonQuery();
            }

            static void Insert(SqliteCommand cmd, params (string Key, object? Value)[] values)
            {
                cmd.Parameters.Clear();
                foreach (var field in values) cmd.Parameters.AddWithValue(field.Key, field.Value ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    internal FreshRepoPublication? TryFinalizeReservedFreshManifest(BackupService.RepoPublicationAdmission admission,
        SemanticIndexV2Service.FreshFinalizationAdmission intent, CancellationToken ct)
    {
        if (!admission.IsHeldFor(this) || IsIsolatedRepoStage)
            throw new InvalidOperationException("A live graph and its backup restore exclusion are required.");
        ct.ThrowIfCancellationRequested();
        if (!intent.IsForStateDirectory(_databaseDirectory) || !Monitor.TryEnter(_gate)) return null;
        try
        {
            // Verify's nested acquisition is reentrant. Keep the outer live gate
            // through commit, so no in-Core CRUD or restore can invalidate this result.
            var witness = VerifyFreshRepoProjection(admission, intent.Prepared, intent.PublicationId, ct);
            if (witness == null) return null;
            intent.CommitVerifiedManifest(ct);
            return witness;
        }
        finally { Monitor.Exit(_gate); }
    }

    internal FreshRepoPublication? VerifyFreshRepoProjection(BackupService.RepoPublicationAdmission admission,
        RepoIndexStageEvidence.PreparedRepoProjection prepared, string expectedPublicationId, CancellationToken ct)
    {
        if (!admission.IsHeldFor(this) || IsIsolatedRepoStage)
            throw new InvalidOperationException("A live graph and its backup restore exclusion are required.");
        ArgumentNullException.ThrowIfNull(prepared);
        ct.ThrowIfCancellationRequested();
        if (!Guid.TryParseExact(expectedPublicationId, "N", out _) || !Monitor.TryEnter(_gate)) return null;
        try
        {
            // Do not call Open(): that path can create/migrate the graph.
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var read = db.BeginTransaction(deferred: true);
            var expected = new FreshRepoPublication(RepoIndexService.RepoScope(prepared.Evidence.RepositoryRoot),
                prepared.Evidence.SnapshotSha256, expectedPublicationId, prepared.Entities.Count,
                prepared.Edges.Count, prepared.Topology.Count);
            string? storedHash;
            using (var command = db.CreateCommand())
            {
                command.Transaction = read;
                command.CommandText = @"SELECT p.graph_sha256 FROM repo_fresh_publications w
JOIN repo_fresh_publication_proof p ON p.publication_id=w.publication_id
WHERE w.scope=$scope AND w.snapshot_sha256=$sha AND w.publication_id=$id
AND w.entity_count=$entities AND w.relation_count=$relations AND w.topology_count=$topology;";
                command.Parameters.AddWithValue("$scope", expected.Scope);
                command.Parameters.AddWithValue("$sha", expected.SnapshotSha256);
                command.Parameters.AddWithValue("$id", expected.PublicationId);
                command.Parameters.AddWithValue("$entities", expected.Entities);
                command.Parameters.AddWithValue("$relations", expected.Relations);
                command.Parameters.AddWithValue("$topology", expected.TopologyInputs);
                storedHash = command.ExecuteScalar() as string;
            }
            if (storedHash is not { Length: 64 }) return null;
            string? actual = ReadFreshPublicationGraphHash(db, read, expected, ct);
            ct.ThrowIfCancellationRequested();
            return string.Equals(actual, storedHash, StringComparison.Ordinal) ? expected : null;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidDataException)
        {
            // A vanished database, pre-proof legacy receipt, or invalid current graph is not evidence.
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally { Monitor.Exit(_gate); }
    }

    private static string? ReadFreshPublicationGraphHash(SqliteConnection db, SqliteTransaction tx,
        FreshRepoPublication expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        var entityIds = new HashSet<string>(StringComparer.Ordinal);
        var relationIds = new HashSet<string>(StringComparer.Ordinal);
        var topologyIds = new HashSet<string>(StringComparer.Ordinal);
        Append("parux-repo-graph-receipt-v1");
        Append(expected.Scope);
        Append(expected.SnapshotSha256);
        Append(expected.PublicationId);

        if (!Rows("members", @"SELECT kind,stage_id,live_id FROM repo_fresh_publication_members
WHERE publication_id=$publication ORDER BY kind,stage_id", expected.Entities + expected.Relations + expected.TopologyInputs,
            expected.Entities + expected.Relations + expected.TopologyInputs, reader => reader.GetString(0) switch
            {
                "entity" => entityIds.Add(reader.GetString(2)),
                "relation" => relationIds.Add(reader.GetString(2)),
                "topology" => topologyIds.Add(reader.GetString(2)),
                _ => false
            }) || entityIds.Count != expected.Entities || relationIds.Count != expected.Relations ||
            topologyIds.Count != expected.TopologyInputs || !topologyIds.IsSubsetOf(entityIds)) return null;

        if (!Rows("entities", @"SELECT id,entity_type,name,metadata_json,source,created_utc,updated_utc
FROM context_entities WHERE " + ScopeRangeSql + " ORDER BY id",
            expected.Entities, expected.Entities, reader => entityIds.Contains(reader.GetString(0)))) return null;

        if (!Rows("edges", @"SELECT id,from_entity_id,to_entity_id,relation_type,metadata_json,source,created_utc
FROM context_relations WHERE id IN (
    SELECT id FROM context_relations WHERE " + ScopeRangeSql + @"
    UNION SELECT r.id FROM repo_fresh_publication_members m JOIN context_relations r ON r.from_entity_id=m.live_id
        WHERE m.publication_id=$publication AND m.kind='entity'
    UNION SELECT r.id FROM repo_fresh_publication_members m JOIN context_relations r ON r.to_entity_id=m.live_id
        WHERE m.publication_id=$publication AND m.kind='entity') ORDER BY id",
            expected.Relations, expected.Relations,
            reader => relationIds.Contains(reader.GetString(0)) && entityIds.Contains(reader.GetString(1)) &&
                entityIds.Contains(reader.GetString(2)))) return null;

        // A source prefix does not prove exclusive membership. Alternate
        // topology sources can still refer to one of these published entities,
        // just as an ordinary owner relation can attach from outside the scope.
        // Refuse the witness without changing either source or granting deletion.
        if (HasForeignTopologyAttachment("repo_topology_inputs", "ix_repo_topology_inputs_entity") ||
            HasForeignTopologyAttachment("repo_topology_import_refs", "ix_repo_topology_import_refs_entity") ||
            HasForeignTopologyAttachment("repo_topology_call_refs", "ix_repo_topology_call_refs_entity"))
            return null;

        if (!Rows("topology", @"SELECT source,entity_id,imports_json,calls_json FROM repo_topology_inputs WHERE " + ScopeRangeSql +
            " ORDER BY source", expected.TopologyInputs, expected.TopologyInputs, reader => topologyIds.Contains(reader.GetString(1))))
            return null;

        if (!Rows("imports", "SELECT source,entity_id,import_spec FROM repo_topology_import_refs WHERE " + ScopeRangeSql +
            " ORDER BY source,import_spec", 100_000, null, reader => topologyIds.Contains(reader.GetString(1))) ||
            !Rows("calls", "SELECT source,entity_id,call_name FROM repo_topology_call_refs WHERE " + ScopeRangeSql +
            " ORDER BY source,call_name", 100_000, null, reader => topologyIds.Contains(reader.GetString(1)))) return null;

        return Convert.ToHexString(hash.GetHashAndReset());

        bool HasForeignTopologyAttachment(string table, string index)
        {
            ct.ThrowIfCancellationRequested();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='index' AND name=$index AND tbl_name=$table;";
            command.Parameters.AddWithValue("$index", index);
            command.Parameters.AddWithValue("$table", table);
            bool indexed = command.ExecuteScalar() is not null;
            command.Parameters.Clear();
            if (!indexed)
            {
                // Older restored databases can still be checked read-only when
                // small. A large unindexed graph needs normal schema opening.
                command.CommandText = $"SELECT 1 FROM {table} LIMIT 1 OFFSET 100000;";
                if (command.ExecuteScalar() is not null) return true;
            }
            command.CommandText = FreshTopologyAttachmentSql(table, indexed ? index : null);
            command.Parameters.AddWithValue("$publication", expected.PublicationId);
            AddScopeRange(command, expected.Scope);
            return command.ExecuteScalar() is not null;
        }

        bool Rows(string lane, string sql, int cap, int? count, Func<SqliteDataReader, bool> valid)
        {
            Append(lane);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql + " LIMIT $cap;";
            AddScopeRange(command, expected.Scope);
            command.Parameters.AddWithValue("$publication", expected.PublicationId);
            command.Parameters.AddWithValue("$cap", cap + 1);
            using var reader = command.ExecuteReader();
            int seen = 0;
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (++seen > cap || !valid(reader)) return false;
                for (int i = 0; i < reader.FieldCount; i++)
                    Append(reader.IsDBNull(i) ? null : reader.GetString(i));
            }
            return count == null || seen == count.Value;
        }

        void Append(string? value)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            int size = value == null ? -1 : Encoding.UTF8.GetByteCount(value);
            BinaryPrimitives.WriteInt32LittleEndian(length, size);
            hash.AppendData(length);
            if (value == null) return;
            bytes += size;
            if (bytes > 32L * 1024 * 1024)
                throw new InvalidDataException("Repository publication receipt exceeds its bounded row data.");
            hash.AppendData(Encoding.UTF8.GetBytes(value));
        }
    }

    // Table and index names above are private compile-time choices only. CROSS
    // JOIN fixes the small receipt membership as the outer lookup when indexed.
    private static string FreshTopologyAttachmentSql(string table, string? index) =>
        index is null
            ? $@"SELECT 1 FROM {table} t WHERE NOT ({ScopeRangeSql}) AND EXISTS
(SELECT 1 FROM repo_fresh_publication_members m WHERE m.publication_id=$publication
AND m.kind='entity' AND m.live_id=t.entity_id) LIMIT 1;"
            : $@"SELECT 1 FROM repo_fresh_publication_members m
CROSS JOIN {table} t INDEXED BY {index}
WHERE m.publication_id=$publication AND m.kind='entity' AND t.entity_id=m.live_id
AND NOT ({ScopeRangeSql}) LIMIT 1;";

    internal Action? BeforeFreshPublicationCommitForTests { get; init; }
}
