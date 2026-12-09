using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using PaRuX.Models;

namespace PaRuX.Services;

/// <summary>Device-local execution evidence kept beside, but not inside, synced Chat documents.</summary>
internal static class LocalChatComputerUseArchive
{
    internal const int MaximumResultChars = 32_768;

    internal static void EnsureSchema(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS local_chat_computer_use (
                conversation_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                attempt_id TEXT NOT NULL CHECK(length(attempt_id)=32),
                result_json TEXT NOT NULL CHECK(length(result_json) BETWEEN 1 AND 32768),
                PRIMARY KEY(conversation_id, message_id),
                FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE
            );
            """;
        command.ExecuteNonQuery();
    }

    internal static bool TryRecord(SqliteConnection connection, SqliteTransaction? transaction,
        string conversationId, string messageId, LocalChatComputerUseOutcome outcome)
    {
        if (ChatComputerUseReceipt.BoundTaskId(conversationId, messageId) is null ||
            outcome.AttemptId == Guid.Empty || outcome.ResultJson is not { Length: > 0 and <= MaximumResultChars })
            return false;
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        // A replay cannot create a deleted conversation or replace its prior evidence.
        command.CommandText = """
            INSERT INTO local_chat_computer_use(conversation_id,message_id,attempt_id,result_json)
            SELECT $conversation,$message,$attempt,$result
            WHERE EXISTS (
                SELECT 1 FROM conversations AS c, json_each(c.document_json, '$.Messages') AS m
                WHERE c.id=$conversation AND json_extract(m.value,'$.MessageId')=$message
                    AND json_extract(m.value,'$.Role')='assistant'
                    AND json_extract(m.value,'$.IsStreaming')=0
            )
            ON CONFLICT(conversation_id,message_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$message", messageId);
        command.Parameters.AddWithValue("$attempt", outcome.AttemptId.ToString("N"));
        command.Parameters.AddWithValue("$result", outcome.ResultJson);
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
            SELECT message_id,attempt_id,result_json FROM local_chat_computer_use
            WHERE conversation_id=$conversation AND length(result_json) BETWEEN 1 AND 32768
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
                local.Add(messageId, new LocalChatComputerUseOutcome(attempt, evidence));
        }
        return local;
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
