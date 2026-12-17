using System.Text;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    private const int NamedOverviewCharacters = 1500;
    private const int NamedOverviewChunks = 32;

    internal sealed record NamedFileSelection(long Id, string Name, string Path, string Hash, bool Previous);

    private NamedFileSelection? ResolveNamedFile(string name, IReadOnlyCollection<string> sources, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureSchema();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open();
            connection.CreateCollation("parux_named_file_ordinal", StringComparer.OrdinalIgnoreCase.Compare);
            using SqliteCommand command = connection.CreateCommand();
            // Count at most two names inside the enabled source scope. A duplicate
            // indexed basename must not turn a single-file request into a comparison.
            command.CommandText = @"SELECT f.id,f.name,f.path,f.hash,f.previous_indexed_version
FROM kn_searchable_files f WHERE f.name=$name COLLATE parux_named_file_ordinal"
                + AppendSourceRestriction(command, sources, "f") + " LIMIT 2;";
            command.Parameters.AddWithValue("$name", name);
            using SqliteDataReader reader = command.ExecuteReader();
            if (!DocumentSearchReadFence.ReadCurrent(reader.Read, ct)) return null;
            var exact = new NamedFileSelection(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt64(4) != 0);
            return DocumentSearchReadFence.ReadCurrent(reader.Read, ct) ? null : exact;
        }
    }

    internal IReadOnlyList<KnowledgeHit> SearchNamedFile(string query, string name, int topK,
        IReadOnlyCollection<string> sources, CancellationToken ct)
    {
        if (ResolveNamedFile(name, sources, ct) is not { } exact) return Array.Empty<KnowledgeHit>();
        var hits = SearchCore(query, KnowledgeSearchMode.Auto, topK, sources, ct, exact);
        return ResolveNamedFile(name, sources, ct) == exact ? hits : Array.Empty<KnowledgeHit>();
    }

    private static string AppendNamedFileRestriction(SqliteCommand command, NamedFileSelection? namedFile, string alias)
    {
        if (namedFile is null) return string.Empty;
        command.Parameters.AddWithValue("$namedFile", namedFile.Id);
        command.Parameters.AddWithValue("$namedFilePath", namedFile.Path);
        command.Parameters.AddWithValue("$namedFileName", namedFile.Name);
        command.Parameters.AddWithValue("$namedFileHash", namedFile.Hash);
        command.Parameters.AddWithValue("$namedFilePrevious", namedFile.Previous ? 1 : 0);
        return " AND " + alias + ".id=$namedFile AND " + alias + ".path=$namedFilePath AND "
            + alias + ".name=$namedFileName AND " + alias + ".hash=$namedFileHash AND "
            + alias + ".previous_indexed_version=$namedFilePrevious";
    }

    /// <summary>Read only the first bounded passage for an exact admitted ordinary file version.</summary>
    internal KnowledgeHit? ReadNamedFileOverview(KnowledgeHit admitted, IReadOnlyCollection<string>? sourceIds,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (admitted.IndexedFileId <= 0 || string.IsNullOrEmpty(admitted.IndexedFileHash)
            || sourceIds is { Count: 0 } || !admitted.Position.ArchiveMemberPath.IsDefaultOrEmpty
            || ArchiveExtractor.IsArchivePath(admitted.FilePath)) return null;
        EnsureSchema();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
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
            while (text.Length < NamedOverviewCharacters && DocumentSearchReadFence.ReadCurrent(reader.Read, ct))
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

            ct.ThrowIfCancellationRequested();
            return first is null || text.Length == 0 ? null : admitted with
            {
                ChunkId = firstChunk, Text = text.ToString(), Position = first, Match = "overview", Score = 1.0, Relevance = null
            };
        }
    }
}
