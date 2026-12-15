using Microsoft.Data.Sqlite;

namespace PaRuX.Server;

internal enum ConversationMediaAttachResult { Attached, AlreadyAttached, ConversationMissing, LimitReached }

public sealed partial class ConversationStore
{
    internal const int MaximumMediaReferencesPerDeviceConversation = 64;

    // Media history is independent of the opaque JSON document: old clients can still
    // replace that document without erasing the paired client's references. The existing
    // conversation SQLite backup includes both tables. This stores identifiers only.
    internal const string ConversationMediaSchema = @"
CREATE TABLE IF NOT EXISTS conversation_media_refs (
    sequence INTEGER PRIMARY KEY,
    conversation_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    job_id TEXT NOT NULL,
    UNIQUE (conversation_id, device_id, job_id)
);
CREATE TRIGGER IF NOT EXISTS delete_conversation_media_refs
AFTER DELETE ON conversations
BEGIN
    DELETE FROM conversation_media_refs WHERE conversation_id = OLD.id;
END;";

    internal ConversationMediaAttachResult AddMediaReference(Guid conversationId, Guid deviceId, Guid jobId, bool createAnchor = false)
    {
        ValidateMediaReferenceKey(conversationId, deviceId);
        if (jobId == Guid.Empty) throw new ArgumentException("A media job id is required.", nameof(jobId));

        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$conversation", conversationId.ToString("D"));
            command.Parameters.AddWithValue("$device", deviceId.ToString("N"));
            command.Parameters.AddWithValue("$job", jobId.ToString("N"));
            command.CommandText = $"SELECT {IsRetainedSql("document_json")} FROM conversations WHERE id = $conversation;";
            object? parent = command.ExecuteScalar();
            if (parent is long retained && retained == 0) return ConversationMediaAttachResult.ConversationMissing;
            if (parent is null)
            {
                if (!createAnchor) return ConversationMediaAttachResult.ConversationMissing;
                InsertMediaConversationAnchor(command, conversationId);
            }
            command.CommandText = @"SELECT EXISTS(SELECT 1 FROM conversation_media_refs
WHERE conversation_id = $conversation AND device_id = $device AND job_id = $job);";
            if ((long)command.ExecuteScalar()! != 0) return ConversationMediaAttachResult.AlreadyAttached;
            command.CommandText = @"SELECT COUNT(*) FROM conversation_media_refs
WHERE conversation_id = $conversation AND device_id = $device;";
            if ((long)command.ExecuteScalar()! >= MaximumMediaReferencesPerDeviceConversation)
                return ConversationMediaAttachResult.LimitReached;
            command.CommandText = @"INSERT INTO conversation_media_refs(conversation_id, device_id, job_id)
VALUES($conversation, $device, $job);";
            command.ExecuteNonQuery();
            transaction.Commit();
            return ConversationMediaAttachResult.Attached;
        }
    }

    private static void InsertMediaConversationAnchor(SqliteCommand command, Guid conversationId)
    {
        const string title = "Media";
        string now = DateTime.UtcNow.ToString("O");
        string document = System.Text.Json.JsonSerializer.Serialize(new
        {
            Id = conversationId.ToString("D"),
            Title = title,
            CreatedUtc = now,
            UpdatedUtc = now,
            IsFavorite = false,
            Messages = Array.Empty<object>()
        });
        // The parent and reference commit together. Never overwrite an existing conversation,
        // and never put media prompts, actual media bytes, paths, or credentials in its JSON.
        using SqliteCommand insert = command.Connection!.CreateCommand();
        insert.Transaction = command.Transaction;
        insert.Parameters.AddWithValue("$conversation", conversationId.ToString("D"));
        insert.Parameters.AddWithValue("$title", title);
        insert.Parameters.AddWithValue("$utc", now);
        insert.Parameters.AddWithValue("$json", document);
        insert.CommandText = @"INSERT INTO conversations(id, title, created_utc, updated_utc, document_json)
VALUES($conversation, $title, $utc, $utc, $json);";
        insert.ExecuteNonQuery();
    }

    internal IReadOnlyList<Guid> ListMediaReferences(Guid conversationId, Guid deviceId)
    {
        ValidateMediaReferenceKey(conversationId, deviceId);
        lock (Gate)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $@"SELECT job_id FROM conversation_media_refs
WHERE conversation_id = $conversation AND device_id = $device
  AND EXISTS(SELECT 1 FROM conversations WHERE id = $conversation AND {IsRetainedSql("document_json")})
ORDER BY sequence DESC LIMIT $limit;";
            command.Parameters.AddWithValue("$conversation", conversationId.ToString("D"));
            command.Parameters.AddWithValue("$device", deviceId.ToString("N"));
            command.Parameters.AddWithValue("$limit", MaximumMediaReferencesPerDeviceConversation);
            using SqliteDataReader reader = command.ExecuteReader();
            List<Guid> result = [];
            while (reader.Read())
            {
                if (Guid.TryParseExact(reader.GetString(0), "N", out Guid jobId) && jobId != Guid.Empty)
                    result.Add(jobId);
            }
            return result;
        }
    }

    private static void ValidateMediaReferenceKey(Guid conversationId, Guid deviceId)
    {
        if (conversationId == Guid.Empty) throw new ArgumentException("A conversation id is required.", nameof(conversationId));
        if (deviceId == Guid.Empty) throw new ArgumentException("A pairing id is required.", nameof(deviceId));
    }
}
