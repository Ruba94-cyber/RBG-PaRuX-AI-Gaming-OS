using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Server-owned conversation storage, so Windows and any paired device converge on
/// one logical history for retained conversations. Besides the top-level privacy
/// marker, this store treats the document as opaque and does not share message
/// or attachment types with the clients.
///
/// This is last-write-wins by UpdatedUtc, not a merge/CRDT system - correct for a
/// single-user, LAN-only 1.0 where the desktop and the owner's own paired devices
/// never truly race, but it will silently prefer the later write if they ever do.
/// </summary>
public sealed partial class ConversationStore
{
    private static readonly object Gate = new();
    private bool _initialized;
    private readonly string _databaseDirectory;

    public ConversationStore() : this(ServerState.StateDirectory) { }

    /// <summary>
    /// Test-only entry point (see BackupServiceTests) so backup/restore tests can point this store
    /// at an isolated temp directory instead of the real %LOCALAPPDATA%\PaRuX\server - restore is
    /// destructive, so a test must never be able to touch the user's live conversations.db.
    /// Production code always goes through the parameterless constructor (the DI singleton
    /// registered in Program.cs), which resolves to the real ServerState.StateDirectory exactly as
    /// before this overload existed.
    /// </summary>
    public ConversationStore(string databaseDirectory) => _databaseDirectory = databaseDirectory;

    private string DatabasePath => Path.Combine(_databaseDirectory, "conversations.db");

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(_databaseDirectory);
        var connection = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(DatabasePath,
            SqliteOpenMode.ReadWriteCreate, SqliteCacheMode.Shared));
        connection.Open();
        EnsureSchema(connection);
        return connection;
    }

    private void EnsureSchema(SqliteConnection connection)
    {
        lock (Gate)
        {
            if (_initialized && SqliteSchemaGuard.HasAllTables(connection, "conversations", "conversation_media_refs")) return;
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS conversations (
    id TEXT PRIMARY KEY,
    title TEXT NOT NULL,
    created_utc TEXT NOT NULL,
    updated_utc TEXT NOT NULL,
    document_json TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_conversations_updated ON conversations(updated_utc DESC);" + ConversationMediaSchema;
            command.ExecuteNonQuery();
            _initialized = true;
        }
    }

    // SQLite validates the whole document before inspecting its top-level keys.
    // Old Android documents omit this field. Canonical false is the only explicit
    // value that may join shared history. Never expose legacy private rows just
    // because earlier releases accepted them unconditionally.
    internal static string IsRetainedSql(string document) => $"""
        CASE
        WHEN json_valid({document}) <> 1 THEN 0
        WHEN json_type({document}) <> 'object' THEN 0
        ELSE (SELECT count(*) = 0 OR
                     (count(*) = 1 AND max(key = 'IsIncognito' AND type = 'false') = 1)
              FROM json_each({document}) WHERE key = 'IsIncognito' COLLATE NOCASE)
        END
        """;

    public List<ConversationSummary> List()
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT id, title, created_utc, updated_utc FROM conversations WHERE {IsRetainedSql("document_json")} ORDER BY updated_utc DESC;";
            using SqliteDataReader reader = command.ExecuteReader();
            var result = new List<ConversationSummary>();
            while (reader.Read())
            {
                result.Add(new ConversationSummary
                {
                    Id = reader.GetString(0),
                    Title = reader.GetString(1),
                    CreatedUtc = DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                    UpdatedUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime()
                });
            }
            return result;
        }
    }

    public ConversationDocument? Get(string id)
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT id, title, created_utc, updated_utc, document_json FROM conversations WHERE id = $id AND {IsRetainedSql("document_json")};";
            command.Parameters.AddWithValue("$id", id);
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            return new ConversationDocument
            {
                Id = reader.GetString(0),
                Title = reader.GetString(1),
                CreatedUtc = DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                UpdatedUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
                DocumentJson = reader.GetString(4)
            };
        }
    }

    // Import must leave existing IDs alone, even when the shared history API cannot
    // see them. This is not a shared lookup or a way to disclose their contents.
    internal bool ContainsStoredId(string id)
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM conversations WHERE id = $id);";
            command.Parameters.AddWithValue("$id", id);
            return (long)command.ExecuteScalar()! != 0;
        }
    }

    /// <summary>Upserts only retained history. Callers decide whether a push is worthwhile.</summary>
    public ConversationDocument Save(string id, ConversationUpsertRequest request)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("A conversation id is required.");
        if (string.IsNullOrWhiteSpace(request.DocumentJson)) throw new InvalidDataException("documentJson is required.");

        DateTime created = request.CreatedUtc == default ? DateTime.UtcNow : request.CreatedUtc;
        DateTime updated = request.UpdatedUtc == default ? DateTime.UtcNow : request.UpdatedUtc;
        string title = string.IsNullOrWhiteSpace(request.Title) ? "New chat" : request.Title;

        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $@"
