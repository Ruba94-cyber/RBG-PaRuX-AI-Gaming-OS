using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PaRuX.Services;

internal sealed record StoryRenderResumeTicket(string AttemptId, string BoardSha256,
    string[] AllowedRevisions, bool NextOnly);

/// <summary>Device-local resume selection, never an execution grant or a synced chat field.</summary>
internal static class LocalStoryboardRenderArchive
{
    private const int MaximumSelectionJson = 520;
    internal const int MaximumRevisions = 12;

    internal static void EnsureSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS local_story_render_resume (
                conversation_id TEXT NOT NULL PRIMARY KEY CHECK(length(conversation_id)=32),
                attempt_id TEXT NOT NULL CHECK(length(attempt_id)=32),
                board_sha256 TEXT NOT NULL CHECK(length(board_sha256)=64),
                selected_revisions_json TEXT NOT NULL CHECK(length(selected_revisions_json) BETWEEN 1 AND 520),
                next_only INTEGER NOT NULL CHECK(next_only IN (0,1)),
                FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE
            );
            """;
        command.ExecuteNonQuery();
    }

    internal static bool IsCanonicalId(string? value) =>
        Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && value == id.ToString("N");

    internal static bool IsValid(StoryRenderResumeTicket? ticket)
    {
        if (ticket is null || !IsCanonicalId(ticket.AttemptId)
            || ticket.BoardSha256 is not { Length: 64 } digest
            || ticket.AllowedRevisions is not { Length: >= 1 and <= MaximumRevisions } allowed
            || (ticket.NextOnly && allowed.Length != 1))
            return false;
        foreach (char ch in digest)
            if (ch is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string revision in allowed)
            if (!IsCanonicalId(revision) || !seen.Add(revision)) return false;
        return true;
    }

    // The durable ticket is a selection, not an execution grant. Reobserve
    // its exact owner and contents at a stage boundary without claiming a
    // cross-process lock over a dispatch that has already started.
    internal static bool OwnsStageDispatch(StoryRenderResumeTicket ticket, string revision,
        Func<bool> ownsVisit, Func<StoryRenderResumeTicket?> readSavedSelection) =>
        ownsVisit() && IsValid(ticket) && Array.IndexOf(ticket.AllowedRevisions, revision) >= 0
        && ChatCharacterReferencePolicy.SameSavedStoryRenderSelection(ticket, readSavedSelection())
        && ownsVisit();

    internal static bool Save(SqliteConnection connection, string conversationId, StoryRenderResumeTicket ticket,
        string? observedStaleAttempt = null)
    {
        if (!IsCanonicalId(conversationId) || !IsValid(ticket)
            || (observedStaleAttempt is not null
                && (!IsCanonicalId(observedStaleAttempt) || observedStaleAttempt == ticket.AttemptId))) return false;
        using var command = connection.CreateCommand();
        // Fresh renders may not replace an unobserved interruption, even if another writer
        // saves one between the admission read and this write.
        command.CommandText = observedStaleAttempt is null ? """
            INSERT INTO local_story_render_resume(conversation_id,attempt_id,board_sha256,selected_revisions_json,next_only)
            SELECT $chat,$attempt,$digest,$revisions,$next
            WHERE EXISTS(SELECT 1 FROM conversations WHERE id=$chat)
            ON CONFLICT(conversation_id) DO NOTHING;
            """ : """
            UPDATE local_story_render_resume
            SET attempt_id=$attempt, board_sha256=$digest, selected_revisions_json=$revisions, next_only=$next
            WHERE conversation_id=$chat AND attempt_id=$observed;
            """;
        if (observedStaleAttempt is not null) command.Parameters.AddWithValue("$observed", observedStaleAttempt);
        command.Parameters.AddWithValue("$chat", conversationId);
        command.Parameters.AddWithValue("$attempt", ticket.AttemptId);
        command.Parameters.AddWithValue("$digest", ticket.BoardSha256);
        command.Parameters.AddWithValue("$revisions", JsonSerializer.Serialize(ticket.AllowedRevisions));
        command.Parameters.AddWithValue("$next", ticket.NextOnly ? 1 : 0);
        return command.ExecuteNonQuery() == 1;
    }

    // Admission is an absence proof, not receipt decoding. A malformed row
    // still holds this chat's slot. A missing/unreadable table is not an empty
    // archive; let the enclosing write fail without schema changes or recovery.
    internal static bool ProvesNoResumeRow(SqliteConnection connection, SqliteTransaction transaction, string conversationId)
    {
        if (!IsCanonicalId(conversationId)) return false;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM main.sqlite_master WHERE type='table' AND name='local_story_render_resume';";
        if (command.ExecuteScalar() is not long table || table != 1) return false;
        command.CommandText = "SELECT 1 FROM main.local_story_render_resume WHERE conversation_id=$chat COLLATE BINARY LIMIT 1;";
        command.Parameters.AddWithValue("$chat", conversationId);
        return command.ExecuteScalar() is null;
    }

    internal static StoryRenderResumeTicket? Read(SqliteConnection connection, string conversationId, SqliteTransaction? transaction = null)
    {
        if (!IsCanonicalId(conversationId)) return null;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT attempt_id,board_sha256,selected_revisions_json,next_only
            FROM local_story_render_resume WHERE conversation_id=$chat
            AND typeof(attempt_id)='text' AND typeof(board_sha256)='text'
            AND typeof(selected_revisions_json)='text' AND typeof(next_only)='integer'
            AND length(selected_revisions_json) BETWEEN 1 AND $max AND next_only IN (0,1);
            """;
        command.Parameters.AddWithValue("$chat", conversationId);
        command.Parameters.AddWithValue("$max", MaximumSelectionJson);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        try
        {
            var ticket = new StoryRenderResumeTicket(row.GetString(0), row.GetString(1),
                JsonSerializer.Deserialize<string[]>(row.GetString(2)) ?? Array.Empty<string>(), row.GetInt64(3) == 1);
            return IsValid(ticket) ? ticket : null;
        }
        catch (JsonException) { return null; }
    }

    // Discard needs only the canonical identity, not a decodable or executable selection.
    internal static string? ReadDiscardAttempt(SqliteConnection connection, string conversationId)
    {
        if (!IsCanonicalId(conversationId)) return null;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT attempt_id FROM local_story_render_resume
            WHERE conversation_id=$chat AND typeof(attempt_id)='text'
                AND length(attempt_id)=32 AND instr(attempt_id,char(0))=0;
            """;
        command.Parameters.AddWithValue("$chat", conversationId);
        return command.ExecuteScalar() is string attemptId && IsCanonicalId(attemptId) ? attemptId : null;
    }

    internal static bool RemoveExact(SqliteConnection connection, string conversationId, string attemptId, SqliteTransaction? transaction = null)
    {
        if (!IsCanonicalId(conversationId) || !IsCanonicalId(attemptId)) return false;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM local_story_render_resume WHERE conversation_id=$chat AND attempt_id=$attempt;";
        command.Parameters.AddWithValue("$chat", conversationId);
        command.Parameters.AddWithValue("$attempt", attemptId);
        return command.ExecuteNonQuery() == 1;
    }

    internal static bool RemoveReviewedFocus(SqliteConnection connection, SqliteTransaction transaction, string conversationId,
        StoryRenderResumeTicket reviewed) =>
        reviewed.NextOnly && RemoveReviewedSelection(connection, transaction, conversationId, reviewed);

    // Automatic completion must reobserve the full ticket inside the same
    // write transaction. An attempt ID alone is only explicit discard authority.
    internal static bool RemoveReviewedSelection(SqliteConnection connection, SqliteTransaction transaction,
        string conversationId, StoryRenderResumeTicket reviewed) =>
        ChatCharacterReferencePolicy.SameSavedStoryRenderSelection(reviewed, Read(connection, conversationId, transaction))
        && RemoveExact(connection, conversationId, reviewed.AttemptId, transaction);

    internal static void DeleteConversation(SqliteConnection connection, SqliteTransaction transaction, string conversationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM local_story_render_resume WHERE conversation_id=$chat;";
        command.Parameters.AddWithValue("$chat", conversationId);
        command.ExecuteNonQuery();
    }
}
