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
internal enum ProtectedComicPanelOpenMode { Existing, CreateForAcceptedPanel }
internal enum ProtectedComicPanelDeletion { Invalid, Absent, Invalidated, Unavailable }

internal sealed partial class ProtectedComicPanelArchive(
    Func<ProtectedComicPanelOpenMode, SqliteConnection?> open, Func<byte[], byte[], byte[]> protect,
    Func<byte[], byte[], byte[]> unprotect, Func<DateTimeOffset> utcNow)
{
    internal const int MaximumPanelBytes = 25 * 1024 * 1024;
    private const int MaximumCiphertextBytes = MaximumPanelBytes + 64 * 1024;
    private const long MaximumArchiveBytes = 128L * 1024 * 1024;
    private const int MaximumRows = 256;
    private const int MaximumTombstones = 1_024;
    private const int MaximumExpireBatch = 16;
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);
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
        CREATE TABLE IF NOT EXISTS private_comic_panel_retention(
          binding BLOB PRIMARY KEY CHECK(length(binding)=32),
          expires_ticks INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE IF NOT EXISTS private_comic_deleted_chats(chat TEXT PRIMARY KEY) STRICT;
        CREATE TABLE IF NOT EXISTS private_comic_archive_gate(
          singleton INTEGER PRIMARY KEY CHECK(singleton=1),
          seen_ticks INTEGER NOT NULL,
          sealed INTEGER NOT NULL CHECK(sealed IN (0,1))
        ) STRICT;
        INSERT OR IGNORE INTO private_comic_archive_gate(singleton, seen_ticks, sealed) VALUES(1,0,0);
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
            using var connection = open(ProtectedComicPanelOpenMode.CreateForAcceptedPanel);
            if (connection is null) return false;
            using var tx = connection.BeginTransaction(deferred: false);
            long observed = ObserveClock(connection, tx);
            if (!Current(ownsSavedAttempt, ct) || !AllowsChat(connection, tx, key.Scope.ChatId)) return false;
            long expiresTicks = checked(observed + Retention.Ticks);
            byte[] ciphertext = protect(copy, ProtectionEntropy(binding, expiresTicks));
            if (ReferenceEquals(ciphertext, copy) || ciphertext.Length is <= 0 or > MaximumCiphertextBytes
                || !Current(ownsSavedAttempt, ct)) return false;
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
            if (command.ExecuteNonQuery() != 1) return false;
            using var retention = Command(connection, tx, """
                INSERT INTO private_comic_panel_retention(binding,expires_ticks) VALUES($binding,$expires);
                """);
            retention.Parameters.AddWithValue("$binding", binding);
            retention.Parameters.AddWithValue("$expires", expiresTicks);
            if (retention.ExecuteNonQuery() != 1 || !Current(ownsSavedAttempt, ct)) return false;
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
            using var connection = open(ProtectedComicPanelOpenMode.Existing);
            if (connection is null || !Current(ownsSavedAttempt, ct)) return null;
            byte[]? ciphertext = null;
            long expiresTicks = 0;
            using (var tx = connection.BeginTransaction(deferred: false))
            {
                long observed = ObserveClock(connection, tx);
                if (AllowsChat(connection, tx, key.Scope.ChatId))
                {
                    using var command = Command(connection, tx, """
                        SELECT p.payload, r.expires_ticks FROM private_comic_panel_pixels p
                        JOIN private_comic_panel_retention r ON r.binding=p.binding
                        WHERE p.chat=$chat AND p.story=$story AND p.revision=$revision AND p.panel=$panel
                          AND p.attempt=$attempt AND p.job=$job AND p.attachment=$attachment AND p.binding=$binding
                          AND length(p.payload) BETWEEN 1 AND $max AND r.expires_ticks > $observed;
                        """);
                    AddKey(command, key, binding);
                    command.Parameters.AddWithValue("$max", MaximumCiphertextBytes);
                    command.Parameters.AddWithValue("$observed", observed);
                    using var reader = command.ExecuteReader();
                    if (reader.Read() && reader.GetValue(0) is byte[] encrypted)
                    {
                        ciphertext = encrypted;
                        expiresTicks = reader.GetInt64(1);
                    }
                }
                // Remember an observed expiry even if this lookup cannot return bytes.
                tx.Commit();
            }
            if (ciphertext is null || !Current(ownsSavedAttempt, ct)) return null;
            // Keep the witness unchanged even if a protection adapter mutates its input.
            // Neither the provider nor a caller receives this captured backing buffer.
            byte[] decryptInput = ciphertext.ToArray();
            try
            {
                plaintext = unprotect(decryptInput, ProtectionEntropy(binding, expiresTicks));
                if (ReferenceEquals(plaintext, decryptInput)) return null;
            }
            finally { CryptographicOperations.ZeroMemory(decryptInput); }
            if (!ValidPayload(key, plaintext) || !Current(ownsSavedAttempt, ct)) return null;
            using (var verify = connection.BeginTransaction(deferred: false))
            {
                long observed = ObserveClock(connection, verify);
                bool present = Current(ownsSavedAttempt, ct) && AllowsChat(connection, verify, key.Scope.ChatId)
                    && MatchesRetainedPayload(connection, verify, key, binding, ciphertext, expiresTicks, observed);
                verify.Commit();
                if (!present) return null;
            }
            // Point-in-time backing proof only; consumers still own the live display fence.
            ct.ThrowIfCancellationRequested();
            byte[] verified = plaintext;
            plaintext = null;
            return verified;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return null; }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }

    // Called only for an explicitly deleted, canonical chat ID after ordinary delete
    // acknowledgement. This has no transaction or retry authority over ordinary history.
    internal ProtectedComicPanelDeletion InvalidateDeletedChat(string chatId, CancellationToken ct)
    {
        if (!Id(chatId)) return ProtectedComicPanelDeletion.Invalid;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var connection = open(ProtectedComicPanelOpenMode.Existing);
            if (connection is null) return ProtectedComicPanelDeletion.Absent;
            using var tx = connection.BeginTransaction(deferred: false);
            _ = ObserveClock(connection, tx);
            // Never expire tombstones: restoring an old transcript must not grant an
            // old ID another chance. At capacity, seal the archive rather than evict.
            using (var tombstone = Command(connection, tx, """
                INSERT OR IGNORE INTO private_comic_deleted_chats(chat)
                SELECT $chat WHERE (SELECT COUNT(*) FROM private_comic_deleted_chats) < $max;
                """))
            {
                tombstone.Parameters.AddWithValue("$chat", chatId);
                tombstone.Parameters.AddWithValue("$max", MaximumTombstones);
                tombstone.ExecuteNonQuery();
            }
            using (var seal = Command(connection, tx, """
                UPDATE private_comic_archive_gate SET sealed=1 WHERE singleton=1
                  AND NOT EXISTS (SELECT 1 FROM private_comic_deleted_chats WHERE chat=$chat);
                """))
            {
                seal.Parameters.AddWithValue("$chat", chatId);
                seal.ExecuteNonQuery();
            }
            using (var clearRetention = Command(connection, tx, """
                DELETE FROM private_comic_panel_retention WHERE binding IN
                    (SELECT binding FROM private_comic_panel_pixels WHERE chat=$chat);
                """))
            {
                clearRetention.Parameters.AddWithValue("$chat", chatId);
                clearRetention.ExecuteNonQuery();
            }
            using (var clear = Command(connection, tx, "DELETE FROM private_comic_panel_pixels WHERE chat=$chat;"))
            {
                clear.Parameters.AddWithValue("$chat", chatId);
                clear.ExecuteNonQuery();
            }
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return ProtectedComicPanelDeletion.Invalidated;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return ProtectedComicPanelDeletion.Unavailable; }
    }

    /// <summary>Clears at most one exact chat's bounded batch of expired ciphertext.
    /// The occupied identity remains; recovery may not restage an expired attempt.</summary>
    internal int? ExpireChatCiphertext(string chatId, CancellationToken ct)
    {
        if (!Id(chatId)) return null;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var connection = open(ProtectedComicPanelOpenMode.Existing);
            if (connection is null) return 0;
            using var tx = connection.BeginTransaction(deferred: false);
            long observed = ObserveClock(connection, tx);
            using var clear = Command(connection, tx, """
                UPDATE private_comic_panel_pixels SET payload=X'' WHERE chat=$chat AND rowid IN
                (SELECT p.rowid FROM private_comic_panel_pixels p
                LEFT JOIN private_comic_panel_retention r ON r.binding=p.binding
                WHERE p.chat=$chat AND length(p.payload)>0 AND (r.binding IS NULL OR r.expires_ticks <= $observed)
                ORDER BY p.rowid LIMIT $limit);
                """);
            clear.Parameters.AddWithValue("$chat", chatId);
            clear.Parameters.AddWithValue("$observed", observed);
            clear.Parameters.AddWithValue("$limit", MaximumExpireBatch);
            int expired = clear.ExecuteNonQuery();
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return expired;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return null; }
    }

    private long ObserveClock(SqliteConnection connection, SqliteTransaction tx)
    {
        using (var schema = Command(connection, tx, Schema)) schema.ExecuteNonQuery();
        long now = utcNow().UtcTicks;
        if (now <= 0 || now > DateTimeOffset.MaxValue.UtcTicks - Retention.Ticks)
            throw new InvalidOperationException("The private archive clock is outside the supported range.");
        using var clock = Command(connection, tx, """
            UPDATE private_comic_archive_gate SET seen_ticks=MAX(seen_ticks,$current)
            WHERE singleton=1 RETURNING seen_ticks;
            """);
        clock.Parameters.AddWithValue("$current", now);
        if (clock.ExecuteScalar() is not long observed || observed < now || observed > DateTimeOffset.MaxValue.UtcTicks - Retention.Ticks)
            throw new InvalidOperationException("The private archive clock receipt is invalid.");
        return observed;
    }

    private static bool AllowsChat(SqliteConnection connection, SqliteTransaction tx, string chatId)
    {
        using var command = Command(connection, tx, """
            SELECT 1 FROM private_comic_archive_gate WHERE singleton=1 AND sealed=0
              AND NOT EXISTS (SELECT 1 FROM private_comic_deleted_chats WHERE chat=$chat);
            """);
        command.Parameters.AddWithValue("$chat", chatId);
        return command.ExecuteScalar() is long;
    }

    private static bool MatchesRetainedPayload(SqliteConnection connection, SqliteTransaction tx,
        ProtectedComicPanelKey key, byte[] binding, byte[] ciphertext, long expiresTicks, long observed)
    {
        using var command = Command(connection, tx, """
            SELECT 1 FROM private_comic_panel_retention r
            JOIN private_comic_panel_pixels p ON p.binding=r.binding
            WHERE p.chat=$chat AND p.story=$story AND p.revision=$revision AND p.panel=$panel
              AND p.attempt=$attempt AND p.job=$job AND p.attachment=$attachment AND p.binding=$binding
              AND r.expires_ticks=$expires AND r.expires_ticks>$observed AND p.payload=$captured;
            """);
        AddKey(command, key, binding);
        command.Parameters.AddWithValue("$expires", expiresTicks);
        command.Parameters.AddWithValue("$observed", observed);
        command.Parameters.AddWithValue("$captured", ciphertext);
        return command.ExecuteScalar() is long;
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

    private static byte[] ProtectionEntropy(ReadOnlySpan<byte> binding, long expiresTicks)
    {
        Span<byte> fields = stackalloc byte[40];
        binding.CopyTo(fields);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(fields[32..], expiresTicks);
        return SHA256.HashData(fields);
    }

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
