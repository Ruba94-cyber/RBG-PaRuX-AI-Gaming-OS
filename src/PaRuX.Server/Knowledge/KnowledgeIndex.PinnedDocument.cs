using System.Text;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    private const int PinTextLimit = 400_000;
    private const int PinReadCharacterLimit = 800_000;
    private const int PinRowLimit = 4_096;
    private const int PinChunkLimit = 32_768;

    internal IReadOnlyList<IndexedPassage>? ReadPinnedPassages(string sourceId, string name, out bool ambiguous) =>
        ReadPinnedPassages(sourceId, name, out ambiguous, out _, out _, out _);

    // A name-only workspace pin cannot distinguish same-named files in the
    // same source. Resolve uniqueness, revision state and passages together.
    internal IReadOnlyList<IndexedPassage>? ReadPinnedPassages(string sourceId, string name,
        out bool ambiguous, out bool previous, out bool clipped, out bool conflicting)
    {
        ambiguous = previous = clipped = conflicting = false;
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
            bool retained, producerTruncated;
            using (SqliteCommand cmd = db.CreateCommand())
            {
                cmd.Transaction = read;
                cmd.CommandText = @"SELECT id,previous_indexed_version,projection_truncated IS 1 FROM kn_files
WHERE source_id=$source AND name=$name COLLATE PARUX_PIN_NAME LIMIT 2;";
                cmd.Parameters.AddWithValue("$source", sourceId);
                cmd.Parameters.AddWithValue("$name", name);
                using SqliteDataReader reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;
                fileId = reader.GetInt64(0);
                retained = reader.GetInt64(1) != 0;
                producerTruncated = reader.GetInt64(2) == 1;
                if (reader.Read()) { ambiguous = true; return null; }
            }

            // A workspace pin means a current reference. Search can still
            // show the retained copy with its explicit previous-version label.
            if (retained) { previous = true; return null; }
            var passages = ReadPinPrefix(db, read, fileId, out bool readClipped, out conflicting);
            // An extraction-limited source is still a partial indexed excerpt
            // when every stored passage fit this read. Legacy NULL is unknown.
            clipped = passages is { Count: > 0 } && (readClipped || producerTruncated);
            return passages;
        }
    }
    private static IReadOnlyList<IndexedPassage>? ReadPinPrefix(SqliteConnection db, SqliteTransaction snapshot,
        long fileId, out bool clipped, out bool conflicting)
    {
        clipped = conflicting = false;
        using SqliteCommand cmd = db.CreateCommand();
        cmd.Transaction = snapshot;
        // Both writers store ascending ordinal IDs under ix_kn_chunks_file.
        // Bound SQL materialization and the retained UTF-16 projection separately.
        // A clipped tail is not read or verified.
        cmd.CommandText = """
            SELECT substr(k.text,1,$chars),k.heading,k.page,k.sheet,k.cell_range,k.slide,
                   k.char_offset,k.archive_member_path,k.ord
            FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id
            WHERE k.file_id=$f AND k.ord>0 ORDER BY k.id LIMIT $rows;
            """;
        cmd.Parameters.AddWithValue("$f", fileId);
        cmd.Parameters.AddWithValue("$chars", PinChunkLimit + 1);
        cmd.Parameters.AddWithValue("$rows", PinRowLimit + 1);
        using SqliteDataReader row = cmd.ExecuteReader();
        var result = new List<IndexedPassage>();
        var group = new StringBuilder();
        DocumentPosition? first = null;
        long expected = 1;
        int used = 0, examined = 0;
        Span<char> overlapBuffer = stackalloc char[256];
        void Flush()
        {
            if (first is not null && group.Length > 0)
            {
                used += (result.Count == 0 ? 0 : 2) + group.Length;
                result.Add(new IndexedPassage(group.ToString(), first));
            }
            group.Clear();
        }

        while (row.Read())
        {
            if (expected > PinRowLimit || examined >= PinReadCharacterLimit) { clipped = true; break; }
            string fragment = row.GetString(0);
            long offset = row.GetInt64(6);
            if (offset < 0 || offset > long.MaxValue - fragment.Length || row.GetInt64(8) != expected++)
            {
                conflicting = true;
                return null;
            }

            var pos = new DocumentPosition(row.IsDBNull(2) ? null : row.GetInt32(2),
                row.IsDBNull(3) ? null : row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4),
                row.IsDBNull(5) ? null : row.GetInt32(5), row.IsDBNull(1) ? null : row.GetString(1), offset)
            {
                ArchiveMemberPath = ArchiveMemberPathStorage.Decode(row.IsDBNull(7) ? null : row.GetString(7))
            };
            int inspect = Math.Min(fragment.Length, Math.Min(PinChunkLimit, PinReadCharacterLimit - examined));
            if (inspect < fragment.Length && inspect > 0 && char.IsHighSurrogate(fragment[inspect - 1])) inspect--;
            examined += inspect;
            long delta = first is null ? 0 : offset - first.CharOffset;
            bool same = first is not null && SamePlace(first, pos);
            if (same && delta < 0) { conflicting = true; return null; }
            if (!same || delta > group.Length)
            {
                Flush();
                first = pos;
                delta = 0;
            }

            int overlap = (int)Math.Min(inspect, group.Length - delta);
            // An overlap is not a receipt for the same text. Never splice
            // independently differing data into a synthetic pinned sentence.
            for (int checkedChars = 0; checkedChars < overlap;)
            {
                int count = Math.Min(overlap - checkedChars, overlapBuffer.Length);
                group.CopyTo((int)delta + checkedChars, overlapBuffer, count);
                if (!overlapBuffer[..count].SequenceEqual(fragment.AsSpan(checkedChars, count)))
                {
                    conflicting = true;
                    return null;
                }
                checkedChars += count;
            }
            int remaining = PinTextLimit - used - (result.Count == 0 ? 0 : 2) - group.Length;
            int offered = inspect - overlap;
            int take = Math.Min(offered, Math.Max(0, remaining));
            if (take < offered && take > 0 && char.IsHighSurrogate(fragment[overlap + take - 1])) take--;
            group.Append(fragment, overlap, take);
            if (take < offered || inspect < fragment.Length)
            {
                clipped = true;
                break;
            }
        }
        Flush();
        return result;
    }

}
