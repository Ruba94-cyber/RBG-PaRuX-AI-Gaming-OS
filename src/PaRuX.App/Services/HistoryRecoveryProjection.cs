using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Models;

namespace PaRuX.Services;

/// <summary>Rebuild an automatic local recovery candidate without copying any
/// source SQLite pages, schema objects, or unrelated device work.</summary>
internal static class HistoryRecoveryProjection
{
    internal const int MaximumConversationBytes = 64 * 1024 * 1024;
    private const int MaximumComicJournalBytes = 64 * 1024;
    private static readonly JsonDocumentOptions ExactDocument = new() { AllowDuplicateProperties = false, MaxDepth = 64 };
    private static readonly JsonSerializerOptions ExactConversation = new() { AllowDuplicateProperties = false, MaxDepth = 64 };

    internal static void Copy(SqliteConnection source, SqliteConnection target)
    {
        using SqliteTransaction read = source.BeginTransaction(deferred: true);
        using var inspect = Command(source, read, "PRAGMA quick_check;");
        if (!string.Equals(inspect.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
            throw Refused();
        var tables = Inventory(source, read);
        RequireColumns(source, read, "conversations", ["id", "title", "created_utc", "updated_utc", "document_json"]);

        using SqliteTransaction write = target.BeginTransaction();
        using var create = Command(target, write, """
            CREATE TABLE conversations (
                id TEXT PRIMARY KEY, title TEXT NOT NULL, created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL, document_json TEXT NOT NULL
            );
            CREATE INDEX ix_conversations_updated ON conversations(updated_utc DESC);
            """);
        create.ExecuteNonQuery();
        if (!CopyOrdinaryParents(source, read, target, write)) throw Refused();
        if (tables.Contains("local_chat_computer_use")) CopyLocalReceipts(source, read, target, write);
        if (tables.Contains("local_comic_panel_journal")) CopyPendingJournals(source, read, target, write);
        // Existing local recovery intentionally discards transient storyboard
        // render selections; its separate Core job store is not this snapshot.
        write.Commit();
    }

    private static HashSet<string> Inventory(SqliteConnection source, SqliteTransaction read)
    {
        using var command = Command(source, read, """
            SELECT type,name,rootpage FROM main.sqlite_master
            WHERE type IN ('table','view') AND name NOT GLOB 'sqlite_*' LIMIT 5;
            """);
        using var rows = command.ExecuteReader();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
            if (rows.GetString(0) != "table" || rows.GetInt64(2) <= 0 ||
                rows.GetString(1) is not ("conversations" or "local_chat_computer_use" or
                    "local_comic_panel_journal" or "local_story_render_resume") || !tables.Add(rows.GetString(1)))
                throw Refused();
        if (!tables.Contains("conversations")) throw Refused();
        return tables;
    }

    private static void RequireColumns(SqliteConnection source, SqliteTransaction read, string table,
        string[] required) => _ = ReadColumns(source, read, table, required);

    private static bool ReadColumns(SqliteConnection source, SqliteTransaction read, string fixedTable,
        string[] required, string? optional = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var command = Command(source, read,
            "SELECT name, hidden FROM pragma_table_xinfo($table,'main');");
        command.Parameters.AddWithValue("$table", fixedTable);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            string column = rows.GetString(0);
            if (rows.GetInt64(1) != 0 || !seen.Add(column) ||
                (!required.Contains(column, StringComparer.Ordinal) && column != optional))
                throw Refused();
        }
        if (!required.All(seen.Contains)) throw Refused();
        return optional is not null && seen.Contains(optional);
    }

    private static bool CopyOrdinaryParents(SqliteConnection source, SqliteTransaction read,
        SqliteConnection target, SqliteTransaction write)
    {
        using (var identity = Command(source, read, """
            SELECT 1 FROM main.conversations NOT INDEXED
            GROUP BY id COLLATE BINARY HAVING COUNT(*) > 1 OR id IS NULL LIMIT 1;
            """))
            if (identity.ExecuteScalar() is not null) throw Refused();

        using var select = Command(source, read, """
            SELECT CASE WHEN typeof(document_json)='text'
                AND length(CAST(document_json AS BLOB)) BETWEEN 1 AND $max
                THEN document_json END, id, title, created_utc, updated_utc
            FROM main.conversations NOT INDEXED;
            """);
        select.Parameters.AddWithValue("$max", MaximumConversationBytes);
        using var insert = Command(target, write, """
            INSERT INTO conversations (id,title,created_utc,updated_utc,document_json)
            VALUES ($id,$title,$created,$updated,$json);
            """);
        string[] names = ["$id", "$title", "$created", "$updated", "$json"];
        foreach (string name in names) insert.Parameters.Add(name, SqliteType.Text);
        using var rows = select.ExecuteReader();
        bool copied = false;
        while (rows.Read())
        {
            // An uninspectably large document might be ordinary. Do not lose
            // it by quietly pretending a size check proved it was private.
            if (rows.GetValue(0) is not string document) throw Refused();
            if (!DesktopChatWireHistory.HasShareablePrivacyMarker(document)) continue;
            if (rows.GetValue(1) is not string id || string.IsNullOrWhiteSpace(id)) throw Refused();
            using (var exact = JsonDocument.Parse(document, ExactDocument))
            {
                var root = exact.RootElement;
                if (!root.TryGetProperty(nameof(Conversation.Id), out var key) || key.ValueKind != JsonValueKind.String
                    || !string.Equals(key.GetString(), id, StringComparison.Ordinal)
                    || !root.TryGetProperty(nameof(Conversation.Messages), out var messages)
                    || messages.ValueKind != JsonValueKind.Array
                    || root.EnumerateObject().Any(p => (p.Name.Equals(nameof(Conversation.Id), StringComparison.OrdinalIgnoreCase)
                        && !p.NameEquals(nameof(Conversation.Id))) ||
                        (p.Name.Equals(nameof(Conversation.Messages), StringComparison.OrdinalIgnoreCase)
                        && !p.NameEquals(nameof(Conversation.Messages)))))
                    throw Refused();
            }
            for (int i = 0; i < 4; i++)
            {
                if (rows.GetValue(i + 1) is not string value) throw Refused();
                insert.Parameters[i].Value = value;
            }
            insert.Parameters[4].Value = document;
            if (insert.ExecuteNonQuery() != 1) throw Refused();
            copied = true;
        }
        return copied;
    }

    private static void CopyLocalReceipts(SqliteConnection source, SqliteTransaction read,
        SqliteConnection target, SqliteTransaction write)
    {
        bool scoped = ReadColumns(source, read, "local_chat_computer_use",
            ["conversation_id", "message_id", "attempt_id", "result_json"], "reply_scope");
        // Production hydration never opens unscoped legacy rows.
        if (!scoped) return;
        using var select = Command(source, read, """
            SELECT conversation_id,message_id,attempt_id,reply_scope,
                CASE WHEN typeof(result_json)='text' AND length(CAST(result_json AS BLOB)) BETWEEN 1 AND 131072
                    THEN result_json END
            FROM main.local_chat_computer_use NOT INDEXED
            WHERE typeof(reply_scope)='text' AND length(reply_scope)=32 AND reply_scope NOT GLOB '*[^0-9a-f]*'
            ORDER BY rowid;
            """);
        using var insert = Command(target, write, LocalChatComputerUseArchive.TableSchema);
        insert.ExecuteNonQuery();
        insert.CommandText = """
            INSERT INTO local_chat_computer_use(conversation_id,message_id,attempt_id,reply_scope,result_json)
            VALUES ($chat,$message,$attempt,$scope,$result);
            """;
        foreach (string name in new[] { "$chat", "$message", "$attempt", "$scope", "$result" })
            insert.Parameters.Add(name, SqliteType.Text);

        using var parent = Parent(target, write);
        using var rows = select.ExecuteReader();
        while (rows.Read())
        {
            if (rows.GetValue(0) is not string chat) throw Refused();
            parent.Parameters[0].Value = chat;
            if (parent.ExecuteScalar() is not string document) continue;
            if (rows.GetValue(1) is not string message || rows.GetValue(2) is not string attempt
                || !Guid.TryParseExact(attempt, "N", out Guid attemptId) || attemptId == Guid.Empty
                || rows.GetValue(3) is not string scope || rows.GetValue(4) is not string result
                || result.Length > LocalChatComputerUseArchive.MaximumResultChars
                || JsonSerializer.Deserialize<Conversation>(document, ExactConversation) is not { IsIncognito: false } owner
                || owner.Id != chat || owner.Messages is null)
                throw Refused();

            ChatMessage? reply = owner.Messages.FirstOrDefault(m => m?.MessageId == message);
            if (reply is not { Content: { } content }) throw Refused();
            var receipt = new LocalChatComputerUseOutcome(attemptId, result) { CompletedReplyScope = scope };
            reply.LocalComputerUseReceipt = receipt;
            if (!ChatComputerUseReceipt.OwnsDisplayedReceipt(owner, reply)
                || !ChatComputerUseReceipt.HasExactWriteScope(chat, message, content, receipt))
                throw Refused();
            using var parsed = JsonDocument.Parse(result, ExactDocument);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object
                || ComputerUseGuiReceiptPresenter.BuildLine("computer-use", result) is null)
                throw Refused();

            for (int i = 0; i < 5; i++) insert.Parameters[i].Value = rows.GetString(i);
            if (insert.ExecuteNonQuery() != 1) throw Refused();
        }
    }

