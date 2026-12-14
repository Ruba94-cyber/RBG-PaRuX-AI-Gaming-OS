using System.Text;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    private const int NamedOverviewCharacters = 1500;
    private const int NamedOverviewChunks = 32;

    /// <summary>Read only the first bounded passage for an exact admitted ordinary file version.</summary>
    internal KnowledgeHit? ReadNamedFileOverview(KnowledgeHit admitted, IReadOnlyCollection<string>? sourceIds)
    {
        if (admitted.IndexedFileId <= 0 || string.IsNullOrEmpty(admitted.IndexedFileHash)
            || sourceIds is { Count: 0 } || !admitted.Position.ArchiveMemberPath.IsDefaultOrEmpty
            || ArchiveExtractor.IsArchivePath(admitted.FilePath)) return null;
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection db = Open();
            using SqliteCommand cmd = db.CreateCommand();
            // Both index writers insert ascending ordinals. Integer primary key
            // order uses the existing file index rather than sorting the whole file.
            cmd.CommandText = @"SELECT k.id,substr(k.text,1,$characters),k.heading,k.page,k.sheet,k.cell_range,k.slide,k.char_offset,k.archive_member_path,k.ord
FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id
WHERE f.id=$id AND f.hash=$hash AND f.path=$path AND f.name=$name AND f.previous_indexed_version=$previous AND k.ord>0"
                + AppendSourceRestriction(cmd, sourceIds, "f") + " ORDER BY k.id LIMIT $chunks;";
            cmd.Parameters.AddWithValue("$id", admitted.IndexedFileId);
            cmd.Parameters.AddWithValue("$hash", admitted.IndexedFileHash);
            cmd.Parameters.AddWithValue("$path", admitted.FilePath);
            cmd.Parameters.AddWithValue("$name", admitted.FileName);
            cmd.Parameters.AddWithValue("$previous", admitted.IsPreviousIndexedVersion ? 1 : 0);
            cmd.Parameters.AddWithValue("$characters", NamedOverviewCharacters);
            cmd.Parameters.AddWithValue("$chunks", NamedOverviewChunks);
            using SqliteDataReader reader = cmd.ExecuteReader();
            DocumentPosition? first = null;
            long firstChunk = 0;
            int expectedOrdinal = 1;
            var text = new StringBuilder();
            while (text.Length < NamedOverviewCharacters && reader.Read())
            {
                if (reader.GetInt64(9) != expectedOrdinal++) return null;
                if (!reader.IsDBNull(8)) break; // This is an ordinary document overview, never an archived sibling.
                var position = new DocumentPosition(reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt64(7));
                if (position.CharOffset < 0) break;
                if (first is null)
                {
                    firstChunk = reader.GetInt64(0);
                    first = position;
                }
                long delta = position.CharOffset - first.CharOffset;
                if (!SamePlace(first, position) || delta < 0 || delta > text.Length) break;
                string fragment = reader.GetString(1);
                int skip = (int)Math.Min(fragment.Length, text.Length - delta);
                // An offset and heading do not establish the overlap by
                // themselves. Do not create a sentence from conflicting chunks.
                for (int i = 0; i < skip; i++)
                    if (text[(int)delta + i] != fragment[i]) return null;
                int take = Math.Min(fragment.Length - skip, NamedOverviewCharacters - text.Length);
                if (take > 0 && char.IsHighSurrogate(fragment[skip + take - 1])) take--;
                text.Append(fragment, skip, take);
            }

            return first is null || text.Length == 0 ? null : admitted with
            {
                ChunkId = firstChunk, Text = text.ToString(), Position = first, Match = "overview", Score = 1.0, Relevance = null
            };
        }
    }
}
