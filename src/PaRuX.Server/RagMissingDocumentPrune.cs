using Microsoft.Data.Sqlite;

namespace PaRuX.Server;

/// <summary>Reconcile a complete inventory without publishing a partial deletion sweep.</summary>
internal static class RagMissingDocumentPrune
{
    internal static bool Apply(SqliteConnection connection, string sourceId, IEnumerable<string> stillOnDisk,
        Action requireAdmission, Action<SqliteTransaction> requireRegistration)
    {
        requireAdmission();
        // The SQLite source/path key compares exact spelling. A case-only name
        // change must not leave the old document and its chunks searchable.
        var observed = new HashSet<string>(stillOnDisk, StringComparer.Ordinal);
        requireAdmission();
        using SqliteTransaction tx = connection.BeginTransaction();
        requireRegistration(tx);

        var missing = new List<string>();
        using (SqliteCommand select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT id, file_path FROM rag_documents WHERE source_id = $source;";
            select.Parameters.AddWithValue("$source", sourceId);
            using SqliteDataReader reader = select.ExecuteReader();
            while (true)
            {
                requireAdmission();
                if (!reader.Read()) break;
                if (!observed.Contains(reader.GetString(1))) missing.Add(reader.GetString(0));
            }
        }

        if (missing.Count == 0) return false;

        using SqliteCommand deleteChunks = connection.CreateCommand();
        deleteChunks.Transaction = tx;
        deleteChunks.CommandText = "DELETE FROM rag_chunks WHERE document_id = $id;";
        SqliteParameter chunkDocument = deleteChunks.Parameters.Add("$id", SqliteType.Text);
        using SqliteCommand deleteDocument = connection.CreateCommand();
        deleteDocument.Transaction = tx;
        deleteDocument.CommandText = "DELETE FROM rag_documents WHERE id = $id AND source_id = $source;";
        SqliteParameter document = deleteDocument.Parameters.Add("$id", SqliteType.Text);
        deleteDocument.Parameters.AddWithValue("$source", sourceId);

        foreach (string id in missing)
        {
            requireAdmission();
            chunkDocument.Value = document.Value = id;
            deleteChunks.ExecuteNonQuery();
            deleteDocument.ExecuteNonQuery();
        }

        requireAdmission();
        tx.Commit();
        return true;
    }
}