    private static void CopyPendingJournals(SqliteConnection source, SqliteTransaction read,
        SqliteConnection target, SqliteTransaction write)
    {
        RequireColumns(source, read, "local_comic_panel_journal", ["chat_id", "revision_id", "document_json"]);
        using var select = Command(source, read, """
            SELECT chat_id,revision_id,
                CASE WHEN typeof(document_json)='blob' AND length(document_json) BETWEEN 1 AND $max
                    THEN document_json END
            FROM main.local_comic_panel_journal NOT INDEXED;
            """);
        select.Parameters.AddWithValue("$max", MaximumComicJournalBytes);
        using var insert = Command(target, write, ComicPanelJournal.TableSchema);
        insert.ExecuteNonQuery();
        insert.CommandText = """
            INSERT INTO local_comic_panel_journal(chat_id,revision_id,document_json) VALUES ($chat,$revision,$blob);
            """;
        insert.Parameters.Add("$chat", SqliteType.Text);
        insert.Parameters.Add("$revision", SqliteType.Text);
        insert.Parameters.Add("$blob", SqliteType.Blob);
        using var parent = Parent(target, write);
        using var rows = select.ExecuteReader();
        while (rows.Read())
        {
            if (rows.GetValue(0) is not string chat) throw Refused();
            parent.Parameters[0].Value = chat;
            if (parent.ExecuteScalar() is not string document) continue;
            if (rows.GetValue(1) is not string revision || rows.GetValue(2) is not byte[] original
                || !ComicPanelJournal.CanRecoverExactJournal(target, write, chat, revision, document, original))
                throw Refused();
            insert.Parameters[0].Value = chat;
            insert.Parameters[1].Value = revision;
            insert.Parameters[2].Value = original;
            if (insert.ExecuteNonQuery() != 1) throw Refused();
        }
    }

    private static SqliteCommand Parent(SqliteConnection target, SqliteTransaction write)
    {
        var query = Command(target, write, "SELECT document_json FROM conversations WHERE id=$id COLLATE BINARY;");
        query.Parameters.Add("$id", SqliteType.Text);
        return query;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction transaction, string sql)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static IOException Refused() => new("History recovery could not preserve the exact supported ordinary records.");
}
