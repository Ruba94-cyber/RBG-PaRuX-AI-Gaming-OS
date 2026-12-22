using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Stops a stale in-memory chat from replacing a saved chat that changed, or was removed, after that
    /// view was loaded or last saved. Nothing here is persisted: each live <see cref="Conversation"/>
    /// remembers the exact row it came from, and the stored format is unchanged.
    ///
    /// Every check runs inside the caller's immediate write transaction, so the row cannot change between
    /// the comparison and the write. A refused write that carries unsaved work is kept as a separate
    /// "Recovered copy of" chat; the saved row is left exactly as it was.
    /// </summary>
    internal sealed class ConversationWriteGuard
    {
        internal const string RecoveredTitlePrefix = "Recovered copy of ";
        private const int MaximumSuccessors = 4096;

        private sealed record Baseline(string Id, string RowSha, string ViewSha, bool KeepRefusedWork = true,
            string? CopyId = null, string? CopySha = null);

        private readonly ConditionalWeakTable<Conversation, Baseline> _baselines = new();
        // Rows replaced by a write that had already proved its exact predecessor. Such a write may come
        // from a detached copy of the live chat, which keeps the older baseline until its next save.
        private readonly Dictionary<string, string> _successors = new(StringComparer.Ordinal);
        private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private readonly JsonSerializerOptions _json;

        public ConversationWriteGuard(JsonSerializerOptions json) => _json = json;

        /// <summary>What the person can see and change. UpdatedUtc and ProjectId are assigned by saving
        /// itself, so they do not count as unsaved work.</summary>
        public string ViewOf(Conversation conversation)
        {
            JsonNode node = JsonSerializer.SerializeToNode(conversation, _json)!;
            JsonObject document = node.AsObject();
            document.Remove(nameof(Conversation.UpdatedUtc));
            document.Remove(nameof(Conversation.ProjectId));
            return Sha(document.ToJsonString());
        }

        /// <summary>A live chat was just read from the row holding <paramref name="rowJson"/>.</summary>
        public void Observe(Conversation loaded, string rowJson)
        {
            // Compare like with like: later saves hash a serialized copy of the live object.
            Conversation? copy = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(loaded, _json), _json);
            if (copy is null) return;
            _baselines.AddOrUpdate(loaded, new Baseline(loaded.Id, Sha(rowJson), ViewOf(copy)));
        }

        /// <summary>A detached copy keeps the source's predecessor, so copying never bypasses the check.</summary>
        public void Inherit(Conversation source, Conversation copy, bool keepRefusedWork)
        {
            if (_baselines.TryGetValue(source, out Baseline? baseline))
                _baselines.AddOrUpdate(copy, baseline with { KeepRefusedWork = keepRefusedWork });
        }

        /// <summary>
        /// True when <paramref name="candidate"/> may replace the current row. False means the row is newer
        /// or gone; unsaved work is then written to a recovery copy in the same transaction, which the
        /// caller must still commit.
        /// </summary>
        /// <param name="source">The live object the candidate was copied from.</param>
        /// <param name="submittedView"><see cref="ViewOf"/> of the candidate before saving changed it.</param>
        /// <param name="previous">The current row as parsed by the caller; null when absent or unreadable.</param>
        /// <param name="keepCopy">False only for a read-only question, which writes nothing.</param>
        /// <param name="copyKept">Receives the recovery copy's title; act on it only after the commit.</param>
        public bool MayOverwrite(SqliteConnection connection, SqliteTransaction transaction, Conversation source,
            Conversation candidate, string submittedView, Conversation? previous, bool keepCopy = true,
            Action<string>? copyKept = null)
        {
            string? row = ReadRow(connection, transaction, candidate.Id);
            _baselines.TryGetValue(source, out Baseline? baseline);
            if (baseline?.Id != candidate.Id) baseline = null;

            if (row is null)
            {
                // Never bring back a chat that was deleted here, under this id or any other.
                lock (_sync)
                    if (_deleted.Contains(candidate.Id)) return false;
                if (baseline is null) return true;
            }
            else
            {
                if (baseline is null) return previous is not null; // An unreadable row is never replaced.
                if (Sha(row) == baseline.RowSha) return true;
            }

            // A view with nothing unsaved has nothing to contribute: navigation must leave the row alone.
            if (submittedView == baseline.ViewSha) return false;
            if (row is not null && (Succeeds(baseline.RowSha, Sha(row))
                || previous is not null && Contains(candidate, previous))) return true;

            if (keepCopy && baseline.KeepRefusedWork)
            {
                string title = KeepCopy(connection, transaction, source, candidate, baseline);
                copyKept?.Invoke(title);
            }
            return false;
        }

        /// <summary>Records a committed write. Call after the commit, while still holding the store gate.</summary>
        /// <param name="replacedRowSha">Only for a write that proved its exact predecessor first.</param>
        public void Committed(Conversation source, string rowJson, string viewSha, string? replacedRowSha)
        {
            string sha = Sha(rowJson);
            if (_baselines.TryGetValue(source, out Baseline? old) && old.Id == source.Id)
                _baselines.AddOrUpdate(source, old with { RowSha = sha, ViewSha = viewSha, KeepRefusedWork = true });
            else
                _baselines.AddOrUpdate(source, new Baseline(source.Id, sha, viewSha));

            if (replacedRowSha is null || replacedRowSha == sha) return;
            lock (_sync)
            {
                if (_successors.Count >= MaximumSuccessors) _successors.Clear();
                _successors[replacedRowSha] = sha;
            }
        }

        public void Deleted(string id)
        {
            lock (_sync) _deleted.Add(id);
        }

        private bool Succeeds(string from, string to)
        {
            lock (_sync)
            {
                for (int step = 0; step <= _successors.Count; step++)
                {
                    if (!_successors.TryGetValue(from, out string? next)) return false;
                    if (next == to) return true;
                    from = next;
                }
                return false;
            }
        }

        /// <summary>True when writing the candidate loses nothing from the current row.</summary>
        private bool Contains(Conversation candidate, Conversation current)
        {
            if (candidate.Title != current.Title || candidate.IsFavorite != current.IsFavorite
                || candidate.BackgroundColor != current.BackgroundColor
                || candidate.BackgroundImage != current.BackgroundImage
                || candidate.CodingRunPermissionMode != current.CodingRunPermissionMode
                || candidate.Messages is null || current.Messages is null
                || candidate.Messages.Count < current.Messages.Count) return false;
            for (int i = 0; i < current.Messages.Count; i++)
                if (JsonSerializer.Serialize(candidate.Messages[i], _json)
                    != JsonSerializer.Serialize(current.Messages[i], _json)) return false;
            return true;
        }

        private string KeepCopy(SqliteConnection connection, SqliteTransaction transaction, Conversation source,
            Conversation candidate, Baseline baseline)
        {
            // One copy per stale view, updated in place. A copy that was itself changed or removed is left
            // alone and a new one is started.
            string? copyId = baseline.CopyId;
            if (copyId is not null)
            {
                string? existing = ReadRow(connection, transaction, copyId);
                if (existing is null || Sha(existing) != baseline.CopySha) copyId = null;
            }
            copyId ??= Guid.NewGuid().ToString("N");

            Conversation copy = JsonSerializer.Deserialize<Conversation>(
                JsonSerializer.Serialize(candidate, _json), _json)!;
            copy.ParentConversationId = candidate.Id;
            copy.Id = copyId;
            copy.Title = ConversationBranching.MakeTitle(RecoveredTitlePrefix, candidate.Title);
            copy.UpdatedUtc = DateTime.UtcNow;
            string json = JsonSerializer.Serialize(copy, _json);

            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO conversations(id, title, created_utc, updated_utc, document_json)
                VALUES($id, $title, $created, $updated, $json)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title, updated_utc = excluded.updated_utc, document_json = excluded.document_json;
                """;
            command.Parameters.AddWithValue("$id", copy.Id);
            command.Parameters.AddWithValue("$title", copy.Title);
            command.Parameters.AddWithValue("$created", copy.CreatedUtc.ToString("O"));
            command.Parameters.AddWithValue("$updated", copy.UpdatedUtc.ToString("O"));
            command.Parameters.AddWithValue("$json", json);
            command.ExecuteNonQuery();
            // If the caller's commit fails, the next attempt sees no such row and starts a new copy.
            _baselines.AddOrUpdate(source, baseline with { CopyId = copyId, CopySha = Sha(json) });
            return copy.Title;
        }

        private static string? ReadRow(SqliteConnection connection, SqliteTransaction transaction, string id)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT document_json FROM conversations WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            object? value = command.ExecuteScalar();
            return value is null ? null : value as string ?? string.Empty;
        }

        private static string Sha(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
