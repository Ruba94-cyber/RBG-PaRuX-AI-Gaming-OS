using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Models;

namespace PaRuX.Services;

/// <summary>Device-local execution evidence kept beside, but not inside, synced Chat documents.</summary>
internal static class LocalChatComputerUseArchive
{
    internal const int MaximumResultChars = 32_768;

    internal const string TableSchema = """
        CREATE TABLE IF NOT EXISTS local_chat_computer_use (
            conversation_id TEXT NOT NULL,
            message_id TEXT NOT NULL,
            attempt_id TEXT NOT NULL CHECK(length(attempt_id)=32),
            result_json TEXT NOT NULL CHECK(length(result_json) BETWEEN 1 AND 32768),
            reply_scope TEXT NULL,
            PRIMARY KEY(conversation_id, message_id),
            FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE
        );
        """;

    internal static void EnsureSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = TableSchema;
        command.ExecuteNonQuery();

        // Pre-scope receipts are retained verbatim, but may not be hydrated:
        // the archived identity alone cannot bind them to the current reply.
        bool hasScope = false;
        using (SqliteCommand columns = connection.CreateCommand())
        {
            columns.Transaction = transaction;
            columns.CommandText = "PRAGMA table_info(local_chat_computer_use);";
            using var rows = columns.ExecuteReader();
            while (rows.Read())
                if (string.Equals(rows.GetString(1), "reply_scope", StringComparison.Ordinal))
                    hasScope = true;
        }
        if (!hasScope)
        {
            command.CommandText = "ALTER TABLE local_chat_computer_use ADD COLUMN reply_scope TEXT NULL;";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal static bool TryRecord(SqliteConnection connection, SqliteTransaction? transaction,
        string conversationId, string messageId, string completedReply, LocalChatComputerUseOutcome outcome)
    {
        if (!ChatComputerUseReceipt.HasExactWriteScope(conversationId, messageId, completedReply, outcome) ||
            outcome.AttemptId == Guid.Empty || outcome.ResultJson is not { Length: > 0 and <= MaximumResultChars })
            return false;
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        // A replay cannot create a deleted conversation or replace its prior evidence.
        // Compare the decoded JSON content as bytes in the same statement that owns
        // the first-write slot, without text collation or ambiguous duplicate reply rows.
        command.CommandText = """
            INSERT INTO local_chat_computer_use(conversation_id,message_id,attempt_id,result_json,reply_scope)
            SELECT $conversation,$message,$attempt,$result,$scope
            WHERE (
                SELECT count(*) = 1 AND count(CASE WHEN
                    json_extract(m.value,'$.Role')='assistant'
                    AND json_type(m.value,'$.IsStreaming')='false'
                    AND json_type(m.value,'$.Content')='text'
                    AND CAST(json_extract(m.value,'$.Content') AS BLOB)=$replyBytes
                    THEN 1 END) = 1
                FROM conversations AS c, json_each(c.document_json, '$.Messages') AS m
                WHERE c.id=$conversation AND json_extract(m.value,'$.MessageId')=$message
                    AND coalesce(json_type(c.document_json,'$.IsIncognito'),'false')='false'
            )
            ON CONFLICT(conversation_id,message_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$message", messageId);
        command.Parameters.AddWithValue("$attempt", outcome.AttemptId.ToString("N"));
        command.Parameters.AddWithValue("$result", outcome.ResultJson);
        command.Parameters.AddWithValue("$scope", outcome.CompletedReplyScope!);
        // HasExactWriteScope already refused invalid UTF-16 and bounded the text.
        command.Parameters.Add("$replyBytes", SqliteType.Blob).Value = Encoding.UTF8.GetBytes(completedReply);
        return command.ExecuteNonQuery() == 1;
    }

    internal static LocalChatComputerUseOutcome? Read(SqliteConnection connection, string conversationId, string messageId)
    {
        if (ChatComputerUseReceipt.BoundTaskId(conversationId, messageId) is null) return null;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT attempt_id,result_json FROM local_chat_computer_use
            WHERE conversation_id=$conversation AND message_id=$message
            AND length(result_json) BETWEEN 1 AND 32768;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$message", messageId);
        using var row = command.ExecuteReader();
        if (!row.Read() || !Guid.TryParseExact(row.GetString(0), "N", out Guid attempt) || attempt == Guid.Empty ||
            row.GetString(1) is not { Length: > 0 and <= MaximumResultChars } evidence)
            return null;
        return new LocalChatComputerUseOutcome(attempt, evidence);
    }

    internal static Dictionary<string, LocalChatComputerUseOutcome> ReadConversation(SqliteConnection connection,
        string conversationId)
    {
        var local = new Dictionary<string, LocalChatComputerUseOutcome>(StringComparer.Ordinal);
        if (ChatComputerUseReceipt.BoundTaskId(conversationId, conversationId) is null) return local;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT message_id,attempt_id,result_json,reply_scope FROM local_chat_computer_use
            WHERE conversation_id=$conversation AND length(result_json) BETWEEN 1 AND 32768
            AND typeof(reply_scope)='text' AND length(reply_scope)=32
            AND reply_scope NOT GLOB '*[^0-9a-f]*'
            ORDER BY rowid DESC LIMIT 256;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            string messageId = rows.GetString(0);
            if (ChatComputerUseReceipt.BoundTaskId(conversationId, messageId) != null &&
                Guid.TryParseExact(rows.GetString(1), "N", out Guid attempt) && attempt != Guid.Empty &&
                rows.GetString(2) is { Length: > 0 and <= MaximumResultChars } evidence)
                local.Add(messageId, new LocalChatComputerUseOutcome(attempt, evidence)
                { CompletedReplyScope = rows.GetString(3) });
        }
        return local;
    }

    internal static void Hydrate(SqliteConnection connection, string conversationId, Conversation conversation,
        IEnumerable<ChatMessage> savedMessages)
    {
        if (conversation.IsIncognito || !string.Equals(conversation.Id, conversationId, StringComparison.Ordinal))
            return;

        var receipts = ReadConversation(connection, conversationId);
        var candidates = new Dictionary<string, ChatMessage?>(StringComparer.Ordinal);
        foreach (ChatMessage message in savedMessages)
        {
            if (message.MessageId is not { } id || !receipts.ContainsKey(id)) continue;
            // Count all occurrences, including branches, non-assistant roles,
            // and unfinished replies. A duplicated identity is not reviewable.
            if (!candidates.TryAdd(id, message)) candidates[id] = null;
        }

        foreach (var pair in candidates)
        {
            if (pair.Value is { Role: "assistant", IsStreaming: false, Content: { } content } message
                && ChatComputerUseReceipt.HasExactWriteScope(conversationId, pair.Key, content, receipts[pair.Key]))
                message.LocalComputerUseReceipt = receipts[pair.Key];
        }
    }

    internal static void DeleteConversation(SqliteConnection connection, SqliteTransaction transaction, string conversationId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM local_chat_computer_use WHERE conversation_id=$conversation;";
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.ExecuteNonQuery();
    }
}