INSERT INTO conversations(id, title, created_utc, updated_utc, document_json)
SELECT $id, $title, $created, $updated, $json WHERE {IsRetainedSql("$json")}
ON CONFLICT(id) DO UPDATE SET
    title = excluded.title,
    updated_utc = excluded.updated_utc,
    document_json = excluded.document_json
WHERE {IsRetainedSql("conversations.document_json")};";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$created", created.ToString("O"));
            command.Parameters.AddWithValue("$updated", updated.ToString("O"));
            command.Parameters.AddWithValue("$json", request.DocumentJson);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidDataException("This conversation is not eligible for shared history.");
        }

        return new ConversationDocument { Id = id, Title = title, CreatedUtc = created, UpdatedUtc = updated, DocumentJson = request.DocumentJson };
    }

    /// <summary>Rename only the exact existing retained document, without a client
    /// read/re-encode/write round trip. Unknown message and attachment fields are opaque.</summary>
    internal bool RenameRetained(string id, string? title)
    {
        title = title?.Trim();
        if (string.IsNullOrWhiteSpace(id) || title is null || title.Length is 0 or > 120 || title.Any(char.IsControl))
            throw new InvalidDataException("A valid conversation title is required.");

        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            // The one statement observes the latest row and preserves ordering, timestamps,
            // media links and every nested property. Ambiguous top-level aliases are not repaired.
            command.CommandText = $"""
                UPDATE conversations SET title = $title, document_json = json_set(document_json, '$.Title', $title)
                WHERE id = $id AND CASE WHEN {IsRetainedSql("document_json")} THEN
                    (SELECT count(*) = 0 OR (count(*) = 1 AND max(key = 'Title' AND type = 'text') = 1)
                     FROM json_each(document_json) WHERE key = 'Title' COLLATE NOCASE)
                ELSE 0 END;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$title", title);
            return command.ExecuteNonQuery() == 1;
        }
    }

    public bool Delete(string id)
    {
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM conversations WHERE id = $id AND {IsRetainedSql("document_json")};";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() > 0;
        }
    }

    // ------------------------------------------------------------------
    // Backup/restore support (see BackupService). Additive only - nothing
    // above this point changed to support it.
    // ------------------------------------------------------------------

    /// <summary>
    /// Snapshots the live database into destinationPath using SQLite's own online backup API
    /// (not a raw file copy), so a concurrent WAL writer can never hand back a torn/inconsistent
    /// copy - the same approach HistoryStore already uses for its own daily backups.
    /// </summary>
    public void BackupDatabaseTo(string destinationPath)
    {
        lock (Gate)
        {
            SqliteSchemaGuard.ThrowIfInitializedDatabaseIsMissing(DatabasePath, _initialized);
            using SqliteConnection source = Open();
            if (File.Exists(destinationPath)) File.Delete(destinationPath);
            using var destination = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(destinationPath, SqliteOpenMode.ReadWriteCreate));
            destination.Open();
            source.BackupDatabase(destination);
            // Release only this backup destination's pool. A backup must never tear down pooled
            // connections belonging to unrelated PaRuX stores that are concurrently serving work.
            SqlitePoolIsolation.ReleaseBackupDestination(destination);
        }
    }

    /// <summary>
    /// Restore-only: atomically replaces this store's entire database with sourceFilePath's
    /// content. Used solely by BackupService's all-or-nothing restore flow, after the incoming
    /// file has already been validated as a well-formed SQLite database. Clears the native
    /// connection pool first so the old file is never locked, writes through a temp file + a
    /// single File.Move so a crash mid-copy can never leave a half-written database in place, and
    /// drops any stale WAL/SHM sidecars left over from the previous database (they describe
    /// different page content and must never be replayed against the new file).
    /// </summary>
    public void ReplaceDatabaseFile(string sourceFilePath)
    {
        lock (Gate)
        {
            SqliteDatabaseFileReplacer.Replace(DatabasePath, _databaseDirectory, sourceFilePath);
            _initialized = false; // let EnsureSchema re-assert PRAGMA journal_mode=WAL on next Open()
        }
    }
}
