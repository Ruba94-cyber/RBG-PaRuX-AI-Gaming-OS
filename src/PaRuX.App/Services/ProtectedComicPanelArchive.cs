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

internal sealed record ProtectedComicPanelAttempt(ComicPanelScope Scope, string DraftSha256, string PanelId,
    string AttemptId, string JobId, ComicPanelReference? Reference)
{
    internal static ProtectedComicPanelAttempt From(ProtectedComicPanelKey key) =>
        new(key.Scope, key.DraftSha256, key.PanelId, key.AttemptId, key.JobId, key.Reference);
}

internal sealed record ProtectedComicPanelRecovery(ComicPanelAsset Asset, byte[] Payload) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(Payload);
}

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
    private const int MaximumDescriptorBytes = 4096;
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
        CREATE TABLE IF NOT EXISTS private_comic_panel_recovery(
          binding BLOB PRIMARY KEY CHECK(length(binding)=32),
          descriptor BLOB NOT NULL CHECK(length(descriptor) BETWEEN 1 AND 4096)
        ) STRICT;
        CREATE TABLE IF NOT EXISTS private_comic_panel_adoption(
          binding BLOB PRIMARY KEY CHECK(length(binding)=32),
          payload_sha256 BLOB NOT NULL CHECK(length(payload_sha256)=32),
          descriptor_sha256 BLOB NOT NULL CHECK(length(descriptor_sha256)=32),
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
            // The descriptor is protected separately; its entropy identifies only this exact
            // accepted attempt and retention epoch so it can be reopened without a caller asset ID.
            byte[] descriptor = JsonSerializer.SerializeToUtf8Bytes(key.Asset);
            byte[] protectedDescriptor;
            try
            {
                protectedDescriptor = protect(descriptor,
                    RecoveryEntropy(ProtectedComicPanelAttempt.From(key), expiresTicks));
                if (ReferenceEquals(protectedDescriptor, descriptor)
                    || protectedDescriptor.Length is <= 0 or > MaximumDescriptorBytes) return false;
            }
            finally { CryptographicOperations.ZeroMemory(descriptor); }
            if (!Current(ownsSavedAttempt, ct)) return false;
            using var command = Command(connection, tx, """
                INSERT INTO private_comic_panel_pixels(chat,story,revision,panel,attempt,job,attachment,binding,payload)
                SELECT $chat,$story,$revision,$panel,$attempt,$job,$attachment,$binding,$payload
                WHERE (SELECT COUNT(*) FROM private_comic_panel_pixels) < $rows
                  AND ((SELECT COALESCE(SUM(length(payload)),0) FROM private_comic_panel_pixels)
                    + (SELECT COALESCE(SUM(length(descriptor)),0) FROM private_comic_panel_recovery)) <= $remaining
                ON CONFLICT DO NOTHING;
                """);
            AddKey(command, key, binding);
            command.Parameters.AddWithValue("$payload", ciphertext);
            command.Parameters.AddWithValue("$remaining", MaximumArchiveBytes - ciphertext.Length - protectedDescriptor.Length);
            command.Parameters.AddWithValue("$rows", MaximumRows);
            if (command.ExecuteNonQuery() != 1) return false;
            using var retention = Command(connection, tx, """
                INSERT INTO private_comic_panel_retention(binding,expires_ticks) VALUES($binding,$expires);
                """);
            retention.Parameters.AddWithValue("$binding", binding);
            retention.Parameters.AddWithValue("$expires", expiresTicks);
            if (retention.ExecuteNonQuery() != 1) return false;
            using var locator = Command(connection, tx, """
                INSERT INTO private_comic_panel_recovery(binding,descriptor) VALUES($binding,$descriptor);
                """);
            locator.Parameters.AddWithValue("$binding", binding);
            locator.Parameters.AddWithValue("$descriptor", protectedDescriptor);
            if (locator.ExecuteNonQuery() != 1 || !Current(ownsSavedAttempt, ct)) return false;
            tx.Commit();
            return true;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return false; }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    /// <summary>Returns verified bytes only to an exact current saved owner. This is not a permanent
    /// access grant: consumers must retain their own live visit fence through display/use.</summary>
    internal byte[]? Read(ProtectedComicPanelKey key, Func<bool> ownsSavedAttempt, CancellationToken ct) =>
        ReadCore(key, ownsSavedAttempt, ct, recovery: null);

    private enum RecoveryDisposition { Inspect, AdoptPrivate, ReopenAdopted }

    private byte[]? ReadCore(ProtectedComicPanelKey key, Func<bool> ownsSavedAttempt, CancellationToken ct,
        (byte[] Descriptor, long Expiry)? recovery, RecoveryDisposition disposition = RecoveryDisposition.Inspect)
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
                    && MatchesRetainedPayload(connection, verify, key, binding, ciphertext, expiresTicks, observed)
                    && (recovery is not { } locator || (expiresTicks == locator.Expiry
                        && MatchesRecoveryDescriptor(connection, verify, binding, locator.Descriptor)));
                if (present && disposition != RecoveryDisposition.Inspect)
                {
                    if (recovery is not { } exact || !Current(ownsSavedAttempt, ct)
                        || !MatchAdoption(connection, verify, binding, ciphertext, exact.Descriptor, expiresTicks,
                            create: disposition == RecoveryDisposition.AdoptPrivate)
                        || (disposition == RecoveryDisposition.AdoptPrivate &&
                            (!AllowsChat(connection, verify, key.Scope.ChatId)
                                || !MatchesRetainedPayload(connection, verify, key, binding, ciphertext, expiresTicks, observed)
                                || !MatchesRecoveryDescriptor(connection, verify, binding, exact.Descriptor)))
                        || !Current(ownsSavedAttempt, ct)) return null;
                }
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

    /// <summary>Reopens staged bytes using a verified saved Accepted attempt, never a caller-supplied
    /// asset ID. A successful read is point-in-time evidence only; it does not complete the journal.</summary>
    internal ProtectedComicPanelRecovery? Recover(ProtectedComicPanelAttempt attempt, Func<bool> ownsSavedAttempt,
        CancellationToken ct) => RecoverCore(attempt, ownsSavedAttempt, ct, RecoveryDisposition.Inspect);

    /// <summary>Atomically records device-private adoption of the exact verified staged PNG.
    /// This does not complete the history journal or make an attachment public. Repeating the
    /// same valid adoption is harmless and does not extend the stage's existing retention.</summary>
    internal bool TryAdoptPrivate(ProtectedComicPanelAttempt attempt, Func<bool> ownsSavedAttempt, CancellationToken ct)
    {
        using var adopted = RecoverCore(attempt, ownsSavedAttempt, ct, RecoveryDisposition.AdoptPrivate);
        return adopted is not null;
    }

    /// <summary>Reopens only the exact adopted private bytes while the original saved attempt
    /// and retention remain current. The consumer must still enforce its own live lifetime.</summary>
    internal ProtectedComicPanelRecovery? RecoverAdoptedPrivate(ProtectedComicPanelAttempt attempt,
        Func<bool> ownsSavedAttempt, CancellationToken ct) =>
        RecoverCore(attempt, ownsSavedAttempt, ct, RecoveryDisposition.ReopenAdopted);

    private ProtectedComicPanelRecovery? RecoverCore(ProtectedComicPanelAttempt attempt, Func<bool> ownsSavedAttempt,
        CancellationToken ct, RecoveryDisposition disposition)
    {
        if (!ValidAttempt(attempt) || !Current(ownsSavedAttempt, ct)) return null;
        byte[]? plaintext = null;
        try
        {
            byte[] descriptor;
            long expiry;
            using (var connection = open(ProtectedComicPanelOpenMode.Existing))
            {
                if (connection is null || !Current(ownsSavedAttempt, ct)) return null;
                using var tx = connection.BeginTransaction(deferred: false);
                long observed = ObserveClock(connection, tx);
                if (!AllowsChat(connection, tx, attempt.Scope.ChatId) || !Current(ownsSavedAttempt, ct)) return null;
                using var command = Command(connection, tx, """
                    SELECT d.descriptor,r.expires_ticks
                    FROM private_comic_panel_pixels p
                    JOIN private_comic_panel_retention r ON r.binding=p.binding
                    JOIN private_comic_panel_recovery d ON d.binding=p.binding
                    WHERE p.chat=$chat AND p.story=$story AND p.revision=$revision AND p.panel=$panel
                      AND p.attempt=$attempt AND p.job=$job AND length(p.payload) BETWEEN 1 AND $payloadmax
                      AND length(d.descriptor) BETWEEN 1 AND $descriptormax AND r.expires_ticks>$observed;
                    """);
                AddAttempt(command, attempt);
                command.Parameters.AddWithValue("$observed", observed);
                command.Parameters.AddWithValue("$payloadmax", MaximumCiphertextBytes);
                command.Parameters.AddWithValue("$descriptormax", MaximumDescriptorBytes);
                byte[]? located = null;
                expiry = 0;
                using (var read = command.ExecuteReader())
                {
                    if (read.Read() && read.GetValue(0) is byte[] encoded)
                    {
                        located = encoded;
                        expiry = read.GetInt64(1);
                        if (read.Read()) return null;
                    }
                }
                // Observe expiry even when no matching descriptor is visible.
                tx.Commit();
                if (located is null || !Current(ownsSavedAttempt, ct)) return null;
                descriptor = located;
            }
            // Keep the retained descriptor witness immutable through provider calls.
            byte[] decryptInput = descriptor.ToArray();
            try
            {
                plaintext = unprotect(decryptInput, RecoveryEntropy(attempt, expiry));
                if (ReferenceEquals(plaintext, decryptInput)) return null;
            }
            finally { CryptographicOperations.ZeroMemory(decryptInput); }
            if (plaintext is not { Length: > 0 and <= MaximumDescriptorBytes }
                || JsonSerializer.Deserialize<ComicPanelAsset>(plaintext) is not { } asset) return null;
            byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(asset);
            try { if (!plaintext.AsSpan().SequenceEqual(canonical)) return null; }
            finally { CryptographicOperations.ZeroMemory(canonical); }
            var key = new ProtectedComicPanelKey(attempt.Scope, attempt.DraftSha256, attempt.PanelId,
                attempt.AttemptId, attempt.JobId, attempt.Reference, asset);
            byte[]? payload = ReadCore(key, ownsSavedAttempt, ct, (descriptor, expiry), disposition);
            return payload is not null ? new ProtectedComicPanelRecovery(asset, payload) : null;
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
            using (var clearAdoptions = Command(connection, tx, """
                DELETE FROM private_comic_panel_adoption
                WHERE binding IN (SELECT binding FROM private_comic_panel_pixels WHERE chat=$chat);
                """))
            {
                clearAdoptions.Parameters.AddWithValue("$chat", chatId);
                clearAdoptions.ExecuteNonQuery();
            }
            using (var clearRecovery = Command(connection, tx, """
                DELETE FROM private_comic_panel_recovery
                WHERE binding IN (SELECT binding FROM private_comic_panel_pixels WHERE chat=$chat);
                """))
            {
                clearRecovery.Parameters.AddWithValue("$chat", chatId);
                clearRecovery.ExecuteNonQuery();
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
            using var adoptions = Command(connection, tx, """
                DELETE FROM private_comic_panel_adoption
                WHERE binding IN (SELECT binding FROM private_comic_panel_pixels WHERE chat=$chat AND length(payload)=0);
                """);
            adoptions.Parameters.AddWithValue("$chat", chatId);
            adoptions.ExecuteNonQuery();
            using var descriptors = Command(connection, tx, """
                DELETE FROM private_comic_panel_recovery
                WHERE binding IN (SELECT binding FROM private_comic_panel_pixels WHERE chat=$chat AND length(payload)=0);
                """);
            descriptors.Parameters.AddWithValue("$chat", chatId);
            descriptors.ExecuteNonQuery();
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

    private static bool MatchesRecoveryDescriptor(SqliteConnection connection, SqliteTransaction tx,
        byte[] binding, byte[] descriptor)
    {
        using var command = Command(connection, tx,
            "SELECT 1 FROM private_comic_panel_recovery WHERE binding=$binding AND descriptor=$descriptor;");
        command.Parameters.AddWithValue("$binding", binding);
        command.Parameters.AddWithValue("$descriptor", descriptor);
        return command.ExecuteScalar() is long;
    }

    private static bool MatchAdoption(SqliteConnection connection, SqliteTransaction tx, byte[] binding,
        byte[] ciphertext, byte[] descriptor, long expiresTicks, bool create)
    {
        byte[] payloadHash = SHA256.HashData(ciphertext);
        byte[] descriptorHash = SHA256.HashData(descriptor);
        if (create)
        {
            using var insert = Command(connection, tx, """
                INSERT INTO private_comic_panel_adoption(binding,payload_sha256,descriptor_sha256,expires_ticks)
                VALUES($binding,$payload,$descriptor,$expires) ON CONFLICT(binding) DO NOTHING;
                """);
            AddReceipt(insert);
            insert.ExecuteNonQuery();
        }
        // Never overwrite conflicting receipt contents or rebind retained bytes.
        using var check = Command(connection, tx, """
            SELECT 1 FROM private_comic_panel_adoption WHERE binding=$binding
            AND payload_sha256=$payload AND descriptor_sha256=$descriptor AND expires_ticks=$expires;
            """);
        AddReceipt(check);
        return check.ExecuteScalar() is long;

        void AddReceipt(SqliteCommand command)
        {
            command.Parameters.AddWithValue("$binding", binding);
            command.Parameters.AddWithValue("$payload", payloadHash);
            command.Parameters.AddWithValue("$descriptor", descriptorHash);
            command.Parameters.AddWithValue("$expires", expiresTicks);
        }
    }

    private static bool Current(Func<bool> ownsSavedAttempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ownsSavedAttempt() && !ct.IsCancellationRequested;
    }

    private static bool ValidAttempt(ProtectedComicPanelAttempt attempt) =>
        Id(attempt.Scope.ChatId) && Id(attempt.Scope.StoryId) && Id(attempt.Scope.RevisionId) && Hash(attempt.DraftSha256)
        && Id(attempt.PanelId) && Id(attempt.AttemptId) && Id(attempt.JobId)
        && (attempt.Reference is null || (attempt.Reference.ChatId == attempt.Scope.ChatId
            && Id(attempt.Reference.AttachmentId) && Hash(attempt.Reference.Sha256)));

    private static bool Valid(ProtectedComicPanelKey key) =>
        ValidAttempt(ProtectedComicPanelAttempt.From(key))
        && key.Asset is { MediaType: "image/png", Length: > 0 and <= MaximumPanelBytes }
        && Id(key.Asset.AttachmentId) && Hash(key.Asset.Sha256)
        && (key.Reference is null || key.Reference.AttachmentId != key.Asset.AttachmentId);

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

    private static byte[] RecoveryEntropy(ProtectedComicPanelAttempt attempt, long expiresTicks) =>
        ProtectionEntropy(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new object[] { "PaRuX private comic recovery v1", attempt })), expiresTicks);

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
        AddAttempt(command, ProtectedComicPanelAttempt.From(key));
        command.Parameters.AddWithValue("$attachment", key.Asset.AttachmentId);
        command.Parameters.AddWithValue("$binding", binding);
    }

    private static void AddAttempt(SqliteCommand command, ProtectedComicPanelAttempt attempt)
    {
        command.Parameters.AddWithValue("$chat", attempt.Scope.ChatId);
        command.Parameters.AddWithValue("$story", attempt.Scope.StoryId);
        command.Parameters.AddWithValue("$revision", attempt.Scope.RevisionId);
        command.Parameters.AddWithValue("$panel", attempt.PanelId);
        command.Parameters.AddWithValue("$attempt", attempt.AttemptId);
        command.Parameters.AddWithValue("$job", attempt.JobId);
    }

    private static bool Id(string? id) => Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N");
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool StorageFailure(Exception ex) => ex is SqliteException or CryptographicException or JsonException
        or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException;
}
