using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Durable conversation storage. SQLite WAL mode keeps saves atomic and
    /// leaves one future-proof store for search, attachments, and migrations.
    /// </summary>
    public static class HistoryStore
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions();
        private static readonly object Gate = new object();
        private const int MaxRetainedBranches = 64;
        private static readonly ConversationWriteGuard WriteGuard = new(JsonOpts);
        private static bool _initialized;
        private static bool _backupChecked;

        /// <summary>A save was diverted to a recovery copy, named by the argument. Raised after the commit,
        /// possibly off the UI thread and while the store is locked: handlers only queue work.</summary>
        internal static event Action<string>? RecoveryCopyKept;

        // Startup preload: the sidebar needs every conversation before the first paint, and reading them is independent
        // of building the window, so the read starts early on a worker thread and the first sidebar build consumes it.
        // Any write bumps _writeVersion, which invalidates a preload that raced with it (the consumer then reads fresh).
        private static int _writeVersion;
        private static readonly object PreloadGate = new object();
        private static System.Threading.Tasks.Task<List<Conversation>>? _preload;
        private static int _preloadVersion;

        /// <summary>The exact JSON shape stored per conversation row, reused by ConversationSyncClient
        /// so the server-pushed document round-trips identically to what is stored locally.</summary>
        public static string SerializeDocument(Conversation conversation) =>
            JsonSerializer.Serialize(conversation, JsonOpts);

        public static Conversation? DeserializeDocument(string documentJson)
        {
            try { return JsonSerializer.Deserialize<Conversation>(documentJson); }
            catch (Exception ex) { Log.Write("HistoryStore.DeserializeDocument failed: " + ex.Message); return null; }
        }

        private static SqliteConnection Open()
        {
            try { return OpenCore(); }
            catch (SqliteException ex) when (HistoryBackupSafety.IsCorruptionErrorCode(ex.SqliteErrorCode))
            {
                // A locked, full, read-only or inaccessible database is NOT
                // corrupt. For those failures we let the caller report the
                // failure, rather than moving the user's live history.
                Log.Write("HistoryStore: confirmed SQLite corruption, checking verified recovery copy: " + ex.Message);
                if (!RecoverDatabase()) throw; // Fail closed; never replace with blank history.
                return OpenCore();
            }
        }

        private static SqliteConnection OpenCore()
        {
            AppPaths.EnsureCreated();
            var connection = HistoryBackupSafety.CreateLiveConnection(AppPaths.DatabaseFile);
            try
            {
                connection.Open();
                EnsureSchema(connection);
                CreateDailyBackup(connection);
                return connection;
            }
            catch
            {
                connection.Dispose(); // Do not keep a failed SQLite handle on the WAL.
                throw;
            }
        }

        /// <summary>
        /// No blank fallback. Only a verified, non-empty daily backup can
        /// authorize recovery, and a failed quarantine/copy must restore the
        /// prior filesystem state as far as possible.
        /// </summary>
        private static bool RecoverDatabase()
        {
            lock (Gate)
            {
                string? backup;
                try
                {
                    backup = HistoryBackupSafety.MostRecentUsableSnapshot(
                        new DirectoryInfo(AppPaths.BackupsDir).GetFiles("history-*.db")
                            .Select(file => file.FullName));
                }
                catch (Exception ex)
                {
                    Log.Write("HistoryStore: cannot inspect recovery snapshots: " + ex.Message);
                    return false;
                }
                if (backup == null)
                {
                    Log.Write("HistoryStore: no verified non-empty recovery archive. Original database remains unchanged.");
                    return false;
                }

                string suffix = ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")
                    + "-" + Guid.NewGuid().ToString("N");
                var moved = new List<(string Original, string Quarantine)>();
                string staging = AppPaths.DatabaseFile + ".restore-" + Guid.NewGuid().ToString("N");
                bool ownsStaging = false;
                bool promoted = false;
                try
                {
                    HistoryBackupSafety.StageRecoverySnapshot(backup, staging);
                    ownsStaging = true;
                    // SQLite WAL and SHM belong to the original DB. Quarantine
                    // all three, then restore the self-contained online backup.
                    foreach (string path in new[]
                    {
                        AppPaths.DatabaseFile, AppPaths.DatabaseFile + "-wal", AppPaths.DatabaseFile + "-shm"
                    })
                    {
                        if (!File.Exists(path)) continue;
                        string quarantine = path + suffix;
                        File.Move(path, quarantine);
                        moved.Add((path, quarantine));
                    }

                    File.Move(staging, AppPaths.DatabaseFile, overwrite: false);
                    ownsStaging = false;
                    promoted = true;
                    _initialized = false;
                    _backupChecked = false;
                    Log.Write("HistoryStore: recovered verified daily snapshot; original SQLite files are quarantined.");
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Write("HistoryStore: recovery failed; attempting rollback: " + ex.Message);
                    try
                    {
                        if (promoted && File.Exists(AppPaths.DatabaseFile))
                            File.Delete(AppPaths.DatabaseFile);
                        for (int i = moved.Count - 1; i >= 0; i--)
                        {
                            var item = moved[i];
                            if (!File.Exists(item.Original) && File.Exists(item.Quarantine))
                                File.Move(item.Quarantine, item.Original);
                        }
                    }
                    catch (Exception rollbackError)
                    {
                        Log.Write("HistoryStore: manual recovery required; quarantined original preserved: "
                            + rollbackError.Message);
                    }
                    return false;
                }
                finally
                {
                    if (ownsStaging)
                    {
                        try { File.Delete(staging); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { Log.Write("HistoryStore recovery staging cleanup could not complete."); }
                    }
                }
            }
        }

        /// <summary>
        /// Re-verified on every connection: the database file can be deleted or restored after the static
        /// flag was set, and the reopened file is then empty. Mirrors PaRuX.Server's SqliteSchemaGuard,
        /// which this project cannot reference.
        /// </summary>
        private static bool ConversationsTableExists(SqliteConnection connection)
        {
            using (SqliteCommand command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'
                        AND name IN ('conversations','local_chat_computer_use','local_story_render_resume')) = 3
                    AND EXISTS (SELECT 1 FROM pragma_table_info('local_chat_computer_use') WHERE name = 'reply_scope');
                    """;
                return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
            }
        }

        private static void EnsureSchema(SqliteConnection connection)
        {
            lock (Gate)
            {
                if (_initialized && ConversationsTableExists(connection)) return;
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = @"
PRAGMA journal_mode=WAL;
PRAGMA foreign_keys=ON;
CREATE TABLE IF NOT EXISTS conversations (
    id TEXT PRIMARY KEY,
    title TEXT NOT NULL,
    created_utc TEXT NOT NULL,
    updated_utc TEXT NOT NULL,
    document_json TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_conversations_updated
    ON conversations(updated_utc DESC);";
                    command.ExecuteNonQuery();
                }
                LocalChatComputerUseArchive.EnsureSchema(connection);
                LocalStoryboardRenderArchive.EnsureSchema(connection);
                _initialized = true;
            }
        }

        /// <summary>All conversations, newest first. Corrupt files are skipped, not fatal.</summary>
        public static List<Conversation> LoadAll()
        {
            var result = new List<Conversation>();
            try
            {
                lock (Gate)
                {
                    using (SqliteConnection connection = Open())
                    using (SqliteCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "SELECT document_json FROM conversations ORDER BY updated_utc DESC;";
                        using (SqliteDataReader reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                try
                                {
                                    string json = reader.GetString(0);
                                    if (!DesktopChatWireHistory.HasShareablePrivacyMarker(json)) continue;
                                    Conversation? c = JsonSerializer.Deserialize<Conversation>(json);
                                    if (c != null && DesktopChatWireHistory.IsShareable(c))
                                    {
                                        c.RecoverInterruptedText();
                                        result.Add(c);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Log.Write("HistoryStore: skipping unreadable row: " + ex.Message);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("HistoryStore.LoadAll failed: " + ex.Message);
            }
            return result;
        }

        /// <summary>Starts reading every conversation on a worker thread. Safe to call more than once.</summary>
        public static void BeginPreload()
        {
            lock (PreloadGate)
            {
                if (_preload != null) return;
                _preloadVersion = System.Threading.Volatile.Read(ref _writeVersion);
                _preload = System.Threading.Tasks.Task.Run(LoadAll);
            }
        }

        /// <summary>The preloaded list when one is pending and no write happened since it started (consumed once);
        /// otherwise a normal <see cref="LoadAll"/>.</summary>
        public static List<Conversation> LoadAllUsingPreload()
        {
            System.Threading.Tasks.Task<List<Conversation>>? pending;
            int version;
            lock (PreloadGate)
            {
                pending = _preload;
                version = _preloadVersion;
                _preload = null;
            }
            if (pending == null || version != System.Threading.Volatile.Read(ref _writeVersion)) return LoadAll();
            try
            {
                List<Conversation> loaded = pending.GetAwaiter().GetResult();
                // A write that landed while the worker was reading makes the snapshot suspect; read again.
                return version == System.Threading.Volatile.Read(ref _writeVersion) ? loaded : LoadAll();
            }
            catch
            {
                return LoadAll();
            }
        }

        private static void CreateDailyBackup(SqliteConnection source)
        {
            if (_backupChecked) return;
            lock (Gate)
            {
                if (_backupChecked) return;
                // A newly created, accidentally emptied or unreadable chat list
                // must not replace a previously healthy archive. It can also be
                // an intentional deletion: do NOT silently resurrect chats.
                // Retry after a real Save so the first chat of a fresh install
                // has a useful snapshot, rather than an empty startup copy.
                try
                {
                    if (HistoryBackupSafety.CountRows(source) == 0) return;

                    string backup = Path.Combine(AppPaths.BackupsDir,
                        "history-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".db");
                    if (!HistoryBackupSafety.IsUsableSnapshot(backup))
                    {
                        string staging = backup + ".pending-" + Guid.NewGuid().ToString("N");
                        try
                        {
                            using (var destination = new SqliteConnection(
                                new SqliteConnectionStringBuilder
                                {
                                    DataSource = staging, Pooling = false
                                }.ToString()))
                            {
                                destination.Open();
                                source.BackupDatabase(destination);
                                HistoryBackupSafety.DiscardTransientStoryboardResume(destination);
                            }
                            // Never overwrite the only copy of a chat,
                            // even if the target looks unusable. Preserve the
                            // old bytes before promoting this verified snapshot.
                            HistoryBackupSafety.PromoteSnapshot(staging, backup);
                        }
                        finally
                        {
                            try { if (File.Exists(staging)) File.Delete(staging); }
                            catch (Exception ex) { Log.Write("HistoryStore pending snapshot cleanup: " + ex.Message); }
                        }
                    }

                    // Only positively usable daily snapshots earn a slot.
                    HistoryBackupSafety.PruneReviewedDailyRetention(
                        HistoryBackupSafety.PlanDailyRetention(AppPaths.BackupsDir, DateTime.UtcNow));
                    _backupChecked = true;
                }
                catch (Exception ex)
                {
                    Log.Write("HistoryStore backup failed (live history unchanged): " + ex.Message);
                }
            }
        }

        /// <summary>The stored conversation, or null when there is no such row or it could not be
        /// read - both of which the callers already handle.</summary>
        public static Conversation? Load(string id)
        {
            try
            {
                lock (Gate)
                {
                    using (SqliteConnection connection = Open())
                    using (SqliteCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "SELECT document_json FROM conversations WHERE id = $id;";
                        command.Parameters.AddWithValue("$id", id);
                        object? value = command.ExecuteScalar();
                        if (value is not string json || !DesktopChatWireHistory.HasShareablePrivacyMarker(json)) return null;
                        Conversation? result = JsonSerializer.Deserialize<Conversation>(json);
                        if (result == null || !DesktopChatWireHistory.IsShareable(result)) return null;
                        try
                        {
                            LocalChatComputerUseArchive.Hydrate(connection, id, result, AllMessages(result));
                        }
                        catch (SqliteException) { Log.Write("Local Chat Computer Use receipts could not be loaded."); }
                        result.RecoverInterruptedText();
                        WriteGuard.Observe(result, json);
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("HistoryStore.Load failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Persists a conversation and reports whether the durable boundary was crossed. Branch
        /// retention and UpdatedUtc are prepared on an isolated copy and published back to the live
        /// object only after SQLite accepted the complete document. A write failure therefore cannot
        /// leave the UI believing a branch exists only in memory.
        /// </summary>
        public static bool Save(Conversation conversation) => Save(conversation, localCheckpoint: false);

        public static bool Save(Conversation conversation, bool localCheckpoint) =>
            SaveCore(conversation, localCheckpoint, checkpoint: null, matchesCheckpoint: null);

        internal sealed record NamedStoryboardRowIdentity(string DocumentSha256, string Title, string CreatedUtc, string UpdatedUtc);
        internal sealed record NamedStoryboardCheckpoint(Conversation Conversation, NamedStoryboardRowIdentity Identity);
        private const int MaximumNamedStoryboardDocumentBytes = 16 * 1024 * 1024;

        private static readonly JsonSerializerOptions NamedStoryboardJson = new(JsonOpts)
        {
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        };

        // Don't replace a newer ordinary turn, attachment or metadata already present
        // before capture. Only exact, trailing, unsaved text-only StorySummary notices may
        // be extra in the active view. All persisted messages/branches/metadata still match.
        internal static bool MatchesNamedStoryboardEditableHistory(Conversation owner, NamedStoryboardCheckpoint checkpoint) =>
            MatchesStoryboardEditableHistory(owner, checkpoint.Conversation);

        private static bool MatchesStoryboardEditableHistory(Conversation owner, Conversation saved, int stagedSuffix = 0)
        {
            int prefixCount = (owner.Messages?.Count ?? 0) - stagedSuffix;
            if (owner.IsIncognito || saved.IsIncognito || owner.Id != saved.Id
                || owner.Messages is null || saved.Messages is null || prefixCount < saved.Messages.Count)
                return false;
            try
            {
                foreach (ChatMessage tail in owner.Messages.Skip(saved.Messages.Count).Take(prefixCount - saved.Messages.Count))
                {
                    if (tail is null || tail.LocalComputerUseReceipt is not null || tail.VerifiedSelection is not null
                        || tail.Content is not { Length: > 0 and <= 12_000 }) return false;
                    var notice = new ChatMessage
                    {
                        Role = "assistant", Content = tail.Content, TimestampUtc = tail.TimestampUtc, IsError = tail.IsError,
                        CharacterReferenceAction = ChatCharacterReferencePolicy.StorySummary, CharacterReferenceOwnerId = owner.Id
                    };
                    if (!JsonSerializer.SerializeToUtf8Bytes(tail, JsonOpts).AsSpan()
                        .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(notice, JsonOpts))) return false;
                }
                Conversation? view = CloneConversation(owner);
                if (view is null) return false;
                view.Messages.RemoveRange(saved.Messages.Count, view.Messages.Count - saved.Messages.Count);
                return JsonSerializer.SerializeToUtf8Bytes(view, JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(saved, JsonOpts));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                return false;
            }
        }

        internal static SqliteConnection OpenHistoryInspection() => OpenExistingHistory(SqliteOpenMode.ReadOnly);

        private static SqliteConnection OpenExistingHistory(SqliteOpenMode mode)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = AppPaths.DatabaseFile, Mode = mode, Pooling = false, DefaultTimeout = 1,
                ForeignKeys = mode == SqliteOpenMode.ReadWrite ? true : null
            }.ToString());
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        internal static NamedStoryboardCheckpoint? CaptureNamedStoryboardCheckpoint(string id, bool readOnly = false)
        {
            try
            {
                lock (Gate)
                {
                    // Inspection must not initialize, migrate, back up, or recover the history database.
                    using var connection = readOnly ? OpenHistoryInspection() : Open();
                    return ReadNamedStoryboardCheckpoint(connection, id, transaction: null);
                }
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException
                or System.Text.DecoderFallbackException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal static bool SaveTextStoryboardPlan(Conversation conversation, NamedStoryboardCheckpoint? checkpoint,
            TextStoryboardPlanning.Mutation review, Func<bool>? ownsExactWrite = null) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                (ownsExactWrite?.Invoke() ?? true) && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && TextStoryboardPlanning.MatchesPredecessor(durable, review)
                && TextStoryboardPlanning.MatchesSuccessor(candidate, review),
                requireMissingConversation: checkpoint is null, retainSupersededPath: ownsExactWrite is null,
                confirmExactWrite: ownsExactWrite);

        internal sealed record TextCharacterStoryboardCommit(IReadOnlyList<ChatMessage> Rows, DateTime UpdatedUtc);

        internal static TextCharacterStoryboardCommit? SaveTextCharacterStoryboard(
            Conversation owner, NamedStoryboardCheckpoint checkpoint, TextStoryboardCharacterHandoff.Review review,
            string scope, IReadOnlyList<string> sceneIds, string notice, long imageLimit, long visit, Func<bool> ownsWrite)
        {
            if (!ownsWrite() || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || !TextStoryboardCharacterHandoff.OnlyExactOutlineNotices(owner, visit, checkpoint.Conversation.Messages.Count, review)
                || !TextStoryboardCharacterHandoff.MatchesPredecessor(owner, review, imageLimit)
                || CloneConversation(owner) is not { } staged) return null;
            var exactIds = sceneIds.ToArray();
            if (TextStoryboardCharacterHandoff.CreateRows(staged, review, scope, exactIds, notice) is not { } rows) return null;
            int prefixCount = staged.Messages.Count; // The existing history guard permits only exact trailing local review notices.
            staged.Messages.AddRange(rows);
            bool saved = SaveCore(staged, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && (durable.Branches?.Count ?? 0) <= MaxRetainedBranches
                && TextStoryboardCharacterHandoff.MatchesPredecessor(durable, review, imageLimit)
                && candidate.Messages.Count == prefixCount + rows.Length
                && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: rows.Length)
                && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages.TakeLast(rows.Length), JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(rows, JsonOpts))
                && TextStoryboardCharacterHandoff.IsReviewedSuccessor(candidate, review, scope, exactIds, imageLimit),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: ownsWrite);
            return saved ? new(Array.AsReadOnly(rows), staged.UpdatedUtc) : null;
        }

        internal sealed record TextStoryboardWholeOrderCommit(IReadOnlyList<ChatMessage> Rows, DateTime UpdatedUtc);

        internal static TextStoryboardWholeOrderCommit? SaveTextStoryboardWholeOrder(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, TextStoryboardPlanning.WholeOrder review, IReadOnlyList<string> markerIds,
            string noticeText, Func<bool> ownsWrite)
        {
            if (!ownsWrite() || !PaRuX.Contracts.ComicStoryDraft.ValidLine(noticeText, 512)
                || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || !TextStoryboardPlanning.WholeOrderPredecessor(checkpoint.Conversation, review.Before)
                || CloneConversation(owner) is not { } staged
                || TextStoryboardPlanning.StageWholeOrder(staged, review, markerIds) is not { } changes) return null;

            var notice = new ChatMessage
            {
                Role = "assistant", Content = noticeText, CharacterReferenceAction = ChatCharacterReferencePolicy.StorySummary,
                CharacterReferenceOwnerId = staged.Id
            };
            int prefixCount = staged.Messages.Count - changes.Markers.Length;
            staged.Messages.Add(notice);
            ChatMessage[] rows = changes.Markers.Append(notice).ToArray();
            bool saved = SaveCore(staged, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && TextStoryboardPlanning.WholeOrderPredecessor(durable, review.Before)
                && candidate.Messages.Count == prefixCount + rows.Length
                && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: rows.Length)
                && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages.TakeLast(rows.Length), JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(rows, JsonOpts))
                && TextStoryboardPlanning.WholeOrderPredecessor(candidate, changes.After),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: ownsWrite);
            return saved ? new(Array.AsReadOnly(rows), staged.UpdatedUtc) : null;
        }

        internal sealed record TextComicStoryboardBatchCommit(IReadOnlyList<ChatMessage> Rows, DateTime UpdatedUtc);

        // Own the exact staged suffix here instead of allowing the UI to submit
        // arbitrary scene markers. Return it to the still-current caller only after commit.
        internal static TextComicStoryboardBatchCommit? SaveTextComicStoryboardBatchAppend(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, TextComicBatchSelection selection, IReadOnlyList<string> ids, string noticeText,
            Func<bool> ownsWrite)
        {
            if (!ownsWrite() || !PaRuX.Contracts.ComicStoryDraft.ValidLine(noticeText, 512)
                || ids.Count != selection.Review.Entries.Count)
                return null;
            string[] sceneIds = ids.ToArray();
            if (selection.ExpectedScenes(sceneIds) is not { } expected || CloneConversation(owner) is not { } staged
                || !selection.MatchesPredecessor(staged))
                return null;

            var rows = new List<ChatMessage>(sceneIds.Length + 1);
            for (int i = 0; i < sceneIds.Length; i++)
                rows.Add(new ChatMessage
                {
                    MessageId = sceneIds[i], Role = "user", Content = selection.Review.Entries[i].Fields,
                    CharacterReferenceAction = ChatCharacterReferencePolicy.StoryScene,
                    CharacterReferenceOwnerId = staged.Id, CharacterStoryScopeId = selection.ScopeId
                });
            rows.Add(new ChatMessage
            {
                Role = "assistant", Content = noticeText, CharacterReferenceAction = ChatCharacterReferencePolicy.StorySummary,
                CharacterReferenceOwnerId = staged.Id
            });
            staged.Messages.AddRange(rows);
            bool saved = SaveCore(staged, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && (durable.Branches?.Count ?? 0) <= MaxRetainedBranches
                && selection.MatchesPredecessor(durable)
                && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: rows.Count)
                && candidate.Messages.Count == durable.Messages.Count + rows.Count
                && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages.TakeLast(rows.Count), JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(rows, JsonOpts))
                && ChatCharacterReferencePolicy.CurrentComicPin(candidate) is null
                && ChatCharacterReferencePolicy.ReadStoryboard(candidate) is null
                && ChatCharacterReferencePolicy.ReadTextStoryboard(candidate).Active is { } board
                && board.ScopeId == selection.ScopeId && board.ReopenedById == selection.ActivationId
                && board.UndoRemoval is null && board.UndoMove is null && board.UndoPromptEdit is null
                && board.Scenes.SequenceEqual(expected),
                retainSupersededPath: false, confirmExactWrite: ownsWrite);
            return saved ? new(rows.AsReadOnly(), staged.UpdatedUtc) : null;
        }

        internal sealed class DeferredConversationSync
        {
            internal Conversation? Saved { get; set; }
        }

        internal static bool MatchesDeferredStoryboardExport(Conversation saved)
        {
            // The async file recheck may overlap another local edit or history restore.
            // Never queue this older immutable snapshot over a different durable document.
            return CaptureNamedStoryboardCheckpoint(saved.Id, readOnly: true) is { } current
                && current.Identity == new NamedStoryboardRowIdentity(
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(saved, JsonOpts)))),
                    saved.Title ?? "New chat", saved.CreatedUtc.ToString("O"), saved.UpdatedUtc.ToString("O"));
        }

        internal static DateTime? SaveStoryboardExport(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatMessage result, bool localCheckpoint, Func<bool> ownsSelection, DeferredConversationSync? deferSync = null)
        {
            if (!ownsSelection() || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || result.Role != "assistant" || result.CharacterReferenceAction != ChatCharacterReferencePolicy.StorySummary
                || !ChatCharacterReferencePolicy.IsOwnedBy(owner, result)
                || result.Attachments is not [{ MediaType: "video/mp4", SizeBytes: > 0 }]
                || CloneConversation(owner) is not { } candidate) return null;
            candidate.Messages.Add(result);
            // The movie is not a new conversation and cannot replace a newer saved
            // branch, changed narration, or later scene attempt in another copy.
            return SaveCore(candidate, localCheckpoint, checkpoint,
                (staged, durable) => ownsSelection() && MatchesStoryboardEditableHistory(staged, durable, stagedSuffix: 1),
                retainSupersededPath: false, confirmExactWrite: () => ownsSelection()
                    && MatchesNamedStoryboardEditableHistory(owner, checkpoint), deferSync: deferSync)
                ? candidate.UpdatedUtc : null;
        }

        internal static bool PublishReviewedSavedShotJoin(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            string managedSourceFolder, ChatSavedShotJoin.OrderedPair pair, Func<bool> ownsReview, Func<bool> publish)
        {
            bool Matches(Conversation history) => ChatSavedShotJoin.Capture(history, managedSourceFolder, pair.First, pair.Second) == pair;
            if (!ownsReview() || !Matches(owner) || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return false;
            try
            {
                lock (Gate)
                {
                    if (!ownsReview()) return false;
                    using var connection = OpenExistingHistory(SqliteOpenMode.ReadWrite);
                    using var reserved = connection.BeginTransaction(deferred: false);
                    var current = ReadNamedStoryboardCheckpoint(connection, owner.Id, reserved);
                    if (current is null || current.Identity != checkpoint.Identity || !Matches(current.Conversation)
                        || !MatchesStoryboardEditableHistory(owner, current.Conversation)
                        || !ownsReview() || !Matches(owner)) return false;
                    // Filesystem publication is create-only and synchronous while
                    // the exact saved pair is reserved. No row or paired state changes.
                    return publish();
                }
            }
            catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return false;
            }
        }

        internal static bool PublishReviewedStoryboardExcerpt(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.StoryClipPreview exact, long imageLimit, Func<bool> ownsReview, Func<bool> publish)
        {
            bool Matches(Conversation history) => ChatStoryboardExcerpt.Eligible(history, exact)
                && ChatCharacterReferencePolicy.MatchesSavedStoryClipPreview(
                    exact, history, exact.Receipt.Order, title: null, previous: false, imageLimit);
            if (!ownsReview() || !Matches(owner) || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return false;
            try
            {
                lock (Gate)
                {
                    if (!ownsReview()) return false;
                    using var connection = OpenExistingHistory(SqliteOpenMode.ReadWrite);
                    using var reserved = connection.BeginTransaction(deferred: false);
                    var current = ReadNamedStoryboardCheckpoint(connection, owner.Id, reserved);
                    if (current is null || current.Identity != checkpoint.Identity || !Matches(current.Conversation)
                        || !MatchesStoryboardEditableHistory(owner, current.Conversation)
                        || !Matches(owner) || !ownsReview()) return false;
                    // The single create-only publication is synchronous while the exact
                    // local conversation row is reserved; never write a new history row.
                    return publish();
                }
            }
            catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return false;
            }
        }

        internal static bool PublishReviewedFullStoryNarration(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatFullStoryNarrationCopy.Exact exact, Func<bool> ownsReview, Func<bool> publish)
        {
            bool Matches(Conversation history) => ChatFullStoryNarrationCopy.Capture(history, exact.Number) == exact;
            if (!ownsReview() || !Matches(owner) || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return false;
            try
            {
                lock (Gate)
                {
                    if (!ownsReview()) return false;
                    using var connection = OpenExistingHistory(SqliteOpenMode.ReadWrite);
                    using var reserved = connection.BeginTransaction(deferred: false);
                    var current = ReadNamedStoryboardCheckpoint(connection, owner.Id, reserved);
                    if (current is null || current.Identity != checkpoint.Identity || !Matches(current.Conversation)
                        || !MatchesStoryboardEditableHistory(owner, current.Conversation)
                        || !LocalStoryboardRenderArchive.ProvesNoResumeRow(connection, reserved, owner.Id)
                        || !Matches(owner) || !ownsReview()) return false;
                    // Reserve the exact existing row until the synchronous
                    // create-only local publication. Do not write to history or sync.
                    return publish();
                }
            }
            catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return false;
            }
        }

        internal static bool PublishMissingStoryboardStill(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.MissingStoryboardStill exact, long limit, Func<bool> ownsReview, Func<bool> publish)
        {
            bool Matches(Conversation history) => ChatCharacterReferencePolicy.CaptureMissingStoryboardStill(
                history, exact.Number, limit) == exact;
            if (!ownsReview() || !Matches(owner) || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return false;
            try
            {
                lock (Gate)
                {
                    if (!ownsReview()) return false;
                    using var connection = OpenExistingHistory(SqliteOpenMode.ReadWrite);
                    using var reserved = connection.BeginTransaction(deferred: false);
                    var current = ReadNamedStoryboardCheckpoint(connection, owner.Id, reserved);
                    if (current is null || current.Identity != checkpoint.Identity || !Matches(current.Conversation)
                        || !MatchesStoryboardEditableHistory(owner, current.Conversation)
                        || !LocalStoryboardRenderArchive.ProvesNoResumeRow(connection, reserved, owner.Id)
                        || !ownsReview() || !Matches(owner)) return false;
                    // The callback performs only a synchronous no-replace rename
                    // while the same durable row/resume state is reserved. No row
                    // is changed; rollback simply releases the writer reservation.
                    return publish();
                }
            }
            catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return false;
            }
        }

        internal static DateTime? SaveStoryboardStillAdoptionBatch(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            StoryboardStillComparison.Selection selection, StoryboardStillComparison.AdoptionBatch reviewed,
            long limit, IReadOnlyList<ChatMessage> markers, Func<bool> ownsReview)
        {
            bool Matches(Conversation history) => StoryboardStillComparison.MatchesAdoptionBatch(history, selection, limit, reviewed);
            bool Owns() => ownsReview() && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint) && Matches(owner);
            if (!Owns() || !Matches(checkpoint.Conversation) || markers.Count != reviewed.Choices.Count
                || markers.Select(marker => marker.MessageId).Distinct(StringComparer.Ordinal).Count() != markers.Count
                || markers.Where((marker, index) => !MatchesMarker(marker, reviewed.Choices[index])).Any()
                || CloneConversation(owner) is not { } staged) return null;
            int prefix = staged.Messages.Count;
            staged.Messages.AddRange(markers);

            bool Resolves(Conversation candidate)
            {
                foreach (var choice in reviewed.Choices)
                {
                    var (still, digest) = ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(candidate, limit,
                        choice.Target.RevisionId, choice.Scope);
                    if (ChatCharacterReferencePolicy.MakeStillReuseReceipt(still, digest) != choice.Anchor) return false;
                }
                return true;
            }

            return SaveCore(staged, localCheckpoint: true, checkpoint,
                (candidate, durable) => Owns() && Matches(durable)
                    && candidate.Messages.Count == prefix + markers.Count
                    && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: markers.Count)
                    && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages.TakeLast(markers.Count), JsonOpts).AsSpan()
                        .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(markers, JsonOpts))
                    && Resolves(candidate),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: Owns) ? staged.UpdatedUtc : null;

            static bool MatchesMarker(ChatMessage marker, ChatCharacterReferencePolicy.SceneStillAdoption choice) =>
                marker is { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StorySceneStillAdoption,
                    MediaJobId: null, Attachments.Count: 0, IsError: false, IsStreaming: false, SwitchedToUncensored: false,
                    TextInterruption: null }
                && LocalStoryboardRenderArchive.IsCanonicalId(marker.MessageId)
                && marker.CharacterReferenceOwnerId == choice.OwnerId && marker.CharacterReferenceIndex == choice.PinIndex
                && marker.CharacterReferenceDigest == choice.PinDigest && marker.CharacterStoryStillAdoptionPinId == choice.PinId
                && marker.CharacterStoryScopeId == choice.Scope
                && marker.CharacterStoryLifecycleParentId == (choice.Activation ?? choice.Scope)
                && marker.CharacterStorySceneId == choice.Target.RevisionId
                && marker.CharacterStoryStillParentRevisionId == choice.Source.RevisionId
                && marker.CharacterStoryStillReuseReceipt == choice.Anchor;
        }

        internal static DateTime? SaveStoryboardStillAdoption(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            StoryboardStillComparison.Selection selection, ChatCharacterReferencePolicy.SceneStillAdoption reviewed,
            long limit, ChatMessage marker, Func<bool> ownsReview)
        {
            if (selection.AdoptTargets is not null) return null;
            bool Matches(Conversation history) => StoryboardStillComparison.CaptureAdoption(history, selection, limit) == reviewed;
            bool Owns() => ownsReview() && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                && Matches(owner);
            if (!Owns() || !Matches(checkpoint.Conversation)
                || marker is not { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StorySceneStillAdoption,
                    MediaJobId: null, Attachments.Count: 0 }
                || !LocalStoryboardRenderArchive.IsCanonicalId(marker.MessageId)
                || marker.CharacterReferenceOwnerId != reviewed.OwnerId || marker.CharacterReferenceIndex != reviewed.PinIndex
                || marker.CharacterReferenceDigest != reviewed.PinDigest || marker.CharacterStoryStillAdoptionPinId != reviewed.PinId
                || marker.CharacterStoryScopeId != reviewed.Scope
                || marker.CharacterStoryLifecycleParentId != (reviewed.Activation ?? reviewed.Scope)
                || marker.CharacterStorySceneId != reviewed.Target.RevisionId
                || marker.CharacterStoryStillParentRevisionId != reviewed.Source.RevisionId
                || marker.CharacterStoryStillReuseReceipt != reviewed.Anchor
                || CloneConversation(owner) is not { } staged) return null;
            staged.Messages.Add(marker);

            bool Resolves(Conversation candidate)
            {
                var (still, digest) = ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(candidate, limit,
                    reviewed.Target.RevisionId, reviewed.Scope);
                return ChatCharacterReferencePolicy.MakeStillReuseReceipt(still, digest) == reviewed.Anchor;
            }

            return SaveCore(staged, localCheckpoint: true, checkpoint,
                (candidate, durable) => Owns() && Matches(durable)
                    && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)
                    && candidate.Messages[^1].MessageId == marker.MessageId && Resolves(candidate),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: Owns) ? staged.UpdatedUtc : null;
        }

        internal static DateTime? SaveReviewedChatImageCopy(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatAttachment original, string selectedPath, ChatMessage copy, Func<bool> ownsVisit, DeferredConversationSync deferSync) =>
            SaveReviewedChatMediaCopy(owner, checkpoint, original, selectedPath, copy, ownsVisit, deferSync, "image/png", 60L * 1024 * 1024);

        internal static DateTime? SaveReviewedChatVideoCopy(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatAttachment original, string selectedPath, ChatMessage copy, Func<bool> ownsVisit,
            DeferredConversationSync deferSync, bool frame) =>
            SaveReviewedChatMediaCopy(owner, checkpoint, original, selectedPath, copy, ownsVisit, deferSync,
                frame ? "image/png" : "video/mp4", frame ? ChatVideoRangePolicy.MaximumFrameBytes : ChatVideoRangePolicy.MaximumClipBytes);

        private static DateTime? SaveReviewedChatMediaCopy(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatAttachment original, string selectedPath, ChatMessage copy, Func<bool> ownsVisit,
            DeferredConversationSync deferSync, string mediaType, long maximumBytes)
        {
            bool Owns() => ownsVisit() && owner.Messages is { } messages
                && checkpoint.Conversation.Messages is { } savedMessages && messages.Count == savedMessages.Count
                && MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                && string.Equals(original.LocalPath, selectedPath, StringComparison.Ordinal)
                && messages.SelectMany(message => message?.Attachments ?? [])
                    .Count(attachment => ReferenceEquals(attachment, original)) == 1;
            if (!Owns() || !LocalStoryboardRenderArchive.IsCanonicalId(copy.MessageId)
                || owner.Messages.Any(row => string.Equals(row?.MessageId, copy.MessageId, StringComparison.OrdinalIgnoreCase))
                || copy is not { Role: "assistant", IsStreaming: false, IsError: false, CharacterReferenceAction: null,
                    CharacterStoryScopeId: null, MediaJobId: null, Attachments: [{ SizeBytes: > 0, MediaJobId: null }] }
                || copy.Attachments[0].MediaType != mediaType || copy.Attachments[0].SizeBytes > maximumBytes
                || string.Equals(copy.Attachments[0].LocalPath, selectedPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(copy.Attachments[0].Id, original.Id, StringComparison.OrdinalIgnoreCase)
                || CloneConversation(owner) is not { } staged) return null;
            staged.Messages.Add(copy);

            // Never upsert over a different conversation revision (including
            // deletion and a newer paired import) just to append this copy.
            return SaveCore(staged, localCheckpoint: false, checkpoint,
                (candidate, durable) => Owns() && candidate.Messages.Count == durable.Messages.Count + 1
                    && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)
                    && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages[^1], JsonOpts).AsSpan()
                        .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(copy, JsonOpts)),
                retainSupersededPath: false, confirmExactWrite: Owns, deferSync: deferSync)
                ? staged.UpdatedUtc : null;
        }

        internal static DateTime? SaveStoryboardStillCopy(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            StoryboardStillComparison.Selection selection, StoryboardStillComparison.Pair reviewed, long limit,
            ChatMessage copy, Func<bool> ownsReview)
        {
            bool Matches(Conversation history) =>
                StoryboardStillComparison.MatchEditableStill(history, selection, limit, reviewed) is not null;
            bool Owns() => ownsReview() && MatchesNamedStoryboardEditableHistory(owner, checkpoint) && Matches(owner);
            if (!Owns() || !Matches(checkpoint.Conversation)
                || copy is not { Role: "assistant", IsStreaming: false, IsError: false, CharacterReferenceAction: null,
                    CharacterStoryScopeId: null, MediaJobId: null, Attachments: [{ MediaType: "image/png", SizeBytes: > 0, MediaJobId: null }] }
                || !LocalStoryboardRenderArchive.IsCanonicalId(copy.MessageId)
                || copy.Attachments[0].Id == reviewed.First.Id || copy.Attachments[0].LocalPath == reviewed.First.Path
                || CloneConversation(owner) is not { } staged) return null;
            staged.Messages.Add(copy);
            return SaveCore(staged, localCheckpoint: true, checkpoint,
                (candidate, durable) => Owns() && Matches(durable)
                    && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)
                    && candidate.Messages[^1].MessageId == copy.MessageId && Matches(candidate),
                retainSupersededPath: false, confirmExactWrite: Owns) ? staged.UpdatedUtc : null;
        }

        internal static bool SaveNumberedPinnedVideoStart(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            PinnedVideoGenerationRequest expected, long imageLimit, bool first, Func<bool> ownsVisit)
        {
            if (expected is not { Version: 2, ReferenceNumber: int number } || !ownsVisit()) return false;
            return SaveCore(owner, localCheckpoint: true, checkpoint, (candidate, durable) =>
            {
                if (!ownsVisit() || !ChatCharacterReferencePolicy.MatchesSavedNumberedVideoPin(durable, owner.Id,
                        expected.PinId, number, expected.ReferenceSetSha256, imageLimit)
                    || ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(candidate, expected, imageLimit) is not { } starting
                    || starting.MediaJobState != ChatMediaJobReconciler.Running
                    || starting.MediaJobId is not null || starting.Attachments.Count != 0) return false;
                if (first)
                    return candidate.Messages.Count >= 2 && ReferenceEquals(candidate.Messages[^1], starting)
                        && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2);

                if (ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(durable, expected, imageLimit) is not { } prior
                    || prior.MediaJobState is not (ChatMediaJobReconciler.Failed or ChatMediaJobReconciler.Cancelled)
                    || prior.Attachments.Count != 0 || prior.MediaProgressStage == ChatCharacterReferencePolicy.UnconfirmedPinnedVideoStage)
                    return false;
                // The existing retry owns exactly one recorded result row. Treat all other
                // conversation changes as concurrent work, not permission to overwrite it.
                var comparison = CloneConversation(candidate);
                if (comparison is null) return false;
                comparison.Messages[candidate.Messages.IndexOf(starting)] = prior;
                return MatchesStoryboardEditableHistory(comparison, durable);
            }, retainSupersededPath: false, confirmExactWrite: ownsVisit);
        }

        internal sealed record TrackedStoryboardClipCommit(ChatMessage Reply, DateTime UpdatedUtc);

        internal static TrackedStoryboardClipCommit? AdvanceNumberedPinnedVideo(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, PinnedVideoGenerationRequest expected, string jobId, long imageLimit,
            Func<bool> ownsVisit, ChatAttachment? clip = null, string? description = null)
        {
            if (!ownsVisit() || !MediaJobReceiptPolicy.IsJobId(jobId)
                || ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(owner, expected, imageLimit) is not { } working
                || ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(checkpoint.Conversation, expected, imageLimit) is not { } prior
                || prior.MediaJobState != ChatMediaJobReconciler.Running || working.MediaJobState != prior.MediaJobState
                || working.MediaJobId != prior.MediaJobId || prior.Attachments.Count != 0 || working.Attachments.Count != 0
                || (clip is null ? prior.MediaJobId is not null : prior.MediaJobId != jobId
                    || !ChatCharacterReferencePolicy.IsVideoOutput(clip.MediaType)
                    || clip.SizeBytes is < 12 or > ChatCharacterReferencePolicy.MaximumStoryClipBytes)
                || CloneConversation(owner) is not { } staged) return null;
            int slot = owner.Messages.IndexOf(working);
            // The kept file/job and this one row can change. Every other local
            // message and all durable metadata must still be the same.
            var result = staged.Messages[slot];
            staged.Messages[slot] = prior;
            if (!MatchesNamedStoryboardEditableHistory(staged, checkpoint)) return null;
            staged.Messages[slot] = result;
            if (clip is null) ChatMediaJobReconciler.SetJobId(result, jobId);
            else
            {
                result.IsStreaming = false;
                ChatMediaJobReconciler.ApplyCompleted(result, clip, jobId, description!);
            }
            return SaveCore(staged, localCheckpoint: true, checkpoint, (_, durable) =>
                    ownsVisit() && ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(durable, expected, imageLimit) is not null,
                retainSupersededPath: false, confirmExactWrite: ownsVisit)
                ? new(result, staged.UpdatedUtc) : null;
        }

        // Completion is staged on a copy. The guarded writer compares the exact
        // durable predecessor inside its SQLite write transaction; nothing in the
        // live message becomes Completed before successful commit.
        internal static TrackedStoryboardClipCommit? SaveTrackedStoryboardClip(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.Storyboard board,
            string requestId, string replyId, string jobId, long imageLimit, ChatAttachment clip, string digest,
            string description, Func<bool> ownsVisit, bool recovering = false, bool streamed = false)
        {
            ChatMessage? ExactReply(Conversation chat) => recovering
                ? ChatCharacterReferencePolicy.MatchInterruptedStoryboardClip(chat, board, requestId, replyId, jobId, imageLimit)
                : ChatCharacterReferencePolicy.IsRunningOwnedStoryboardClipTail(
                    chat, board, requestId, replyId, jobId, imageLimit) ? chat.Messages[^1] : null;
            if (!ownsVisit() || ExactReply(owner) is null || ExactReply(checkpoint.Conversation) is not { } savedReply
                || !ChatCharacterReferencePolicy.IsDigest(digest) || !ChatCharacterReferencePolicy.IsVideoOutput(clip.MediaType)
                || clip.SizeBytes is < 12 or > ChatCharacterReferencePolicy.MaximumStoryClipBytes
                || CloneConversation(owner) is not { } candidate || ExactReply(candidate) is not { } finished) return null;

            // Only volatile progress on the exact accepted reply can be newer
            // than its checkpoint. Preserve every later ordinary message.
            finished.MediaProgressPercent = savedReply.MediaProgressPercent;
            finished.MediaProgressStage = savedReply.MediaProgressStage;
            finished.MediaEtaSeconds = savedReply.MediaEtaSeconds;
            if (!MatchesNamedStoryboardEditableHistory(candidate, checkpoint) || !ownsVisit()) return null;

            finished.CharacterReferenceDigest = digest;
            finished.IsStreaming = false;
            ChatMediaJobReconciler.ApplyCompleted(finished, clip, jobId, description);
            bool saved = SaveCore(candidate, localCheckpoint: true, checkpoint, (_, durable) =>
                ownsVisit() && ExactReply(owner) is not null && ExactReply(durable) is not null,
                retainSupersededPath: false, confirmExactWrite: recovering || streamed ? ownsVisit : null);
            return saved ? new(finished, candidate.UpdatedUtc) : null;
        }

        internal static TrackedStoryboardClipCommit? SaveRestoredStoryboardCopy(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.Storyboard board, int ordinal, long imageLimit,
            ChatCharacterReferencePolicy.CompletedStoryboardCopy exact, ChatAttachment output, string digest, Func<bool> ownsVisit)
        {
            bool Matches(Conversation chat) =>
                ChatCharacterReferencePolicy.CaptureCompletedStoryboardCopy(chat, board, ordinal, imageLimit) == exact;
            if (!ownsVisit() || !exact.CanAdopt(output, digest) || !Matches(owner) || !Matches(checkpoint.Conversation)
                || owner.Messages.Count != checkpoint.Conversation.Messages.Count
                || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || CloneConversation(owner) is not { } candidate || !Matches(candidate)) return null;

            ChatMessage reply = candidate.Messages.Single(row => row.MessageId == exact.ReplyId);
            // Change only the physical attachment pointer, keeping the original
            // job, digest, byte length, name, reply status and every other turn.
            reply.Attachments[0].LocalPath = output.LocalPath;
            reply.Attachments[0].Id = output.Id;
            if (!ownsVisit()) return null;

            bool saved = SaveCore(candidate, localCheckpoint: true, checkpoint, (_, durable) =>
                ownsVisit() && Matches(owner) && Matches(durable)
                && owner.Messages.Count == checkpoint.Conversation.Messages.Count
                && MatchesNamedStoryboardEditableHistory(owner, checkpoint),
                retainSupersededPath: false, confirmExactWrite: ownsVisit);
            return saved ? new(reply, candidate.UpdatedUtc) : null;
        }

        // Scoped manual Retry may target a valid adjacent pair that is no longer the latest
        // chat turn. It still uses one guarded checkpoint and publishes no live reply before CAS.
        internal static TrackedStoryboardClipCommit? SaveAcceptedStoryboardRetryClip(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.ScopedStoryboardVideoRetry retry,
            string acceptedJobId, long imageLimit, ChatAttachment clip, string digest,
            string description, Func<bool> ownsVisit)
        {
            if (!ownsVisit() || retry.MatchAccepted(owner, acceptedJobId, imageLimit) is null
                || retry.MatchAccepted(checkpoint.Conversation, acceptedJobId, imageLimit, durableCopy: true) is not { } savedReply
                || !ChatCharacterReferencePolicy.IsDigest(digest) || !ChatCharacterReferencePolicy.IsVideoOutput(clip.MediaType)
                || clip.SizeBytes is < 12 or > ChatCharacterReferencePolicy.MaximumStoryClipBytes
                || CloneConversation(owner) is not { } candidate
                || retry.MatchAccepted(candidate, acceptedJobId, imageLimit, durableCopy: true) is not { } finished) return null;

            finished.MediaProgressPercent = savedReply.MediaProgressPercent;
            finished.MediaProgressStage = savedReply.MediaProgressStage;
            finished.MediaEtaSeconds = savedReply.MediaEtaSeconds;
            if (!MatchesNamedStoryboardEditableHistory(candidate, checkpoint) || !ownsVisit()) return null;
            finished.CharacterReferenceDigest = digest;
            ChatMediaJobReconciler.ApplyCompleted(finished, clip, acceptedJobId, description);
            bool saved = SaveCore(candidate, localCheckpoint: true, checkpoint, (_, durable) =>
                ownsVisit() && retry.MatchAccepted(owner, acceptedJobId, imageLimit) is not null
                && retry.MatchAccepted(durable, acceptedJobId, imageLimit, durableCopy: true) is not null,
                retainSupersededPath: false);
            return saved ? new(finished, candidate.UpdatedUtc) : null;
        }

        internal sealed record GeneratedNarrationCommit(DateTime UpdatedUtc, List<ConversationBranch> Branches);

        // Voice intake is asynchronous. Do not append to the live message list or
        // replace an independently saved history row until this exact CAS commits.
        internal static GeneratedNarrationCommit? SaveGeneratedStoryboardNarration(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.NarrationTarget target,
            ChatMessage marker, Func<bool> ownsWrite)
        {
            if (!ownsWrite() || !MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || !ChatCharacterReferencePolicy.MatchesNarrationTarget(owner, target)
                || marker is not { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StoryNarration }
                || marker.CharacterReferenceOwnerId != owner.Id || marker.CharacterStoryScopeId != target.ScopeId
                || marker.CharacterStorySceneId != target.RevisionId || !StoryNarrationWav.IsReceipt(marker.CharacterStoryNarration)
                || CloneConversation(owner) is not { } staged) return null;
            staged.Messages.Add(marker);
            bool saved = SaveCore(staged, localCheckpoint: false, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)
                && ChatCharacterReferencePolicy.MatchesNarrationTarget(durable, target)
                && candidate.Messages[^1] is { } exact
                && JsonSerializer.SerializeToUtf8Bytes(exact, JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(marker, JsonOpts)),
                confirmExactWrite: ownsWrite);
            return saved ? new(staged.UpdatedUtc, staged.Branches) : null;
        }

        internal static GeneratedNarrationCommit? SaveExactStoryboardPcmEdit(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.NarrationEditIdentity edit,
            ChatWavNarrationHandoff.Wave wave, ChatMessage marker, Func<bool> ownsWrite, DeferredConversationSync deferSync)
        {
            bool Matches(Conversation history) => ChatCharacterReferencePolicy.CaptureNarrationEditIdentity(history, edit.Target) == edit;
            bool Owns() => ownsWrite() && Matches(owner) && MatchesNamedStoryboardEditableHistory(owner, checkpoint);
            if (!Owns() || !Matches(checkpoint.Conversation) || !LocalStoryboardRenderArchive.IsCanonicalId(marker.MessageId)
                || owner.Messages.Any(row => string.Equals(row.MessageId, marker.MessageId, StringComparison.OrdinalIgnoreCase))
                || marker is not { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StoryNarration,
                    IsError: false, IsStreaming: false, Attachments.Count: 0, MediaJobId: null }
                || marker.CharacterReferenceOwnerId != owner.Id || marker.CharacterStoryScopeId != edit.Target.ScopeId
                || marker.CharacterStorySceneId != edit.Target.RevisionId || !StoryNarrationWav.IsReceipt(marker.CharacterStoryNarration)
                || string.Equals(marker.CharacterStoryNarration!.AssetId, edit.Receipt.AssetId, StringComparison.OrdinalIgnoreCase)
                || !wave.Matches(marker.CharacterStoryNarration) || CloneConversation(owner) is not { } staged) return null;
            staged.Messages.Add(marker);
            bool saved = SaveCore(staged, localCheckpoint: false, checkpoint, (candidate, durable) =>
                Owns() && Matches(durable) && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)
                && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages[^1], JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(marker, JsonOpts)),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: Owns, deferSync: deferSync);
            return saved ? new(staged.UpdatedUtc, staged.Branches) : null;
        }

        internal static GeneratedNarrationCommit? SaveReviewedChatWavNarration(Conversation owner,
            NamedStoryboardCheckpoint checkpoint, ChatWavNarrationHandoff.Source source, ChatWavNarrationHandoff.Target target,
            ChatWavNarrationHandoff.Wave wave, ChatMessage marker, Func<bool> ownsWrite)
        {
            bool Matches(Conversation history) => ChatWavNarrationHandoff.MatchesSource(history, source)
                && ChatWavNarrationHandoff.CaptureTarget(history, target.Number) == target;
            bool Owns() => ownsWrite() && Matches(owner) && MatchesNamedStoryboardEditableHistory(owner, checkpoint);
            if (!Owns() || !Matches(checkpoint.Conversation) || !LocalStoryboardRenderArchive.IsCanonicalId(marker.MessageId)
                || marker is not { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StoryNarration,
                    IsError: false, IsStreaming: false, Attachments.Count: 0, MediaJobId: null }
                || marker.CharacterReferenceOwnerId != owner.Id || marker.CharacterStoryScopeId != target.Scene.ScopeId
                || marker.CharacterStorySceneId != target.Scene.RevisionId || !StoryNarrationWav.IsReceipt(marker.CharacterStoryNarration)
                || !wave.Matches(marker.CharacterStoryNarration!) || CloneConversation(owner) is not { } staged) return null;
            staged.Messages.Add(marker);
            bool saved = SaveCore(staged, localCheckpoint: true, checkpoint, (candidate, durable) =>
                Owns() && Matches(durable) && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)
                && JsonSerializer.SerializeToUtf8Bytes(candidate.Messages[^1], JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(marker, JsonOpts)),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: Owns);
            return saved ? new(staged.UpdatedUtc, staged.Branches) : null;
        }

        internal static bool SaveNamedStoryboardSceneEdit(Conversation conversation, ChatCharacterReferencePolicy.Storyboard reviewed,
            NamedStoryboardCheckpoint checkpoint) => SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ChatCharacterReferencePolicy.MatchesNamedSceneEditPredecessor(candidate, durable, reviewed));

        internal static bool SaveWholeStoryboardMotionEdit(Conversation owner, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, int sceneNumber, ChatCharacterReferencePolicy.Scene expected,
            string fields, ChatCharacterReferencePolicy.WholeSceneStillReuse? reuse, long imageLimit,
            Func<ChatAttachment, bool> isManaged, Func<bool> ownsWrite)
        {
            ChatAttachment? confirmedPin = null, confirmedStill = null;
            Conversation? confirmedPredecessor = null;
            ChatMessage? confirmedEdit = null, confirmedNotice = null;
            return SaveCore(owner, localCheckpoint: true, checkpoint, (candidate, durable) =>
            {
                if (!ownsWrite() || sceneNumber < 1 || sceneNumber > reviewed.Scenes.Count
                    || !MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                    || !MatchesStoryboardEditableHistory(owner, durable, stagedSuffix: 2)
                    || !ChatCharacterReferencePolicy.MatchesNamedSceneEditPredecessor(candidate, durable, reviewed))
                    return false;
                var prior = reviewed.Scenes[sceneNumber - 1];
                if (prior.Id != expected.Id || prior.Still != expected.Still || prior.Motion == expected.Motion
                    || prior.RevisionId == expected.RevisionId || expected.StillLineage != reuse?.Lineage
                    || expected.StillAnchor != reuse?.Anchor
                    || candidate.Messages[^2] is not { Role: "user", IsError: false, IsStreaming: false, Attachments.Count: 0 } edit
                    || edit.MessageId != expected.RevisionId || edit.Content != fields
                    || edit.CharacterReferenceAction != ChatCharacterReferencePolicy.StoryEdit
                    || edit.CharacterReferenceOwnerId != candidate.Id || edit.CharacterStorySceneId != prior.Id
                    || edit.CharacterStoryScopeId != reviewed.ScopeId || edit.CharacterReferenceDigest != reuse?.PinDigest
                    || edit.CharacterStoryStillParentRevisionId != reuse?.ParentRevision || edit.CharacterStoryStillReuseReceipt != reuse?.Anchor
                    || candidate.Messages[^1] is not { Role: "assistant", IsError: false, IsStreaming: false, Attachments.Count: 0 } notice
                    || notice.CharacterReferenceAction != ChatCharacterReferencePolicy.StorySummary
                    || notice.CharacterReferenceOwnerId != candidate.Id
                    || ChatCharacterReferencePolicy.ReadStoryboard(candidate) is not { } updated
                    || updated.ReopenedById != reviewed.ReopenedById || updated.ScopeId != reviewed.ScopeId
                    || updated.Title != reviewed.Title || !updated.Scenes.SequenceEqual(reviewed.Scenes.Select(
                        (scene, i) => i + 1 == sceneNumber ? expected : scene))) return false;

                confirmedPredecessor = durable;
                confirmedEdit = edit;
                confirmedNotice = notice;
                if (reuse is null) return true;
                if (prior.Title != expected.Title) return false;
                var (priorStill, priorDigest) = ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(
                    durable, imageLimit, prior.RevisionId, reviewed.ScopeId);
                var (priorPin, priorPinDigest) = ChatCharacterReferencePolicy.ChooseEditSource(durable, null, imageLimit);
                if (priorStill is null || priorPin is null || priorStill.MediaType != "image/png"
                    || !string.Equals(priorPinDigest, reuse.PinDigest, StringComparison.OrdinalIgnoreCase)
                    || !isManaged(priorStill) || !isManaged(priorPin) || reuse.ParentRevision != prior.RevisionId
                    || ChatCharacterReferencePolicy.MakeStillReuseReceipt(priorStill, priorDigest) != reuse.Anchor
                    || !ChatCharacterReferencePolicy.MatchesCurrentStoryboardStill(
                        candidate, imageLimit, expected.RevisionId, reviewed.ScopeId, priorStill, priorDigest)) return false;
                confirmedPin = priorPin;
                confirmedStill = priorStill;
                return true;
            }, requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: () =>
                ownsWrite() && confirmedPredecessor is not null
                && MatchesStoryboardEditableHistory(owner, confirmedPredecessor, stagedSuffix: 2)
                && owner.Messages is { Count: >= 2 } live
                && SameSavedMessage(live[^2], confirmedEdit) && SameSavedMessage(live[^1], confirmedNotice)
                && (reuse is null || confirmedPin is not null && confirmedStill is not null
                    && isManaged(confirmedPin) && isManaged(confirmedStill)));

            static bool SameSavedMessage(ChatMessage actual, ChatMessage? exact) => exact is not null
                && JsonSerializer.SerializeToUtf8Bytes(actual, JsonOpts).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(exact, JsonOpts));
        }

        internal static bool SaveNamedStoryboardSwap(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, StorySceneSwapReceipt swap, string markerId) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ChatCharacterReferencePolicy.MatchesNamedSceneEditPredecessor(candidate, durable, reviewed)
                && candidate.Messages is { Count: >= 2 } messages
                && messages[^2] is { Role: "user" } marker && marker.MessageId == markerId
                && marker.CharacterReferenceOwnerId == candidate.Id
                && marker.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryMove
                && marker.CharacterStoryScopeId == reviewed.ScopeId && marker.CharacterStorySwap == swap
                && messages[^1] is { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StorySummary } notice
                && notice.CharacterReferenceOwnerId == candidate.Id
                && ChatCharacterReferencePolicy.MakeSceneSwapReceipt(reviewed, swap.FirstPosition, swap.SecondPosition) == swap
                && ChatCharacterReferencePolicy.ReadStoryboard(candidate) is { } projected
                && projected.Title == reviewed.Title && projected.ScopeId == reviewed.ScopeId
                && projected.ReopenedById == reviewed.ReopenedById && projected.UndoMove?.MoveId == markerId
                && projected.Scenes.SequenceEqual(reviewed.Scenes.Select((scene, index) =>
                    index + 1 == swap.FirstPosition ? reviewed.Scenes[swap.SecondPosition - 1]
                    : index + 1 == swap.SecondPosition ? reviewed.Scenes[swap.FirstPosition - 1] : scene)), requireNoStoryRenderResume: true);

        internal static bool SaveRelativeStoryboardMove(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, ChatCharacterReferencePolicy.RelativeSceneMove move,
            string markerId, Func<bool> ownsWrite) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ChatCharacterReferencePolicy.MatchesNamedSceneEditPredecessor(candidate, durable, reviewed)
                && candidate.Messages is { Count: >= 2 } rows
                && rows[^2] is { Role: "user", Attachments.Count: 0, IsError: false, IsStreaming: false } marker
                && marker.MessageId == markerId && marker.CharacterReferenceOwnerId == candidate.Id
                && marker.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryMove
                && marker.CharacterStorySwap is null && marker.CharacterStoryScopeId == reviewed.ScopeId
                && marker.CharacterStorySceneId == move.Source.Id
                && marker.Content == move.Destination.ToString(System.Globalization.CultureInfo.InvariantCulture)
                && rows[^1] is { Role: "assistant", Attachments.Count: 0, CharacterReferenceAction: ChatCharacterReferencePolicy.StorySummary } notice
                && notice.CharacterReferenceOwnerId == candidate.Id && !notice.IsError
                && ChatCharacterReferencePolicy.MatchesRelativeMoveProjection(reviewed,
                    ChatCharacterReferencePolicy.ReadStoryboard(candidate), move, markerId),
                requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: ownsWrite);

        internal static bool SaveStoryboardDirectionCopy(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, ChatCharacterReferencePolicy.Scene expected, string fields) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ChatCharacterReferencePolicy.MatchesNamedSceneEditPredecessor(candidate, durable, reviewed)
                && candidate.Messages is { Count: >= 2 } messages
                && messages[^2] is { Role: "user" } edit && edit.MessageId == expected.RevisionId && edit.Content == fields
                && edit.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryEdit
                && edit.CharacterReferenceOwnerId == candidate.Id && edit.CharacterStorySceneId == expected.Id
                && edit.CharacterStoryScopeId == reviewed.ScopeId
                && messages[^1] is { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StorySummary } notice
                && notice.CharacterReferenceOwnerId == candidate.Id
                && ChatCharacterReferencePolicy.ReadStoryboard(candidate) is { } projected
                && projected.Title == reviewed.Title && projected.ScopeId == reviewed.ScopeId
                && projected.ReopenedById == reviewed.ReopenedById
                && projected.Scenes.SequenceEqual(reviewed.Scenes.Select(scene => scene.Id == expected.Id ? expected : scene)));

        // Reopen appends only its exact lifecycle marker and success notice to the reviewed predecessor.
        internal static bool SaveStoryboardReopen(Conversation conversation, bool localCheckpoint,
            NamedStoryboardCheckpoint checkpoint, ChatCharacterReferencePolicy.ClosedStoryboard closed, string markerId) =>
            SaveCore(conversation, localCheckpoint, checkpoint, (candidate, durable) =>
                ChatCharacterReferencePolicy.PrepareStoryboardReopen(durable) == closed
                && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && candidate.Messages.Count >= 2
                && candidate.Messages[^2] is { } marker && marker.MessageId == markerId
                && marker.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryReopen
                && marker.CharacterStoryLifecycleParentId == closed.CloseId
                && candidate.Messages[^1].CharacterReferenceAction == ChatCharacterReferencePolicy.StorySummary
                && ChatCharacterReferencePolicy.ReadStoryboard(candidate) is { } reopened
                && reopened.ScopeId == closed.ScopeId && reopened.ReopenedById == markerId);

        internal static bool SaveComicCaptionInsertion(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            string draftId, int source, int after, string? imagePrompt, string requestId, string revisionId, bool keepSourcePrompt = false) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ComicCaptionInsertion.MatchesSuffix(candidate, durable, draftId, source, after, imagePrompt,
                    requestId, revisionId, keepSourcePrompt));

        // Match other literal comic revisions: only checkpoint locally here; a later
        // ordinary sync save serializes the entire conversation, including this revision.
        // The exact prior path and branches already match, so do not prune unrelated media.
        internal static bool SaveComicEndingReplacement(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            string draftId, string ending, string requestId, string revisionId, Func<bool> ownsWrite) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ComicEndingReplacement.MatchesSuffix(candidate, durable, draftId, ending, requestId, revisionId),
                retainSupersededPath: false, confirmExactWrite: ownsWrite);

        internal static bool SaveExactComicPanelSplit(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            string draftId, ComicPanelSplit.Edit? split, string requestId, string revisionId, Func<bool> ownsWrite) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && (split is null
                    ? ComicPanelSplit.MatchesRestoreSuffix(candidate, durable, draftId, requestId, revisionId)
                    : ComicPanelSplit.MatchesSuffix(candidate, durable, draftId, split, requestId, revisionId)),
                retainSupersededPath: false, confirmExactWrite: ownsWrite);

        internal static bool SaveExactOrdinaryComicRestore(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            string draftId, string requestId, string revisionId, Func<bool> ownsWrite) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ComicPreviousDraft.MatchesOrdinaryRestoreSuffix(candidate, durable, draftId, requestId, revisionId),
                retainSupersededPath: false, confirmExactWrite: ownsWrite);

        internal static bool SaveComicVisualReuse(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            string draftId, int source, int destination, string direction, string requestId, string revisionId, Func<bool> ownsWrite) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ComicVisualReuse.MatchesSuffix(candidate, durable, draftId, source, destination, direction, requestId, revisionId),
                retainSupersededPath: false, confirmExactWrite: ownsWrite);

        internal static bool SaveComicStoryboardAppend(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, ComicStoryboardBridge.AppendReview append, string sceneId) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ComicStoryboardBridge.MatchesBoard(reviewed, ChatCharacterReferencePolicy.ReadStoryboard(durable))
                && candidate.Messages is { Count: >= 2 } messages
                && messages[^2] is { } marker && marker.MessageId == sceneId && marker.Content == append.Fields
                && marker.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryScene
                && marker.CharacterStoryScopeId == reviewed.ScopeId
                && messages[^1].CharacterReferenceAction == ChatCharacterReferencePolicy.StorySummary
                && ComicStoryboardBridge.MatchesBoard(ComicStoryboardBridge.ExpectedAfterAppend(reviewed, append, sceneId),
                    ChatCharacterReferencePolicy.ReadStoryboard(candidate)));

        internal static bool SaveComicStoryboardBatchAppend(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, ComicStoryboardBridge.BatchAppendReview batch, IReadOnlyList<string> ids,
            Func<bool> ownsWrite) => SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                ownsWrite() && MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: ids.Count + 1)
                && ComicStoryboardBridge.MatchesBatchSuffix(candidate, durable, reviewed, batch, ids),
                retainSupersededPath: false, confirmExactWrite: ownsWrite);

        internal static bool SaveComicStoryboardCopy(Conversation conversation, NamedStoryboardCheckpoint checkpoint,
            ChatCharacterReferencePolicy.Storyboard reviewed, ComicStoryboardBridge.Review review, string editId, string fields) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint, (candidate, durable) =>
                MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)
                && ComicStoryboardBridge.MatchesBoard(reviewed, ChatCharacterReferencePolicy.ReadStoryboard(durable))
                && candidate.Messages is { Count: >= 2 } messages
                && messages[^2] is { Role: "user" } edit && edit.MessageId == editId && edit.Content == fields
                && edit.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryEdit
                && edit.CharacterReferenceOwnerId == candidate.Id && edit.CharacterStorySceneId == review.Scene.Id
                && edit.CharacterStoryScopeId == reviewed.ScopeId
                && messages[^1] is { Role: "assistant", CharacterReferenceAction: ChatCharacterReferencePolicy.StorySummary } notice
                && notice.CharacterReferenceOwnerId == candidate.Id
                && ComicStoryboardBridge.MatchesBoard(ComicStoryboardBridge.ExpectedAfterCopy(reviewed, review, editId),
                    ChatCharacterReferencePolicy.ReadStoryboard(candidate)));

        private static readonly JsonSerializerOptions PairedImportJson = new(JsonOpts) { AllowDuplicateProperties = false };

        internal sealed record PairedImportRow(string Id, NamedStoryboardRowIdentity? LocalRow, DateTime? RemoteUpdatedUtc);

        internal static PairedImportRow? CapturePairedImport(string id, DateTime? remoteUpdatedUtc)
        {
            try
            {
                lock (Gate)
                {
                    // Preserve fresh-profile history initialization, but don't
                    // repair/migrate or snapshot an existing store during a pull.
                    using var connection = File.Exists(AppPaths.DatabaseFile)
                        ? OpenHistoryInspection() : Open();
                    using var observation = connection.BeginTransaction(deferred: true);
                    if (ReadNamedStoryboardCheckpoint(connection, id, observation, pairedImport: true) is { } current)
                        return IsIncomingPairedVersionNewer(current, remoteUpdatedUtc)
                            ? new(id, current.Identity, remoteUpdatedUtc) : null;
                    return PairedRowExists(connection, id, observation) ? null : new(id, null, remoteUpdatedUtc);
                }
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException
                or DecoderFallbackException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal static bool TrySavePairedImport(Conversation conversation, PairedImportRow observed,
            Func<bool> ownsPull) =>
            SaveCore(conversation, localCheckpoint: true, checkpoint: null, matchesCheckpoint: null,
                pairedImport: observed, ownsPairedImport: ownsPull);

        private static bool IsIncomingPairedVersionNewer(NamedStoryboardCheckpoint local, DateTime? incoming) =>
            incoming is { Kind: DateTimeKind.Utc } remoteUpdated
            && DateTime.TryParseExact(local.Identity.UpdatedUtc, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime localUpdated)
            && localUpdated.Kind == DateTimeKind.Utc && localUpdated != default
            && local.Conversation.UpdatedUtc.Kind == DateTimeKind.Utc && local.Conversation.UpdatedUtc == localUpdated
            && localUpdated < remoteUpdated;

        private static bool PairedRowExists(SqliteConnection connection, string id, SqliteTransaction? transaction)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM conversations WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteScalar() is not null;
        }

        private static bool SaveCore(Conversation conversation, bool localCheckpoint, NamedStoryboardCheckpoint? checkpoint,
            Func<Conversation, Conversation, bool>? matchesCheckpoint, bool requireMissingConversation = false,
            bool requireNoStoryRenderResume = false, bool retainSupersededPath = true, Func<bool>? confirmExactWrite = null, DeferredConversationSync? deferSync = null,
            PairedImportRow? pairedImport = null, Func<bool>? ownsPairedImport = null)
        {
            if ((requireNoStoryRenderResume || !retainSupersededPath || confirmExactWrite is not null)
                && (checkpoint is null || requireMissingConversation)) return false;
            if (pairedImport is not null && (!localCheckpoint || checkpoint is not null || requireMissingConversation
                || conversation?.Id != pairedImport.Id || ownsPairedImport?.Invoke() != true
                || (pairedImport.RemoteUpdatedUtc is { } incoming && conversation.UpdatedUtc != incoming))) return false;
            System.Threading.Interlocked.Increment(ref _writeVersion);
            if (conversation == null || conversation.IsIncognito) return false;
            // An untouched empty conversation is intentionally not materialized on disk.
            if (conversation.Messages == null || conversation.Messages.Count == 0) return checkpoint is null && !requireMissingConversation && pairedImport is null;

            Conversation? candidate = CloneConversation(conversation);
            if (candidate == null)
            {
                Log.Write("HistoryStore.Save failed: conversation could not be cloned before persistence.");
                return false;
            }

            List<ConversationBranch> prunedBranches = new List<ConversationBranch>();
            try
            {
                string submittedView = WriteGuard.ViewOf(candidate);
                lock (Gate)
                {
                    // Reviewed exact writes require an existing store. Do not create,
                    // migrate or repair it while comparing the captured row.
                    using (SqliteConnection connection = requireNoStoryRenderResume || !retainSupersededPath || confirmExactWrite is not null || pairedImport is not null
                        ? OpenExistingHistory(SqliteOpenMode.ReadWrite) : Open())
                    {
                        // Every write reserves the row before comparing it with its predecessor.
                        // A newer write cannot replace it between verification and commit.
                        using SqliteTransaction? guardedWrite = connection.BeginTransaction(deferred: false);
                        if (requireNoStoryRenderResume && (guardedWrite is null
                            || !LocalStoryboardRenderArchive.ProvesNoResumeRow(connection, guardedWrite, candidate.Id)))
                            return false;
                        Conversation? previous;
                        if (pairedImport is not null)
                        {
                            if (guardedWrite is null || ownsPairedImport?.Invoke() != true) return false;
                            // The exact pre-GET row must still be current, even
                            // if a new local edit has an older wall-clock value.
                            var current = ReadNamedStoryboardCheckpoint(connection, candidate.Id, guardedWrite, pairedImport: true);
                            if (pairedImport.LocalRow is null)
                            {
                                if (current is not null || PairedRowExists(connection, candidate.Id, guardedWrite)) return false;
                            }
                            else if (current is null || current.Identity != pairedImport.LocalRow
                                || !IsIncomingPairedVersionNewer(current, pairedImport.RemoteUpdatedUtc)) return false;
                            previous = current?.Conversation;
                        }
                        else if (requireMissingConversation)
                        {
                            // A fresh draft has no checkpoint to compare. Reserve the row
                            // before proving absence, including unreadable existing rows.
                            using var probe = connection.CreateCommand();
                            probe.Transaction = guardedWrite;
                            probe.CommandText = "SELECT 1 FROM conversations WHERE id = $id;";
                            probe.Parameters.AddWithValue("$id", candidate.Id);
                            if (checkpoint is not null || probe.ExecuteScalar() is not null
                                || matchesCheckpoint is null || CloneConversation(candidate) is not { } empty)
                                return false;
                            empty.Messages.Clear();
                            if (!matchesCheckpoint(candidate, empty)) return false;
                            previous = null;
                        }
                        else if (checkpoint is null)
                        {
                            previous = LoadExisting(connection, candidate.Id, guardedWrite);
                            string? recoveryTitle = null;
                            if (!WriteGuard.MayOverwrite(connection, guardedWrite!, conversation, candidate, submittedView, previous,
                                copyKept: title => recoveryTitle = title))
                            {
                                guardedWrite!.Commit(); // Keeps the recovery copy, when one was needed.
                                Log.Write("HistoryStore.Save kept the newer saved chat; a stale view did not replace it.");
                                if (recoveryTitle is not null) RecoveryCopyKept?.Invoke(recoveryTitle);
                                return false;
                            }
                        }
                        else
                        {
                            NamedStoryboardCheckpoint? durable = ReadNamedStoryboardCheckpoint(connection, candidate.Id, guardedWrite);
                            if (durable is null || durable.Identity != checkpoint.Identity || matchesCheckpoint is null
                                || !matchesCheckpoint(candidate, durable.Conversation))
                                return false;
                            previous = durable.Conversation;
                        }
                        if (retainSupersededPath) prunedBranches = RetainSupersededPath(candidate, previous);

                        // If the conversation already exists and has not changed in content, preserve UpdatedUtc
                        // so selecting, loading, or toggling favorites on a chat does not bump it to the top.
                        if (pairedImport is not null)
                        {
                            // Preserve the peer version; unknown legacy versions
                            // only enter the store as newly inserted local rows.
                            candidate.UpdatedUtc = pairedImport.RemoteUpdatedUtc ?? DateTime.UtcNow;
                        }
                        else if (previous != null && !HasContentChanged(candidate, previous))
                        {
                            candidate.UpdatedUtc = previous.UpdatedUtc;
                        }
                        else
                        {
                            candidate.UpdatedUtc = DateTime.UtcNow;
                        }

                        string json = JsonSerializer.Serialize(candidate, JsonOpts);

                        using (SqliteCommand command = connection.CreateCommand())
                        {
                            if (guardedWrite is not null) command.Transaction = guardedWrite;
                            command.CommandText = @"
INSERT INTO conversations(id, title, created_utc, updated_utc, document_json)
VALUES($id, $title, $created, $updated, $json)
ON CONFLICT(id) DO UPDATE SET
    title = excluded.title,
    updated_utc = excluded.updated_utc,
    document_json = excluded.document_json;";
                            command.Parameters.AddWithValue("$id", candidate.Id);
                            command.Parameters.AddWithValue("$title", candidate.Title ?? "New chat");
                            command.Parameters.AddWithValue("$created", candidate.CreatedUtc.ToString("O"));
                            command.Parameters.AddWithValue("$updated", candidate.UpdatedUtc.ToString("O"));
                            command.Parameters.AddWithValue("$json", json);
                            if (pairedImport is not null && ownsPairedImport?.Invoke() != true) return false;
                            int affected = command.ExecuteNonQuery();
                            if (pairedImport is not null && (affected != 1 || ownsPairedImport?.Invoke() != true)) return false;
                            if (confirmExactWrite is not null)
                            {
                                string expectedSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
                                if (affected != 1 || guardedWrite is null
                                    || ReadNamedStoryboardCheckpoint(connection, candidate.Id, guardedWrite)?.Identity != new NamedStoryboardRowIdentity(
                                        expectedSha, candidate.Title ?? "New chat", candidate.CreatedUtc.ToString("O"), candidate.UpdatedUtc.ToString("O"))
                                    || !confirmExactWrite()) return false;
                            }
                        }
                        guardedWrite?.Commit();
                        // A paired import is another writer's document, never a predecessor of a local view.
                        if (pairedImport is null)
                            WriteGuard.Committed(conversation, json, WriteGuard.ViewOf(candidate),
                                checkpoint?.Identity.DocumentSha256);
                        // Fresh installs skip their empty startup backup. Make
                        // the first durable conversation eligible for a real
                        // daily recovery snapshot without changing Save success
                        // when backup I/O fails (best effort, not an archive API).
                        if (!localCheckpoint) CreateDailyBackup(connection);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("HistoryStore.Save failed: " + ex.Message);
                return false;
            }

            // Publish storage-owned state only after the durable write succeeded. The caller owns
            // Messages/title/etc.; branch retention and UpdatedUtc are the fields Save itself mutates.
            conversation.UpdatedUtc = candidate.UpdatedUtc;
            conversation.Branches = candidate.Branches ?? new List<ConversationBranch>();

            // Branch retention is bounded. Once an old branch falls outside the retention window,
            // release any PaRuX-managed attachment that is no longer referenced by the active path,
            // another retained branch, or another conversation. Do this only after the new document
            // is durable so cleanup can use the database as the authoritative retained-reference set.
            if (pairedImport is null && prunedBranches.Count > 0)
            {
                DeleteUnreferencedManagedAttachments(prunedBranches
                    .SelectMany(branch => branch.Messages ?? new List<ChatMessage>()));
            }

            // Best-effort push so a paired Android device converges on the exact durable document.
            // Never awaited: the local SQLite write above is already durable, and a temporarily
            // unreachable server must never slow down or fail a local save.
            if (!localCheckpoint)
            {
                if (deferSync is null) _ = ConversationSyncClient.Current.PushAsync(candidate);
                else deferSync.Saved = candidate;
            }
            return true;
        }

        /// <summary>
        /// Restores one retained path and immediately persists it. The live conversation is not
        /// changed until the candidate document has been committed. The path that was current before
        /// restoration is detected as a divergence by Save and retained, so switching versions stays
        /// reversible without false-success UI on I/O/SQLite failure.
        /// </summary>
        public static bool RestoreBranch(Conversation conversation, string branchId)
        {
            System.Threading.Interlocked.Increment(ref _writeVersion);
            if (conversation == null || string.IsNullOrWhiteSpace(branchId) || conversation.Branches == null)
                return false;

            Conversation? candidate = CloneConversation(conversation);
            if (candidate?.Branches == null) return false;
            ConversationBranch? branch = candidate.Branches.FirstOrDefault(value =>
                string.Equals(value.Id, branchId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (branch?.Messages == null || branch.Messages.Count == 0) return false;

            candidate.Messages = CloneMessages(branch.Messages);
            // A stale view cannot switch versions; nothing new was typed, so no recovery copy either.
            WriteGuard.Inherit(conversation, candidate, keepRefusedWork: false);
            if (!Save(candidate)) return false;

            // candidate now contains exactly the storage-owned branch metadata that was committed.
            conversation.Messages = CloneMessages(candidate.Messages);
            conversation.Branches = candidate.Branches;
            conversation.UpdatedUtc = candidate.UpdatedUtc;
            WriteGuard.Inherit(candidate, conversation, keepRefusedWork: true);
            return true;
        }

        /// <summary>Whether this view may still write to its saved chat: nothing newer replaced or removed it.
        /// Read only; the save itself repeats the check atomically.</summary>
        internal static bool IsCurrentForWrite(Conversation conversation)
        {
            if (conversation.IsIncognito || CloneConversation(conversation) is not { } candidate) return true;
            try
            {
                string view = WriteGuard.ViewOf(candidate);
                lock (Gate)
                {
                    using SqliteConnection connection = Open();
                    using SqliteTransaction probe = connection.BeginTransaction(deferred: true);
                    return WriteGuard.MayOverwrite(connection, probe, conversation, candidate, view,
                        LoadExisting(connection, candidate.Id, probe), keepCopy: false);
                }
            }
            catch (Exception ex) when (ex is SqliteException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                Log.Write("HistoryStore could not check the saved chat.");
                return true;
            }
        }

        private static Conversation? CloneConversation(Conversation conversation)
        {
            try
            {
                string json = JsonSerializer.Serialize(conversation, JsonOpts);
                return JsonSerializer.Deserialize<Conversation>(json, JsonOpts);
            }
            catch (Exception ex)
            {
                Log.Write("HistoryStore conversation clone failed: " + ex.Message);
                return null;
            }
        }

        private static bool HasContentChanged(Conversation candidate, Conversation previous)
        {
            if (!string.Equals(candidate.Title, previous.Title, StringComparison.Ordinal)) return true;

            var candMsgs = candidate.Messages ?? new List<ChatMessage>();
            var prevMsgs = previous.Messages ?? new List<ChatMessage>();
            if (candMsgs.Count != prevMsgs.Count) return true;

            for (int i = 0; i < candMsgs.Count; i++)
            {
                ChatMessage m1 = candMsgs[i];
                ChatMessage m2 = prevMsgs[i];
                if (!string.Equals(m1.Role, m2.Role, StringComparison.Ordinal)) return true;
                if (!string.Equals(m1.Content, m2.Content, StringComparison.Ordinal)) return true;
                if (!string.Equals(m1.Reasoning, m2.Reasoning, StringComparison.Ordinal)) return true;
                if (m1.IsStreaming != m2.IsStreaming) return true;
                if (m1.IsError != m2.IsError) return true;
                if (m1.TextInterruption != m2.TextInterruption || m1.TextGenerationId != m2.TextGenerationId) return true;
                if (!string.Equals(m1.CodeTaskId, m2.CodeTaskId, StringComparison.Ordinal)) return true;
                if (!string.Equals(m1.ActionKind, m2.ActionKind, StringComparison.Ordinal)) return true;
                if (!string.Equals(m1.ActionPayload, m2.ActionPayload, StringComparison.Ordinal)) return true;
                if ((m1.Attachments?.Count ?? 0) != (m2.Attachments?.Count ?? 0)) return true;
            }

            var candBranches = candidate.Branches ?? new List<ConversationBranch>();
            var prevBranches = previous.Branches ?? new List<ConversationBranch>();
            if (candBranches.Count != prevBranches.Count) return true;

            return false;
        }

        private static NamedStoryboardCheckpoint? ReadNamedStoryboardCheckpoint(SqliteConnection connection, string id,
            SqliteTransaction? transaction, bool pairedImport = false)
        {
            using var command = connection.CreateCommand();
            if (transaction is not null) command.Transaction = transaction;
            command.CommandText = """
                SELECT CAST(document_json AS BLOB), title, created_utc, updated_utc
                FROM conversations WHERE id = $id AND typeof(document_json) = 'text'
                  AND length(CAST(document_json AS BLOB)) BETWEEN 1 AND $maximum;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$maximum", pairedImport
                ? DesktopChatWireHistory.MaximumPairedDetailBytes : MaximumNamedStoryboardDocumentBytes);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.GetValue(0) is not byte[] document) return null;
            string json = new System.Text.UTF8Encoding(false, true).GetString(document);
            if (!DesktopChatWireHistory.HasShareablePrivacyMarker(json)
                || JsonSerializer.Deserialize<Conversation>(document, pairedImport ? PairedImportJson : NamedStoryboardJson) is not { IsIncognito: false } saved
                || saved.Id != id) return null;
            return new(saved, new NamedStoryboardRowIdentity(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(document)),
                reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        private static Conversation? LoadExisting(SqliteConnection connection, string id, SqliteTransaction? transaction)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT document_json FROM conversations WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            object? value = command.ExecuteScalar();
            if (value == null) return null;
            // Do not turn a hidden legacy row into a branch of a retained chat.
            // Refuse the write before branch preservation or paired publication.
            if (value is not string json || !DesktopChatWireHistory.HasShareablePrivacyMarker(json))
                throw new InvalidDataException("A previous conversation is not eligible for shared history.");
            try { return JsonSerializer.Deserialize<Conversation>(json, JsonOpts); }
            catch (Exception ex)
            {
                Log.Write("HistoryStore: previous document could not be read for branch retention: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Save is the single durable boundary for all chat mutations. If the path being saved is no
        /// longer a strict extension of the previously durable path, preserve the old path before it
        /// is overwritten. This catches RegenerateAsync and edit-and-continue without coupling the
        /// storage invariant to one UI command and also protects future mutation surfaces.
        /// </summary>
        private static List<ConversationBranch> RetainSupersededPath(Conversation current, Conversation? previous)
        {
            var pruned = new List<ConversationBranch>();
            current.Branches ??= new List<ConversationBranch>();
            if (previous == null || previous.Messages == null || previous.Messages.Count == 0) return pruned;

            // Preserve branch metadata that may exist in the durable document but be absent from a
            // stale in-memory/synced representation. Fingerprints make this merge idempotent.
            foreach (ConversationBranch previousBranch in previous.Branches ?? new List<ConversationBranch>())
            {
                if (previousBranch.Messages == null || previousBranch.Messages.Count == 0) continue;
                string fingerprint = string.IsNullOrWhiteSpace(previousBranch.Fingerprint)
                    ? PathFingerprint(previousBranch.Messages)
                    : previousBranch.Fingerprint;
                if (current.Branches.Any(branchValue => string.Equals(
                    EffectiveFingerprint(branchValue), fingerprint, StringComparison.OrdinalIgnoreCase))) continue;
                current.Branches.Add(new ConversationBranch
                {
                    Id = string.IsNullOrWhiteSpace(previousBranch.Id) ? Guid.NewGuid().ToString("N") : previousBranch.Id,
                    CreatedUtc = previousBranch.CreatedUtc,
                    ForkIndex = previousBranch.ForkIndex,
                    Fingerprint = fingerprint,
                    Reason = previousBranch.Reason,
                    Messages = CloneMessages(previousBranch.Messages)
                });
            }

            int commonPrefix = CommonPrefixLength(previous.Messages, current.Messages);
            // A strict extension is a normal appended turn. Any shorter/different path is a branch.
            bool checkpointExtension = commonPrefix == previous.Messages.Count - 1 &&
                current.Messages.Count >= previous.Messages.Count &&
                ChatMessage.IsTextCheckpointExtension(previous.Messages[commonPrefix], current.Messages[commonPrefix]);
            if (commonPrefix != previous.Messages.Count && !checkpointExtension)
            {
                string previousFingerprint = PathFingerprint(previous.Messages);
                if (!current.Branches.Any(branchValue => string.Equals(
                    EffectiveFingerprint(branchValue), previousFingerprint, StringComparison.OrdinalIgnoreCase)))
                {
                    current.Branches.Add(new ConversationBranch
                    {
                        // Order alternatives by when their path was last current, not by the
                        // moment they were archived. Otherwise Save stamps the retained path
                        // after candidate.UpdatedUtc and the active path appears first again
                        // after every Previous/Next navigation.
                        CreatedUtc = previous.UpdatedUtc,
                        ForkIndex = commonPrefix,
                        Fingerprint = previousFingerprint,
                        Reason = current.Messages.Count <= previous.Messages.Count ? "regenerate-or-edit" : "divergence",
                        Messages = CloneMessages(previous.Messages)
                    });
                }
            }

            if (current.Branches.Count > MaxRetainedBranches)
            {
                List<ConversationBranch> ordered = current.Branches
                    .OrderByDescending(branchValue => branchValue.CreatedUtc)
                    .ToList();
                pruned.AddRange(ordered.Skip(MaxRetainedBranches));
                current.Branches = ordered.Take(MaxRetainedBranches).ToList();
            }

            return pruned;
        }

        private static int CommonPrefixLength(IReadOnlyList<ChatMessage> left, IReadOnlyList<ChatMessage> right)
        {
            int count = Math.Min(left.Count, right.Count);
            for (int i = 0; i < count; i++)
            {
                string a = JsonSerializer.Serialize(BranchComparable(left[i]), JsonOpts);
                string b = JsonSerializer.Serialize(BranchComparable(right[i]), JsonOpts);
                if (!string.Equals(a, b, StringComparison.Ordinal)) return i;
            }
            return count;
        }

        /// <summary>
        /// Only fields that materially change the conversational path participate in branch
        /// detection. UI/audit metadata such as thumbs-up/down, feedback tags, training-candidate
        /// state, timestamps, streaming flags, selected skills and workstation handoff metadata must
        /// never manufacture a fake conversation version when the user has not changed the chat.
        /// Attachment identity is path-independent so Windows/Android path remapping also does not
        /// create a false branch.
        /// </summary>
        private static object BranchComparable(ChatMessage message)
        {
            return new
            {
                Role = message.Role ?? string.Empty,
                Content = message.Content ?? string.Empty,
                Reasoning = message.Reasoning ?? string.Empty,
                Attachments = (message.Attachments ?? new List<ChatAttachment>())
                    .Select(attachment => new
                    {
                        Id = attachment.Id ?? string.Empty,
                        FileName = attachment.FileName ?? string.Empty,
                        MediaType = attachment.MediaType ?? string.Empty,
                        SizeBytes = attachment.SizeBytes
                    })
                    .ToArray()
            };
        }

        private static string EffectiveFingerprint(ConversationBranch branch)
        {
            if (!string.IsNullOrWhiteSpace(branch.Fingerprint)) return branch.Fingerprint;
            return branch.Messages == null ? string.Empty : PathFingerprint(branch.Messages);
        }

        private static string PathFingerprint(IReadOnlyList<ChatMessage> messages)
        {
            string json = JsonSerializer.Serialize(messages.Select(BranchComparable).ToArray(), JsonOpts);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static List<ChatMessage> CloneMessages(IReadOnlyList<ChatMessage> messages)
        {
            string json = JsonSerializer.Serialize(messages, JsonOpts);
            return JsonSerializer.Deserialize<List<ChatMessage>>(json, JsonOpts) ?? new List<ChatMessage>();
        }

        internal static void TrySaveLocalComputerUseReceipt(Conversation conversation, ChatMessage reply)
        {
            try
            {
                lock (Gate)
                {
                    if (conversation.IsIncognito || reply.IsStreaming || reply.Role != "assistant" ||
                        reply.MessageId is not { } messageId || reply.LocalComputerUseReceipt is not { } receipt ||
                        conversation.Messages?.Any(message => ReferenceEquals(message, reply)) != true)
                        return;
                    string conversationId = conversation.Id;
                    string completedReply = reply.Content;
                    if (!ChatComputerUseReceipt.HasExactWriteScope(conversationId, messageId, completedReply, receipt))
                        return;
                    using SqliteConnection connection = Open();
                    LocalChatComputerUseArchive.TryRecord(connection, null, conversationId, messageId, completedReply, receipt);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Log.Write("Local Chat Computer Use receipt could not be saved.");
            }
        }

        internal static StoryRenderResumeTicket? ReadStoryRenderResume(Conversation conversation, bool readOnly = false)
        {
            if (conversation.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(conversation.Id)) return null;
            try
            {
                lock (Gate)
                {
                    using SqliteConnection connection = readOnly ? OpenHistoryInspection() : Open();
                    return LocalStoryboardRenderArchive.Read(connection, conversation.Id);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Log.Write("The local storyboard resume selection could not be read.");
                return null;
            }
        }

        internal static bool SaveStoryRenderResume(Conversation conversation, StoryRenderResumeTicket ticket, string? observedStaleAttempt)
        {
            if (conversation.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(conversation.Id)
                || !LocalStoryboardRenderArchive.IsValid(ticket)) return false;
            try
            {
                lock (Gate)
                {
                    using SqliteConnection connection = Open();
                    return LocalStoryboardRenderArchive.Save(connection, conversation.Id, ticket, observedStaleAttempt);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Log.Write("The local storyboard resume selection could not be saved.");
                return false;
            }
        }

        internal static string? ReadStoryRenderDiscardAttempt(Conversation conversation)
        {
            if (conversation.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(conversation.Id)) return null;
            try
            {
                lock (Gate)
                {
                    using SqliteConnection connection = Open();
                    return LocalStoryboardRenderArchive.ReadDiscardAttempt(connection, conversation.Id);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Log.Write("The identity of the local storyboard resume selection could not be read.");
                return null;
            }
        }

        internal static bool ClearStoryRenderResume(Conversation conversation, string attemptId)
        {
            if (conversation.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(conversation.Id)
                || !LocalStoryboardRenderArchive.IsCanonicalId(attemptId)) return false;
            try
            {
                lock (Gate)
                {
                    using SqliteConnection connection = Open();
                    return LocalStoryboardRenderArchive.RemoveExact(connection, conversation.Id, attemptId);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Log.Write("The local storyboard resume selection could not be cleared.");
                return false;
            }
        }

        internal static bool ClearCompletedStoryRenderResume(Conversation owner, StoryRenderResumeTicket reviewed,
            Action requireCurrentScope)
        {
            if (owner.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(owner.Id)
                || !LocalStoryboardRenderArchive.IsValid(reviewed)) return false;
            try
            {
                lock (Gate)
                {
                    requireCurrentScope();
                    using var connection = Open();
                    using var transaction = connection.BeginTransaction(deferred: false);
                    requireCurrentScope();
                    if (!LocalStoryboardRenderArchive.RemoveReviewedSelection(connection, transaction, owner.Id, reviewed))
                        return false;
                    requireCurrentScope();
                    transaction.Commit();
                    return true;
                }
            }
            catch (Exception ex) when (ex is SqliteException or UnauthorizedAccessException
                || ex is IOException and not StoryMediaException)
            {
                Log.Write("The completed storyboard resume selection could not be retired.");
                return false;
            }
        }

        internal static bool ClearReviewedFocusedStoryRender(Conversation owner, ChatCharacterReferencePolicy.Storyboard board,
            int number, long limit, StoryRenderResumeTicket ticket, Func<bool> ownsVisit)
        {
            if (owner.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(owner.Id)
                || !LocalStoryboardRenderArchive.IsValid(ticket) || !ownsVisit()) return false;
            try
            {
                lock (Gate)
                {
                    using var connection = Open();
                    using var transaction = connection.BeginTransaction(deferred: false);
                    var durable = ReadNamedStoryboardCheckpoint(connection, owner.Id, transaction)?.Conversation;
                    if (!ownsVisit() || !ChatCharacterReferencePolicy.CanDiscardFocusedStoryRender(owner, durable, board, number, limit, ticket)
                        || !ownsVisit() || !LocalStoryboardRenderArchive.RemoveReviewedFocus(connection, transaction, owner.Id, ticket)
                        || !ownsVisit()) return false;
                    transaction.Commit();
                    return true;
                }
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException
                or System.Text.DecoderFallbackException or IOException or UnauthorizedAccessException)
            {
                Log.Write("The reviewed focused storyboard selection could not be cleared.");
                return false;
            }
        }

        public static void Delete(string id)
        {
            System.Threading.Interlocked.Increment(ref _writeVersion);
            Conversation? removed = Load(id);
            try
            {
                lock (Gate)
                {
                    using (SqliteConnection connection = Open())
                    using (SqliteTransaction transaction = connection.BeginTransaction())
                    using (SqliteCommand command = connection.CreateCommand())
                    {
                        LocalChatComputerUseArchive.DeleteConversation(connection, transaction, id);
                        LocalStoryboardRenderArchive.DeleteConversation(connection, transaction, id);
                        command.Transaction = transaction;
                        command.CommandText = "DELETE FROM conversations WHERE id = $id;";
                        command.Parameters.AddWithValue("$id", id);
                        command.ExecuteNonQuery();
                        transaction.Commit();
                        WriteGuard.Deleted(id);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("HistoryStore.Delete failed: " + ex.Message);
                return;
            }

            _ = ConversationSyncClient.Current.DeleteAsync(id);
            DeleteUnreferencedManagedAttachments(removed);
        }

        private static IEnumerable<ChatMessage> AllMessages(Conversation? conversation)
        {
            if (conversation == null) yield break;
            foreach (ChatMessage message in conversation.Messages ?? new List<ChatMessage>())
                yield return message;
            foreach (ConversationBranch branch in conversation.Branches ?? new List<ConversationBranch>())
            {
                foreach (ChatMessage message in branch.Messages ?? new List<ChatMessage>())
                    yield return message;
            }
        }

        private static void DeleteUnreferencedManagedAttachments(Conversation? removed)
        {
            if (removed == null) return;
            DeleteUnreferencedManagedAttachments(AllMessages(removed));
        }

        private static void DeleteUnreferencedManagedAttachments(IEnumerable<ChatMessage> removedMessages)
        {
            try
            {
                List<ChatMessage> removed = removedMessages?.ToList() ?? new List<ChatMessage>();
                if (removed.Count == 0) return;

                var retained = new HashSet<string>(LoadAll()
                    .SelectMany(AllMessages)
                    .SelectMany(m => m.Attachments ?? new List<ChatAttachment>())
                    .Select(a => a.LocalPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p)), StringComparer.OrdinalIgnoreCase);

                foreach (string path in removed
                    .SelectMany(m => m.Attachments ?? new List<ChatAttachment>())
                    .Select(a => a.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(path) && StorageQuotaService.IsManagedPath(path)
                        && !retained.Contains(path) && File.Exists(path))
                        File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                Log.Write("HistoryStore attachment cleanup failed: " + ex.Message);
            }
        }

        /// <summary>Derives a sidebar title from the first user turn.</summary>
        public static string DeriveTitle(Conversation conversation)
        {
            if (conversation == null || conversation.Messages == null) return "New chat";
            ChatMessage? first = conversation.Messages.FirstOrDefault(m => m.Role == "user"
                && !PaRuX.Contracts.ComicStoryDraft.IsLocalStoryTurn(m.CharacterReferenceAction));
            if (first == null || string.IsNullOrWhiteSpace(first.Content)) return "New chat";

            string text = first.Content.Trim().Replace("\r", " ").Replace("\n", " ");
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            if (text.Length > 48) text = text.Substring(0, 48).TrimEnd() + "\u2026";
            return text;
        }
    }
}
