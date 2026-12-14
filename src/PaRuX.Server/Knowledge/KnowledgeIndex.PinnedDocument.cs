using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    // A name-only workspace pin cannot distinguish same-named files in the
    // same source. Decide uniqueness before reading any indexed passages.
    internal IReadOnlyList<IndexedPassage>? ReadPinnedPassages(string sourceId, string name, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrEmpty(sourceId) || string.IsNullOrEmpty(name)) return null;
        EnsureSchema();
        lock (_gate)
        {
            long fileId;
            using (SqliteConnection db = Open())
            {
                // SQLite NOCASE folds only ASCII; use the same ordinal case
                // comparison as the workspace pin identity, including Unicode.
                db.CreateCollation("PARUX_PIN_NAME", StringComparer.OrdinalIgnoreCase.Compare);
                using SqliteCommand cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT id FROM kn_files
WHERE source_id=$source AND name=$name COLLATE PARUX_PIN_NAME LIMIT 2;";
                cmd.Parameters.AddWithValue("$source", sourceId);
                cmd.Parameters.AddWithValue("$name", name);
                using SqliteDataReader reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;
                fileId = reader.GetInt64(0);
                if (reader.Read()) { ambiguous = true; return null; }
            }

            // Keep the index lock through the existing searchable-file check
            // and passage projection; there is no fallback to another basename.
            return GetPassages(fileId);
        }
    }
}
