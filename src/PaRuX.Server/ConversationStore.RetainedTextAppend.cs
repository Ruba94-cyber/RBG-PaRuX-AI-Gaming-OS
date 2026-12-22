using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server;

public sealed partial class ConversationStore
{
    private static readonly UTF8Encoding StrictHistoryUtf8 = new(false, true);
    private const int MaxAppendText = 32_768;
    private const int MaxAppendDocument = 8 * 1024 * 1024;

    /// <summary>
    /// Internal prerequisite for an ordinary client that observed the exact persisted document.
    /// Appends only one pair of completed text messages. No raw client document, permissions,
    /// title, attachment, or branch changes can travel through this path. No recovery fallback.
    /// </summary>
    internal string? AppendRetainedTextTurn(string id, string expectedDocumentSha256,
        string userText, string assistantText, bool requireDocumentIdentity = false)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 160 ||
            expectedDocumentSha256 is not { Length: 64 } ||
            expectedDocumentSha256.Any(c => c is not (>= 'A' and <= 'F' or >= '0' and <= '9')))
            return null;

        if (!IsBoundedAppendText(userText) || !IsBoundedAppendText(assistantText))
            return null;

        lock (Gate)
        {
            using SqliteConnection connection = Open();
            // The observed document and its successor are members of one SQLite
            // write transaction, including across independent Core connections.
            using SqliteTransaction tx = connection.BeginTransaction(deferred: false);
            using SqliteCommand read = connection.CreateCommand();
            read.Transaction = tx;
            read.CommandText = $"""
                SELECT document_json, updated_utc FROM conversations WHERE id = $id
                    AND length(CAST(document_json AS BLOB)) <= $limit
                    AND {IsRetainedSql("document_json")};
                """;
            read.Parameters.AddWithValue("$id", id);
            read.Parameters.AddWithValue("$limit", MaxAppendDocument);
            string observed, previousUpdated;
            using (SqliteDataReader row = read.ExecuteReader())
            {
                if (!row.Read() || row.GetValue(0) is not string document || row.GetValue(1) is not string updatedValue)
                    return null;
                observed = document;
                previousUpdated = updatedValue;
            }
            if (!string.Equals(HashHistoryDocument(observed), expectedDocumentSha256, StringComparison.Ordinal))
                return null;

            // SQLite JSON paths must not choose one of several equivalent
            // fields. Legacy documents may omit the exact field altogether.
            try
            {
                using var parsed = JsonDocument.Parse(observed, new JsonDocumentOptions { MaxDepth = 64 });
                if (!HasCanonicalAppendField(parsed.RootElement, "Messages", JsonValueKind.Array)
                    || !HasCanonicalAppendField(parsed.RootElement, "UpdatedUtc", JsonValueKind.String)
                    || (requireDocumentIdentity &&
                        (!HasCanonicalAppendField(parsed.RootElement, "Id", JsonValueKind.String)
                         || !parsed.RootElement.TryGetProperty("Id", out JsonElement documentId)
                         || !string.Equals(documentId.GetString(), id, StringComparison.Ordinal))))
                    return null;
            }
            catch (JsonException) { return null; }

            DateTime nextUpdated = DateTime.UtcNow;
            if (requireDocumentIdentity)
            {
                // Desktop only pulls newer shared revisions. Preserve monotonic
                // ordering even if the phone's initial stamp was slightly ahead.
                if (!DateTimeOffset.TryParseExact(previousUpdated, "O", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out DateTimeOffset previous) ||
                    previous.UtcDateTime == DateTime.MaxValue)
                    return null;
                if (previous.UtcDateTime >= nextUpdated) nextUpdated = previous.UtcDateTime.AddTicks(1);
            }
            string updated = nextUpdated.ToString("O", CultureInfo.InvariantCulture);
            using SqliteCommand write = connection.CreateCommand();
            write.Transaction = tx;
            write.CommandText = $"""
                UPDATE conversations SET updated_utc = $updated, document_json = json_insert(
                    json_set(json_insert(document_json, '$.Messages', json_array()), '$.UpdatedUtc', $updated),
                    '$.Messages[#]', json($user), '$.Messages[#]', json($assistant))
                WHERE id = $id AND document_json = $observed COLLATE BINARY
                    AND {IsRetainedSql("document_json")}
                RETURNING document_json;
                """;
            write.Parameters.AddWithValue("$id", id);
            write.Parameters.AddWithValue("$observed", observed);
            write.Parameters.AddWithValue("$updated", updated);
            write.Parameters.AddWithValue("$user", CreateAppendMessage("user", userText, updated));
            write.Parameters.AddWithValue("$assistant", CreateAppendMessage("assistant", assistantText, updated));
            if (write.ExecuteScalar() is not string stored || StrictHistoryUtf8.GetByteCount(stored) > MaxAppendDocument)
                return null;
            string fingerprint = HashHistoryDocument(stored);
            tx.Commit();
            return fingerprint;
        }
    }

    private static bool IsBoundedAppendText(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxAppendText) return false;
        try { return StrictHistoryUtf8.GetByteCount(value) <= MaxAppendText; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool HasCanonicalAppendField(JsonElement document, string name, JsonValueKind kind)
    {
        bool seen = false;
        foreach (var field in document.EnumerateObject())
        {
            if (!string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (seen || !field.NameEquals(name) || field.Value.ValueKind != kind) return false;
            seen = true;
        }
        return true;
    }

    private static string HashHistoryDocument(string document) =>
        Convert.ToHexString(SHA256.HashData(StrictHistoryUtf8.GetBytes(document)));

    private static string CreateAppendMessage(string role, string content, string timestamp) =>
        JsonSerializer.Serialize(new { MessageId = Guid.NewGuid().ToString("N"), Role = role,
            Content = content, TimestampUtc = timestamp, IsStreaming = false, IsError = false });
}
