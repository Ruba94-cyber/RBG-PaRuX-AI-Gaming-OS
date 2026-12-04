using Microsoft.Data.Sqlite;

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
        command.CommandText = @"SELECT 1 FROM sqlite_master WHERE type='table' AND name='repo_fresh_publications';";
        if (command.ExecuteScalar() == null) return false;

        // Refuse deletion of a witnessed root, any containing prefix, or any descendant
        // prefix that could remove only part of its graph. The transaction that checks
        // the witness is the same transaction that otherwise writes the deletion.
        int delimiter = prefix.IndexOf("::", StringComparison.Ordinal);
        // Fresh validated roots cannot themselves contain "::". The covering
        // witness, if any, is a single exact indexed key, not a walk of the table.
        string? parent = delimiter < 0 ? null : prefix[..(delimiter + 2)];
        command.CommandText = @"SELECT 1 FROM repo_fresh_publications
WHERE (scope >= $lo AND scope < $hi AND substr(scope,1,length($lo))=$lo)
   OR scope=$parent LIMIT 1;";
        AddScopeRange(command, prefix);
        command.Parameters.AddWithValue("$parent", (object?)parent ?? DBNull.Value);
        return command.ExecuteScalar() != null;
    }
}
