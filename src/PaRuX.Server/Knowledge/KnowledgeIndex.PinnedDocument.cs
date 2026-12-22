using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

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
    // Existing name-only pins keep their original independent index behavior.
    // Exact-copy batches cannot publish a stitched result after index replacement.
    internal T? WithExactWorkspacePinRead<T>(Func<Func<bool>, T?> read) where T : class
    {
        EnsureSchema();
        using SqliteConnection db = Open();
        long ReadVersion()
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA data_version;";
            return (long)cmd.ExecuteScalar()!;
        }

        long version = ReadVersion();
        bool IsCurrent() => ReadVersion() == version;
        T? value = read(IsCurrent);
        return IsCurrent() ? value : null;
    }

    private sealed record ExactWorkspacePinRow(IndexedFile File, bool Previous, bool Truncated,
        long FirstPassageId, long LastPassageId, string? DatabaseEpoch, long ContentRevision);

    // Rematerialization is covered by the AUTOINCREMENT endpoints. Supported
    // in-place repairs may only change a body citation; protect those and any
    // other body-text/position edit without backfilling the existing index.
    // Header (ord=0) and vector-only updates do not change prompt passages.
    private static void EnsureWorkspacePinContentRevisions(SqliteConnection db) => Exec(db, """
        CREATE TABLE IF NOT EXISTS kn_pin_content_revision (file_id INTEGER PRIMARY KEY, revision INTEGER NOT NULL);
        CREATE TRIGGER IF NOT EXISTS kn_pin_body_update AFTER UPDATE OF
            file_id, ord, text, heading, page, sheet, cell_range, slide, char_offset, archive_member_path ON kn_chunks
        WHEN (OLD.ord>0 OR NEW.ord>0)
          AND (OLD.file_id IS NOT NEW.file_id OR OLD.ord IS NOT NEW.ord OR OLD.text IS NOT NEW.text
            OR OLD.heading IS NOT NEW.heading OR OLD.page IS NOT NEW.page OR OLD.sheet IS NOT NEW.sheet
            OR OLD.cell_range IS NOT NEW.cell_range OR OLD.slide IS NOT NEW.slide
            OR OLD.char_offset IS NOT NEW.char_offset OR OLD.archive_member_path IS NOT NEW.archive_member_path)
        BEGIN
            INSERT INTO kn_pin_content_revision(file_id,revision) SELECT OLD.file_id,1 WHERE OLD.ord>0
                ON CONFLICT(file_id) DO UPDATE SET revision=revision+1;
            INSERT INTO kn_pin_content_revision(file_id,revision) SELECT NEW.file_id,1
                WHERE NEW.ord>0 AND (OLD.ord<=0 OR OLD.file_id IS NOT NEW.file_id)
                ON CONFLICT(file_id) DO UPDATE SET revision=revision+1;
        END;
        CREATE TRIGGER IF NOT EXISTS kn_pin_file_delete AFTER DELETE ON kn_files BEGIN
            DELETE FROM kn_pin_content_revision WHERE file_id=OLD.id;
        END;
        """);

    // In the explicit owner picker only. The bounded relative label lives on
    // this reply, never in the saved pin or the model-facing content.
    internal IReadOnlyList<PinnableDocumentDto> DescribeWorkspacePinCopies(IReadOnlyList<IndexedFile> selections,
        IReadOnlyDictionary<string, WorkspacePinRegistration> registered)
    {
        if (selections.Count == 0) return [];
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection db = Open();
            using SqliteTransaction read = db.BeginTransaction(deferred: true);
            var results = new List<PinnableDocumentDto>();
            foreach (IndexedFile selected in selections.Take(20))
            {
                if (!registered.TryGetValue(selected.SourceId, out var source)
                    || ReadWorkspacePinRow(db, read, source.Id, selected.Id) is not { Previous: false } row
                    || row.File != selected || WorkspacePinFacts(source, row, projectionBound: true) is not { } exact)
                    continue;
                results.Add(new()
                {
                    Name = row.File.Name, SourceId = source.Id, SizeBytes = row.File.Size,
                    ExactPinName = WorkspaceIndexedPinIdentity.BuildProjectionBound(row.File.Id, exact.Fingerprint),
                    PickerLabel = exact.Relative
                });
            }
            return results;
        }
    }

    internal IReadOnlyList<IndexedPassage>? ReadExactWorkspacePin(WorkspacePinRegistration source,
        PinnedDocumentRef pin, out bool previous, out bool clipped, out bool conflicting)
    {
        previous = clipped = conflicting = false;
        if (pin.SourceId != source.Id || !WorkspaceIndexedPinIdentity.IsPlainName(pin.ExactDisplayName)
            || !WorkspaceIndexedPinIdentity.TryRead(pin.Name, out long fileId, out string? fingerprint, out bool projectionBound))
            return null;
        EnsureSchema();
        lock (_gate)
        {
            using SqliteConnection db = Open();
            using SqliteTransaction read = db.BeginTransaction(deferred: true);
            if (ReadWorkspacePinRow(db, read, source.Id, fileId, projectionBound) is not { } row
                || row.File.Name != pin.ExactDisplayName || WorkspacePinFacts(source, row, projectionBound) is not { } exact
                || exact.Fingerprint != fingerprint)
                return null;
            if (row.Previous) { previous = true; return null; }
            var passages = ReadPinPrefix(db, read, fileId, out bool readClipped, out conflicting);
            clipped = passages is { Count: > 0 } && (row.Truncated || readClipped);
            return passages;
        }
    }

    private static ExactWorkspacePinRow? ReadWorkspacePinRow(SqliteConnection db, SqliteTransaction snapshot,
        string source, long fileId, bool projectionBound = true)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.Transaction = snapshot;
        // The writers rematerialize passages with new AUTOINCREMENT IDs.
        // Match their committed generation in this same SQLite read snapshot,
        // using two indexed endpoint lookups, not a document read or a clock.
        // The existing per-database epoch (not its global vector revision)
        // separates identical numeric IDs in independent index databases.
        // Re-embedding does not replace passages; path/name rewrites already
        // change the independently bound file identity.
        cmd.CommandText = """
            SELECT f.id,f.source_id,f.path,f.name,f.hash,f.mtime_ticks,f.size,
                f.previous_indexed_version,f.projection_truncated IS 1,
                CASE WHEN $projection THEN COALESCE((SELECT id FROM kn_chunks WHERE file_id=f.id AND ord>0 ORDER BY id LIMIT 1),0) ELSE 0 END,
                CASE WHEN $projection THEN COALESCE((SELECT id FROM kn_chunks WHERE file_id=f.id AND ord>0 ORDER BY id DESC LIMIT 1),0) ELSE 0 END,
                CASE WHEN $projection THEN (SELECT epoch FROM kn_vector_revision WHERE id=1) END,
                CASE WHEN $projection THEN COALESCE((SELECT revision FROM kn_pin_content_revision WHERE file_id=f.id),0) ELSE 0 END
            FROM kn_searchable_files f WHERE f.id=$id AND f.source_id=$source COLLATE BINARY;
            """;
        cmd.Parameters.AddWithValue("$projection", projectionBound ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", fileId);
        cmd.Parameters.AddWithValue("$source", source);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var file = new IndexedFile(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.GetString(4), r.GetInt64(5), r.GetInt64(6));
        var row = new ExactWorkspacePinRow(file, r.GetInt64(7) != 0, r.GetInt64(8) != 0, r.GetInt64(9), r.GetInt64(10),
            r.IsDBNull(11) ? null : r.GetString(11), r.GetInt64(12));
        return r.Read() ? null : row;
    }

    private static (string Relative, string Fingerprint)? WorkspacePinFacts(WorkspacePinRegistration source,
        ExactWorkspacePinRow row, bool projectionBound)
    {
        IndexedFile file = row.File;
        if ((projectionBound && (row.FirstPassageId <= 0 || row.LastPassageId < row.FirstPassageId || row.ContentRevision < 0
                || row.DatabaseEpoch is not { Length: 32 } epoch || !epoch.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterUpper(c))))
            || file.Id <= 0 || file.SourceId != source.Id || !WorkspaceIndexedPinIdentity.IsPlainName(file.Name)
            || file.Size < 0 || file.Hash.Length != 64 || !file.Hash.All(char.IsAsciiHexDigit)
            || !RagStore.IsDocumentProjectionInside(source.Folder, file.Path)
            || !DateTime.TryParseExact(source.AddedUtc, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var added) || added.Kind != DateTimeKind.Utc)
            return null;
        string relative = Path.GetRelativePath(source.Folder, file.Path);
        if (relative.Length is 0 or > 300 || Path.GetFileName(relative) != file.Name
            || relative.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return null;

        // A legacy v1 pin's stored fingerprint names only a file identity.
        // Keep it distinguishable and never silently rewrite or upgrade it.
        // V2 also binds the committed passage generation; sources and passage
        // IDs stay in Core, and no document content is read by this selector.
        string[] fields = [
            projectionBound ? "parux-workspace-pin-v2" : "parux-workspace-pin-v1",
            source.Id, source.Folder, source.AddedUtc, file.Path, file.Name,
            file.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            file.Size.ToString(System.Globalization.CultureInfo.InvariantCulture), file.Hash.ToLowerInvariant()
        ];
        byte[] record = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(projectionBound
            ? [.. fields, row.DatabaseEpoch!, row.FirstPassageId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                row.LastPassageId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                row.ContentRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)] : fields);
        string fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(record));
        return (relative, fingerprint);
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
