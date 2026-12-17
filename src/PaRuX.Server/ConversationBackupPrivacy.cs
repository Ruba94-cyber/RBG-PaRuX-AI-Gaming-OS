using Microsoft.Data.Sqlite;

namespace PaRuX.Server;

/// <summary>Project an already-owned backup copy to a fresh transferable retained-history database.</summary>
internal static class ConversationBackupPrivacy
{
    private const string LocalReceiptTable = "local_chat_computer_use";

    // Never ship SQL, indexes, free pages or auxiliary values copied from the original schema.
    private sealed record Table(string Name, string Columns, int IntegerColumns, string Schema);

    private static readonly Table[] Tables =
    [
        new("conversations", "id,title,created_utc,updated_utc,document_json", 0, """
            CREATE TABLE conversations (
                id TEXT PRIMARY KEY, title TEXT NOT NULL, created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL, document_json TEXT NOT NULL
            );
            CREATE INDEX ix_conversations_updated ON conversations(updated_utc DESC);
            """),
        new("conversation_media_refs", "sequence,conversation_id,device_id,job_id", 1,
            ConversationStore.ConversationMediaSchema),
        new(LocalReceiptTable, "conversation_id,message_id,attempt_id,result_json", 0, """
            CREATE TABLE local_chat_computer_use (
                conversation_id TEXT NOT NULL, message_id TEXT NOT NULL,
                attempt_id TEXT NOT NULL CHECK(length(attempt_id)=32),
                result_json TEXT NOT NULL CHECK(length(result_json) BETWEEN 1 AND 32768),
                PRIMARY KEY(conversation_id, message_id),
                FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE
            );
            """),
    ];

    // These are recognized schema shapes, not export selections. Retaining them
    // in the source must neither block a portable export nor leak device-only
    // panel attempts, tombstones or storyboard resume into the newly created target.
    private static readonly (string Name, string Columns)[] DeviceOnly =
    [
        ("local_comic_panel_journal", "chat_id,revision_id,document_json"),
        ("local_story_render_resume", "conversation_id,attempt_id,board_sha256,selected_revisions_json,next_only"),
    ];

    /// <summary>A portable import must not supply device-only comic, storyboard or scoped receipt
    /// state. The file is already isolated in restore staging. Private rollback does not use this path.</summary>
    internal static void PreparePortableImport(string stagedPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RefuseSidecars(stagedPath);
        bool hasLocalPrivacyTable;
        string immutableSource = new Uri(Path.GetFullPath(stagedPath)).AbsoluteUri + "?immutable=1";
        try
        {
            using var source = Open(immutableSource, SqliteOpenMode.ReadOnly);
            using var probe = source.CreateCommand();
            probe.CommandText = "PRAGMA trusted_schema=OFF;";
            probe.ExecuteNonQuery();
            probe.CommandText = """
                SELECT 1 FROM pragma_table_list WHERE schema='main'
                AND name COLLATE NOCASE IN ('local_comic_panel_journal', 'local_comic_panel_deletions',
                    'local_story_render_resume', 'local_chat_computer_use') LIMIT 1;
                """;
            hasLocalPrivacyTable = probe.ExecuteScalar() is not null;
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException("The portable conversation backup is not a readable database.", ex);
        }
        // Rebuild exact known journal layouts with existing privacy projection,
        // never importing its schema or bytes. Alias, view, an unrecognized local
        // deletion table or unfamiliar extra layouts are refused by ReviewTables.
        if (hasLocalPrivacyTable) FilterStagedExport(stagedPath, ct);
    }

