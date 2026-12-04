using Microsoft.Data.Sqlite;

namespace PaRuX.Server.ContextGraph;

public sealed partial class SemanticIndexV2Service
{
    internal sealed class FreshIntentOwnsLegacySyncException()
        : IOException("Legacy sync cannot change this repository while a reserved publication exists.")
    {
        internal const string ErrorCode = "semantic_index_fresh_intent_reserved";
    }

    // Caller holds the exact alias lease and semantic Gate, with the current registration
    // already verified. Check the retained durable intent even after its active epoch has
    // advanced on manifest completion, and independently of a graph restore or receipt.
    private static void RefuseLegacySyncForFreshIntent(SqliteConnection connection, string alias, string root,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT 1 FROM sqlite_master WHERE type='table' AND name='semantic_fresh_intents';";
        if (command.ExecuteScalar() == null)
        {
            ct.ThrowIfCancellationRequested();
            return;
        }

        command.CommandText = @"SELECT 1 FROM semantic_fresh_intents
WHERE alias=$alias COLLATE BINARY AND root=$root COLLATE BINARY LIMIT 1;";
        command.Parameters.AddWithValue("$alias", alias);
        command.Parameters.AddWithValue("$root", root);
        bool reserved = command.ExecuteScalar() != null;
        ct.ThrowIfCancellationRequested();
        if (reserved) throw new FreshIntentOwnsLegacySyncException();
    }
}
