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

        // A complete directory move can stale every document. Keep only a
        // small batch of stale IDs, not every stale ID before the first delete.
        const int pageSize = 128;
        var missing = new List<string>(pageSize);
        using SqliteCommand select = connection.CreateCommand();
        select.Transaction = tx;
        select.Parameters.AddWithValue("$source", sourceId);
        select.Parameters.AddWithValue("$limit", pageSize);
        SqliteParameter after = select.Parameters.Add("$after", SqliteType.Integer);

        using SqliteCommand deleteChunks = connection.CreateCommand();
        deleteChunks.Transaction = tx;
        deleteChunks.CommandText = "DELETE FROM rag_chunks WHERE document_id = $id;";
        SqliteParameter chunkDocument = deleteChunks.Parameters.Add("$id", SqliteType.Text);
        using SqliteCommand deleteDocument = connection.CreateCommand();
        deleteDocument.Transaction = tx;
        deleteDocument.CommandText = "DELETE FROM rag_documents WHERE id = $id AND source_id = $source;";
        SqliteParameter document = deleteDocument.Parameters.Add("$id", SqliteType.Text);
        deleteDocument.Parameters.AddWithValue("$source", sourceId);

        bool changed = false;
        long cursor = 0;
        bool firstPage = true;
        while (true)
        {
            // rag_documents is an ordinary rowid table. The (source_id)
            // index also orders its rowids, so the next page can seek past
            // this cursor even after the last row of the previous page was
            // deleted. Do not start at an artificial minimum rowid.
            select.CommandText = firstPage
                ? "SELECT rowid, id, file_path FROM rag_documents WHERE source_id = $source ORDER BY rowid LIMIT $limit;"
                : "SELECT rowid, id, file_path FROM rag_documents WHERE source_id = $source AND rowid > $after ORDER BY rowid LIMIT $limit;";
            after.Value = cursor;
            missing.Clear();
            int rows = 0;
            requireAdmission();
            using (SqliteDataReader reader = select.ExecuteReader())
            {
                while (true)
                {
                    requireAdmission();
                    if (!reader.Read()) break;
                    cursor = reader.GetInt64(0);
                    rows++;
                    if (!observed.Contains(reader.GetString(2))) missing.Add(reader.GetString(1));
                }
            }

            foreach (string id in missing)
            {
                requireAdmission();
                chunkDocument.Value = document.Value = id;
                deleteChunks.ExecuteNonQuery();
                deleteDocument.ExecuteNonQuery();
                changed = true;
            }

            if (rows < pageSize || cursor == long.MaxValue) break;
            firstPage = false;
        }

        if (!changed) return false;
        requireAdmission();
        tx.Commit();
        return true;
    }
}
