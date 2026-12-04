using Microsoft.Data.Sqlite;

namespace PaRuX.Server.ContextGraph;

public sealed partial class ContextGraphStore
{
    // Commit witness only: existing public CRUD can later change rows, and backup can
    // legitimately replace this database. Never use this by itself to infer ownership.
    internal sealed record FreshRepoPublication(string Scope, string SnapshotSha256, string PublicationId,
        int Entities, int Relations, int TopologyInputs);

    internal FreshRepoPublication? TryInsertFreshRepoProjection(BackupService.RepoPublicationAdmission admission,
        RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct)
    {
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
            using (var prior = Command("SELECT 1 FROM repo_fresh_publications WHERE scope IN ($scope,$legacy) LIMIT 1;"))
            {
                prior.Parameters.AddWithValue("$scope", scope);
                prior.Parameters.AddWithValue("$legacy", scope.ToLowerInvariant());
                if (prior.ExecuteScalar() != null) return null;
            }

            string now = DateTime.UtcNow.ToString("O");
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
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
                Insert(edge, ("$id", Guid.NewGuid().ToString("N")),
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
                Insert(topology, ("$source", row.Source), ("$id", ids[row.FileStageId]),
                    ("$imports", row.ImportsJson), ("$calls", row.CallsJson));
            }

            var witness = new FreshRepoPublication(scope, prepared.Evidence.SnapshotSha256, Guid.NewGuid().ToString("N"),
                prepared.Entities.Count, prepared.Edges.Count, prepared.Topology.Count);
            using var receipt = Command(@"INSERT INTO repo_fresh_publications
(scope,snapshot_sha256,publication_id,entity_count,relation_count,topology_count)
VALUES ($scope,$sha,$id,$entities,$relations,$topology);");
            Insert(receipt, ("$scope", scope), ("$sha", witness.SnapshotSha256), ("$id", witness.PublicationId),
                ("$entities", witness.Entities), ("$relations", witness.Relations), ("$topology", witness.TopologyInputs));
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

    internal Action? BeforeFreshPublicationCommitForTests { get; init; }
}
