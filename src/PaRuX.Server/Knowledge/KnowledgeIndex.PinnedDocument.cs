using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    internal IReadOnlyList<IndexedPassage>? ReadPinnedPassages(string sourceId, string name, out bool ambiguous) =>
        ReadPinnedPassages(sourceId, name, out ambiguous, out _);

    // A name-only workspace pin cannot distinguish same-named files in the
    // same source. Resolve uniqueness, revision state and passages together.
    internal IReadOnlyList<IndexedPassage>? ReadPinnedPassages(string sourceId, string name,
        out bool ambiguous, out bool previous)
    {
        ambiguous = previous = false;
        if (string.IsNullOrEmpty(sourceId) || string.IsNullOrEmpty(name)) return null;
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection db = Open();
            using SqliteTransaction read = db.BeginTransaction(deferred: true);
            // SQLite NOCASE folds only ASCII; use the same ordinal case
            // comparison as the workspace pin identity, including Unicode.
            db.CreateCollation("PARUX_PIN_NAME", StringComparer.OrdinalIgnoreCase.Compare);
            long fileId;
            bool retained;
            using (SqliteCommand cmd = db.CreateCommand())
            {
                cmd.Transaction = read;
                cmd.CommandText = @"SELECT id,previous_indexed_version FROM kn_files
WHERE source_id=$source AND name=$name COLLATE PARUX_PIN_NAME LIMIT 2;";
                cmd.Parameters.AddWithValue("$source", sourceId);
                cmd.Parameters.AddWithValue("$name", name);
                using SqliteDataReader reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;
                fileId = reader.GetInt64(0);
                retained = reader.GetInt64(1) != 0;
                if (reader.Read()) { ambiguous = true; return null; }
            }

            // A workspace pin means a current reference. Search can still
            // show the retained copy with its explicit previous-version label.
            if (retained) { previous = true; return null; }
            return ReadPassages(db, read, fileId, comparison: false);
        }
    }
}
