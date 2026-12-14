using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using PaRuX.Server;

namespace PaRuX.Services;

internal sealed record ProtectedComicPanelKey(ComicPanelScope Scope, string DraftSha256, string PanelId,
    string AttemptId, string JobId, ComicPanelReference? Reference, ComicPanelAsset Asset);

/// <summary>Device-private staging for an already accepted exact panel. This store does not
/// complete the transcript journal, own a renderer, or make private assets addressable.</summary>
internal sealed partial class ProtectedComicPanelArchive(
    Func<bool, SqliteConnection?> open, Func<byte[], byte[], byte[]> protect, Func<byte[], byte[], byte[]> unprotect)
{
    internal const int MaximumPanelBytes = 25 * 1024 * 1024;
    private const int MaximumCiphertextBytes = MaximumPanelBytes + 64 * 1024;
    private const long MaximumArchiveBytes = 128L * 1024 * 1024;
    private const int MaximumRows = 256;
    private const uint MaximumPixels = 16_777_216;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS private_comic_panel_pixels(
          chat TEXT NOT NULL, story TEXT NOT NULL, revision TEXT NOT NULL, panel TEXT NOT NULL,
          attempt TEXT NOT NULL, job TEXT NOT NULL, attachment TEXT NOT NULL,
          binding BLOB NOT NULL CHECK(length(binding)=32),
          payload BLOB NOT NULL,
          PRIMARY KEY(chat,story,revision,panel),
          UNIQUE(chat,attempt), UNIQUE(chat,job), UNIQUE(chat,attachment)
        ) STRICT;
        """;

    /// <summary>A completed payload and its exact identity enter the archive together, or neither does.
    /// The caller must attest the current saved draft and attempt, not merely supply matching keys.</summary>
    internal bool TryStage(ProtectedComicPanelKey key, ReadOnlySpan<byte> payload, Func<bool> ownsSavedAttempt, CancellationToken ct)
    {
        if (!Valid(key) || payload.Length != key.Asset.Length || !Current(ownsSavedAttempt, ct)) return false;
        byte[] copy = payload.ToArray();
        try
        {
            if (!ValidPayload(key, copy) || !Current(ownsSavedAttempt, ct)) return false;
            byte[] binding = Binding(key);
            byte[] ciphertext = protect(copy, binding);
            if (ReferenceEquals(ciphertext, copy) || ciphertext.Length is <= 0 or > MaximumCiphertextBytes
                || !Current(ownsSavedAttempt, ct)) return false;
            using var connection = open(true);
            if (connection is null) return false;
            using var tx = connection.BeginTransaction(deferred: false);
            using (var schema = Command(connection, tx, Schema)) schema.ExecuteNonQuery();
            if (!Current(ownsSavedAttempt, ct)) return false;
            using var command = Command(connection, tx, """
                INSERT INTO private_comic_panel_pixels(chat,story,revision,panel,attempt,job,attachment,binding,payload)
                SELECT $chat,$story,$revision,$panel,$attempt,$job,$attachment,$binding,$payload
                WHERE (SELECT COUNT(*) FROM private_comic_panel_pixels) < $rows
                  AND (SELECT COALESCE(SUM(length(payload)),0) FROM private_comic_panel_pixels) <= $remaining
                ON CONFLICT DO NOTHING;
                """);
            AddKey(command, key, binding);
            command.Parameters.AddWithValue("$payload", ciphertext);
            command.Parameters.AddWithValue("$remaining", MaximumArchiveBytes - ciphertext.Length);
            command.Parameters.AddWithValue("$rows", MaximumRows);
            if (command.ExecuteNonQuery() != 1 || !Current(ownsSavedAttempt, ct)) return false;
            tx.Commit();
            return true;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return false; }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    /// <summary>Returns verified bytes only to an exact current saved owner. This is not a permanent
    /// access grant: consumers must retain their own live visit fence through display/use.</summary>
    internal byte[]? Read(ProtectedComicPanelKey key, Func<bool> ownsSavedAttempt, CancellationToken ct)
    {
        if (!Valid(key) || !Current(ownsSavedAttempt, ct)) return null;
        byte[]? plaintext = null;
        try
        {
            byte[] binding = Binding(key);
            using var connection = open(false);
            if (connection is null || !Current(ownsSavedAttempt, ct)) return null;
            using var command = Command(connection, null, """
                SELECT payload FROM private_comic_panel_pixels
                WHERE chat=$chat AND story=$story AND revision=$revision AND panel=$panel
                  AND attempt=$attempt AND job=$job AND attachment=$attachment AND binding=$binding
                  AND length(payload) BETWEEN 1 AND $max;
                """);
            AddKey(command, key, binding);
            command.Parameters.AddWithValue("$max", MaximumCiphertextBytes);
            if (command.ExecuteScalar() is not byte[] ciphertext || !Current(ownsSavedAttempt, ct)) return null;
            plaintext = unprotect(ciphertext, binding);
            if (!ValidPayload(key, plaintext) || !Current(ownsSavedAttempt, ct)) return null;
            byte[] verified = plaintext;
            plaintext = null;
            return verified;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return null; }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static bool Current(Func<bool> ownsSavedAttempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ownsSavedAttempt() && !ct.IsCancellationRequested;
    }

    private static bool Valid(ProtectedComicPanelKey key) =>
        Id(key.Scope.ChatId) && Id(key.Scope.StoryId) && Id(key.Scope.RevisionId) && Hash(key.DraftSha256)
        && Id(key.PanelId) && Id(key.AttemptId) && Id(key.JobId)
        && key.Asset is { MediaType: "image/png", Length: > 0 and <= MaximumPanelBytes }
        && Id(key.Asset.AttachmentId) && Hash(key.Asset.Sha256)
        && (key.Reference is null || (key.Reference.ChatId == key.Scope.ChatId && Id(key.Reference.AttachmentId)
            && key.Reference.AttachmentId != key.Asset.AttachmentId && Hash(key.Reference.Sha256)));

    private static bool ValidPayload(ProtectedComicPanelKey key, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != key.Asset.Length || !LocalPngEnvelope.IsComplete(bytes, MaximumPanelBytes)) return false;
        uint width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        uint height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        return width <= 8192 && height <= 8192 && (ulong)width * height <= MaximumPixels
            && CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(key.Asset.Sha256));
    }

    private static byte[] Binding(ProtectedComicPanelKey key) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object[] { "PaRuX private comic artifact v1", key }));

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string text)
    {
        var command = connection.CreateCommand();
        if (tx is not null) command.Transaction = tx;
        command.CommandText = text;
        return command;
    }

    private static void AddKey(SqliteCommand command, ProtectedComicPanelKey key, byte[] binding)
    {
        command.Parameters.AddWithValue("$chat", key.Scope.ChatId);
        command.Parameters.AddWithValue("$story", key.Scope.StoryId);
        command.Parameters.AddWithValue("$revision", key.Scope.RevisionId);
        command.Parameters.AddWithValue("$panel", key.PanelId);
        command.Parameters.AddWithValue("$attempt", key.AttemptId);
        command.Parameters.AddWithValue("$job", key.JobId);
        command.Parameters.AddWithValue("$attachment", key.Asset.AttachmentId);
        command.Parameters.AddWithValue("$binding", binding);
    }

    private static bool Id(string? id) => Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N");
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool StorageFailure(Exception ex) => ex is SqliteException or CryptographicException or JsonException
        or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException;
}