    internal static void FilterStagedExport(string stagedPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RefuseSidecars(stagedPath);
        string cleanPath = stagedPath + "." + Guid.NewGuid().ToString("N") + ".retained";
        // Reserve only our unique sibling before opening SQLite, so cleanup never
        // deletes a path we failed to acquire.
        using (FileStream reserved = new(cleanPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            // The owned staging clone has no sidecars and cannot have a live
            // writer. Immutable URI mode does not create WAL/SHM files even
            // when the copied database header records WAL mode.
            string immutableSource = new Uri(Path.GetFullPath(stagedPath)).AbsoluteUri + "?immutable=1";
            using (var source = Open(immutableSource, SqliteOpenMode.ReadOnly))
            using (var target = Open(cleanPath, SqliteOpenMode.ReadWrite))
            {
                using var inspect = source.CreateCommand();
                inspect.CommandText = "PRAGMA trusted_schema=OFF;";
                inspect.ExecuteNonQuery();
                using var output = target.CreateCommand();
                output.CommandText = "PRAGMA journal_mode=DELETE;";
                if (!string.Equals(output.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A standalone conversation export could not be prepared.");
                output.CommandText = "PRAGMA foreign_keys=ON;";
                output.ExecuteNonQuery();

                using SqliteTransaction read = source.BeginTransaction(deferred: true);
                var (present, hasScopedReceipts) = ReviewTables(source, read);
                using (SqliteCommand identity = source.CreateCommand())
                {
                    identity.Transaction = read;
                    identity.CommandText = """
                        SELECT 1 FROM conversations NOT INDEXED
                        GROUP BY id COLLATE BINARY HAVING COUNT(*) > 1 OR id IS NULL LIMIT 1;
                        """;
                    if (identity.ExecuteScalar() is not null)
                        throw new InvalidDataException("The conversation export contains ambiguous entry identities.");
                }
                using SqliteTransaction write = target.BeginTransaction();
                foreach (Table table in Tables)
                {
                    if (!present.Contains(table.Name)) continue;
                    ct.ThrowIfCancellationRequested();
                    CopyRows(source, read, target, write, table, hasScopedReceipts, ct);
                }
                ct.ThrowIfCancellationRequested();
                write.Commit();
            }

            ct.ThrowIfCancellationRequested();
            RefuseSidecars(stagedPath);
            RefuseSidecars(cleanPath);
            File.Move(cleanPath, stagedPath, overwrite: true);
        }
        finally
        {
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                try { File.Delete(cleanPath + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static void RefuseSidecars(string path)
    {
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            try { _ = File.GetAttributes(path + suffix); }
            catch (FileNotFoundException) { continue; }
            throw new InvalidDataException("The staged conversation export still has a SQLite sidecar.");
        }
    }

    private static void CopyRows(SqliteConnection source, SqliteTransaction read, SqliteConnection target,
        SqliteTransaction write, Table table, bool hasScopedReceipts, CancellationToken ct)
    {
        using var select = source.CreateCommand();
        select.Transaction = read;
        bool parents = table.Name == "conversations";
        select.CommandText = $"SELECT {table.Columns} FROM {table.Name} NOT INDEXED"
            + (parents ? " WHERE " + ConversationStore.IsRetainedSql("document_json")
                : table.Name == LocalReceiptTable && hasScopedReceipts ? " WHERE reply_scope IS NULL" : string.Empty);
        // Unscoped retained rows were historically transferable, but the app cannot
        // hydrate them after its additive migration. Never transfer scoped evidence,
        // even if its scope is malformed or has an unexpected SQLite value type.

        using var insert = target.CreateCommand();
        insert.Transaction = write;
        insert.CommandText = table.Schema;
        insert.ExecuteNonQuery();
        int count = table.Columns.Count(c => c == ',') + 1;
        string[] names = Enumerable.Range(0, count).Select(i => "$p" + i).ToArray();
        // The freshly built target has trusted binary keys. Filter child rows
        // via its indexed retained IDs rather than a quadratic legacy-source scan.
        insert.CommandText = $"INSERT INTO {table.Name} ({table.Columns}) SELECT {string.Join(',', names)}"
            + (parents ? ";" : " WHERE EXISTS (SELECT 1 FROM conversations WHERE id COLLATE BINARY = "
                + (table.Name == "conversation_media_refs" ? "$p1" : "$p0") + " COLLATE BINARY);");
        foreach (string name in names) insert.Parameters.AddWithValue(name, DBNull.Value);

        using SqliteDataReader rows = select.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < count; i++)
            {
                object value = rows.GetValue(i);
                if ((table.IntegerColumns & (1 << i)) != 0 ? value is not long : value is not string)
                    throw new InvalidDataException("The conversation export has an unsupported row layout.");
                insert.Parameters[i].Value = value;
            }
            insert.ExecuteNonQuery();
        }
    }

    private static (HashSet<string> Present, bool HasScopedReceipts) ReviewTables(SqliteConnection db, SqliteTransaction tx)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        bool hasScopedReceipts = false;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT name,type FROM pragma_table_list WHERE schema='main' AND name <> 'sqlite_schema';
            """;
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string name = reader.GetString(0);
                bool known = Tables.Any(table => table.Name == name) || DeviceOnly.Any(table => table.Name == name);
                if (reader.GetString(1) != "table" || !known || !present.Add(name))
                    throw new InvalidDataException("The conversation export has an unsupported table layout.");
            }
        }
        if (!present.Contains("conversations"))
            throw new InvalidDataException("The conversation export has no retained-history table.");

        foreach (var table in Tables.Select(table => (table.Name, table.Columns)).Concat(DeviceOnly))
        {
            if (!present.Contains(table.Name)) continue;
            cmd.CommandText = $"SELECT name,hidden,type,[notnull],pk,dflt_value FROM pragma_table_xinfo('{table.Name}');";
            var columns = new HashSet<string>(StringComparer.Ordinal);
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string name = reader.GetString(0);
                if (reader.GetInt64(1) != 0 || !columns.Add(name))
                    throw new InvalidDataException("The conversation export has an unsupported column layout.");
                if (table.Name != LocalReceiptTable || name != "reply_scope") continue;
                if (!string.Equals(reader.GetString(2), "TEXT", StringComparison.OrdinalIgnoreCase)
                    || reader.GetInt64(3) != 0 || reader.GetInt64(4) != 0 || !reader.IsDBNull(5))
                    throw new InvalidDataException("The conversation export has an unsupported receipt scope layout.");
                hasScopedReceipts = true;
            }
            string expected = table.Name == LocalReceiptTable && hasScopedReceipts
                ? table.Columns + ",reply_scope" : table.Columns;
            if (!columns.SetEquals(expected.Split(',')))
                throw new InvalidDataException("The conversation export has an unsupported column layout.");
        }
        return (present, hasScopedReceipts);
    }
}
