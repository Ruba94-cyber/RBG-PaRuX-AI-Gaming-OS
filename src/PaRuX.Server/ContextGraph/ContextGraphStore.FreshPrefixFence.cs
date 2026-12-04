using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

public sealed partial class ContextGraphStore
{
    // This is a refusal fence, not proof that a receipt is still current or permission
    // to delete any other rows. Use the same literal binary spelling as the legacy SQL
    // source deletion; RepoScope already normalizes the root on Windows, and distinct
    // case-sensitive Linux repository spellings remain distinct.
    private static bool OverlapsFreshPublication(SqliteConnection connection, SqliteTransaction transaction,
        string prefix)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (!HasFreshPublicationWitnessTable(command)) return false;

        // Refuse deletion of a witnessed root, any containing prefix, or any descendant
        // prefix that could remove only part of its graph. The transaction that checks
        // the witness is the same transaction that otherwise writes the deletion.
        // Fresh validated roots cannot themselves contain "::". The covering
        // witness, if any, is a single exact indexed key, not a walk of the table.
        string? parent = FreshScopeContainingSource(prefix);
        command.CommandText = @"SELECT 1 FROM repo_fresh_publications
WHERE (scope >= $lo AND scope < $hi AND substr(scope,1,length($lo))=$lo)
   OR scope=$parent LIMIT 1;";
        AddScopeRange(command, prefix);
        command.Parameters.AddWithValue("$parent", (object?)parent ?? DBNull.Value);
        return command.ExecuteScalar() != null;
    }

    // Exact-source replacement/deletion cannot touch deeper source strings. Only test the
    // indexed covering witness, including when a new file in the witnessed scope has no row yet.
    private static void RefuseWitnessedLegacyFileMutation(SqliteConnection connection,
        SqliteTransaction transaction, string source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? scope = FreshScopeContainingSource(source);
        if (scope == null) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (!HasFreshPublicationWitnessTable(command))
        {
            ct.ThrowIfCancellationRequested();
            return;
        }

        command.CommandText = "SELECT 1 FROM repo_fresh_publications WHERE scope=$scope LIMIT 1;";
        command.Parameters.AddWithValue("$scope", scope);
        bool witnessed = command.ExecuteScalar() != null;
        ct.ThrowIfCancellationRequested();
        if (witnessed) throw new RepoIndexService.ProtectedRepoProjectionException();
    }

    private static bool HasFreshPublicationWitnessTable(SqliteCommand command)
    {
        command.CommandText = @"SELECT 1 FROM sqlite_master WHERE type='table' AND name='repo_fresh_publications';";
        return command.ExecuteScalar() != null;
    }

    private static string? FreshScopeContainingSource(string source)
    {
        if (!source.StartsWith("repo-index:", StringComparison.Ordinal)) return null;
        int delimiter = source.IndexOf("::", StringComparison.Ordinal);
        return delimiter < 0 ? null : source[..(delimiter + 2)];
    }


    private static void RefuseWitnessedTopologyInputs(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyCollection<(string Source, string EntityId, TopologyInputs Inputs)> rows)
    {
        using var fence = new WitnessedTopologyFence(connection, transaction);
        if (!fence.HasWitnessTable) return;
        foreach (var row in rows)
        {
            fence.RefuseSource(row.Source);
            fence.RefuseEntity(row.EntityId);
        }
    }

    private static void RefuseWitnessedTopologyDelta(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyCollection<string> deletes, IReadOnlyCollection<CreateContextRelationRequest> creates)
    {
        using var fence = new WitnessedTopologyFence(connection, transaction);
        if (!fence.HasWitnessTable) return;

        // Relation deltas may address older edges by ID without a repo source label.
        // Resolve that exact edge and both endpoints before allowing any batch write.
        using var relation = connection.CreateCommand();
        relation.Transaction = transaction;
        relation.CommandText = @"SELECT source,from_entity_id,to_entity_id FROM context_relations WHERE id=$id;";
        var id = relation.Parameters.Add("$id", SqliteType.Text);
        foreach (string edge in deletes)
        {
            id.Value = edge;
            string? source;
            string from, to;
            using (var row = relation.ExecuteReader())
            {
                if (!row.Read()) continue;
                source = row.IsDBNull(0) ? null : row.GetString(0);
                from = row.GetString(1);
                to = row.GetString(2);
            }
            fence.RefuseSource(source);
            fence.RefuseEntity(from);
            fence.RefuseEntity(to);
        }

        foreach (var edge in creates)
        {
            fence.RefuseSource(edge.Source);
            fence.RefuseEntity(edge.FromEntityId);
            fence.RefuseEntity(edge.ToEntityId);
        }
    }

    private sealed class WitnessedTopologyFence : IDisposable
    {
        private readonly SqliteCommand _source;
        private readonly SqliteCommand _entity;
        private readonly HashSet<string> _seenScopes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenEntities = new(StringComparer.Ordinal);
        internal bool HasWitnessTable { get; }

        internal WitnessedTopologyFence(SqliteConnection connection, SqliteTransaction transaction)
        {
            _source = connection.CreateCommand();
            _source.Transaction = transaction;
            HasWitnessTable = HasFreshPublicationWitnessTable(_source);
            _source.CommandText = "SELECT 1 FROM repo_fresh_publications WHERE scope=$scope LIMIT 1;";
            _source.Parameters.Add("$scope", SqliteType.Text);
            _entity = connection.CreateCommand();
            _entity.Transaction = transaction;
            _entity.CommandText = "SELECT source FROM context_entities WHERE id=$id;";
            _entity.Parameters.Add("$id", SqliteType.Text);
        }

        internal void RefuseSource(string? source)
        {
            if (source == null || FreshScopeContainingSource(source) is not { } scope || !_seenScopes.Add(scope)) return;
            _source.Parameters[0].Value = scope;
            if (_source.ExecuteScalar() != null) throw new RepoIndexService.ProtectedRepoProjectionException();
        }

        internal void RefuseEntity(string id)
        {
            if (!_seenEntities.Add(id)) return;
            _entity.Parameters[0].Value = id;
            RefuseSource(_entity.ExecuteScalar() as string);
        }

        public void Dispose()
        {
            _entity.Dispose();
            _source.Dispose();
        }
    }

}
