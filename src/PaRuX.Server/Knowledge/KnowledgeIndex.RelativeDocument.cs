using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    private sealed record RelativeDocumentSelection(string SourceId, NamedFileSelection File);

    internal IReadOnlyList<KnowledgeHit> SearchRelativeDocument(string query, DocumentRelativeFileSelector selection,
        int topK, IReadOnlyDictionary<string, string> enabledRoots,
        Func<IReadOnlyList<KnowledgeHit>, IReadOnlyList<KnowledgeHit>> finalize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (enabledRoots.Count == 0 || ArchiveExtractor.IsArchivePath(selection.FileName)) return Array.Empty<KnowledgeHit>();
        EnsureSchema();
        // Keep one SQLite observer across ranking and final evidence shaping.
        // No read transaction or index gate is held across an embedding adapter.
        using SqliteConnection connection = Open();
        long ReadVersion()
        {
            ct.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA data_version;";
            return (long)command.ExecuteScalar()!;
        }

        long before = ReadVersion();
        RelativeDocumentSelection? exact = Resolve();
        if (exact is null || ReadVersion() != before) return Array.Empty<KnowledgeHit>();
        var hits = SearchCore(query, KnowledgeSearchMode.Auto, topK, [exact.SourceId], ct, exact.File);
        ct.ThrowIfCancellationRequested();
        if (hits.Count == 0 || !Matches(hits, exact) || ReadVersion() != before)
            return Array.Empty<KnowledgeHit>();
        var result = finalize(hits);
        ct.ThrowIfCancellationRequested();
        return Matches(result, exact) && ReadVersion() == before && Resolve() == exact && ReadVersion() == before
            ? result : Array.Empty<KnowledgeHit>();

        RelativeDocumentSelection? Resolve()
        {
            RelativeDocumentSelection? matched = null;
            using var command = connection.CreateCommand();
            // Ordinal source/path matches the existing UNIQUE(source_id,path)
            // lookup; never search by path suffix or another root's filename.
            command.CommandText = @"SELECT f.id,f.name,f.path,f.hash,f.previous_indexed_version
FROM kn_searchable_files f WHERE f.source_id=$source COLLATE BINARY AND f.path=$path COLLATE BINARY LIMIT 2;";
            SqliteParameter source = command.Parameters.AddWithValue("$source", string.Empty);
            SqliteParameter path = command.Parameters.AddWithValue("$path", string.Empty);
            foreach (var (id, folder) in enabledRoots)
            {
                ct.ThrowIfCancellationRequested();
                if (selection.Project(folder) is not { } expected) return null;
                source.Value = id;
                path.Value = expected;
                using SqliteDataReader reader = command.ExecuteReader();
                if (!DocumentSearchReadFence.ReadCurrent(reader.Read, ct)) continue;
                long key = reader.GetInt64(0);
                string name = reader.GetString(1), exactPath = reader.GetString(2), hash = reader.GetString(3);
                if (matched is not null || key <= 0 || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)
                    || !string.Equals(name, selection.FileName, StringComparison.Ordinal)
                    || !string.Equals(exactPath, expected, StringComparison.Ordinal)) return null;
                matched = new(id, new NamedFileSelection(key, name, exactPath, hash, reader.GetInt64(4) != 0));
                if (DocumentSearchReadFence.ReadCurrent(reader.Read, ct)) return null;
            }
            return matched;
        }

        static bool Matches(IReadOnlyList<KnowledgeHit> rows, RelativeDocumentSelection admitted) =>
            rows.All(hit => hit.IndexedSourceId == admitted.SourceId && hit.IndexedFileId == admitted.File.Id
                && hit.FilePath == admitted.File.Path && hit.FileName == admitted.File.Name
                && hit.IndexedFileHash == admitted.File.Hash && hit.IsPreviousIndexedVersion == admitted.File.Previous
                && hit.Position.ArchiveMemberPath.IsDefaultOrEmpty);
    }
}
