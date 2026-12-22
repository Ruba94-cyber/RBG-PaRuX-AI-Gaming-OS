using System.Threading;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ComicPanelJournalSnapshot(
    int Version, ComicPanelScope Scope, string DraftSha256, ComicPanelReference? Reference, ComicPanelItem[] Items);

/// <summary>Device-local history database journal. The live owner must also be fenced by the caller.
/// This does not register filesystem attachments and refuses completed-state publication.</summary>
internal static class ComicPanelJournal
{
    private const int Version = 1;
    private const int MaxJournalBytes = 64 * 1024;
    private const int MaxChatBytes = 16 * 1024 * 1024;
    private const int MaxRevisionsPerChat = 32; // Refuse rather than evict a prior journal.
    private const string DraftAction = "story-comic-draft";
    private static readonly JsonSerializerOptions Strict = new()
    {
        MaxDepth = 12,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal const string TableSchema = """
        CREATE TABLE IF NOT EXISTS local_comic_panel_journal(
          chat_id TEXT NOT NULL, revision_id TEXT NOT NULL, document_json BLOB NOT NULL,
          PRIMARY KEY(chat_id, revision_id),
          FOREIGN KEY(chat_id) REFERENCES conversations(id) ON DELETE CASCADE
        );
        """;

    internal static void EnsureSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = TableSchema;
        command.ExecuteNonQuery();
    }

    internal static ComicPanelJournalSnapshot? Open(SqliteConnection connection,
        ComicPanelScope scope, ComicStoryDraft expected, ComicPanelReference? reference, bool initialize)
    {
        try
        {
            using SqliteTransaction tx = connection.BeginTransaction(deferred: !initialize);
            if (!ReadDraft(connection, tx, scope, expected, reference, out string digest)) return null;
            byte[]? bytes = ReadJournal(connection, tx, scope);
            if (bytes is not null) return Validate(bytes, scope, digest, expected, reference);
            if (!initialize) return null;
            var snapshot = new ComicPanelJournalSnapshot(Version, scope, digest, reference,
                expected.Panels.Select(p => new ComicPanelItem(ComicPanelPlan.New(p.Number, p.Caption, p.ImagePrompt), new())).ToArray());
            using var command = Command(connection, tx, scope, """
                INSERT INTO local_comic_panel_journal(chat_id,revision_id,document_json)
                SELECT $chat,$revision,$document
                WHERE (SELECT COUNT(*) FROM local_comic_panel_journal WHERE chat_id=$chat) < $limit
                ON CONFLICT(chat_id,revision_id) DO NOTHING;
                """);
            command.Parameters.AddWithValue("$document", JsonSerializer.SerializeToUtf8Bytes(snapshot, Strict));
            command.Parameters.AddWithValue("$limit", MaxRevisionsPerChat);
            if (command.ExecuteNonQuery() != 1) return null;
            tx.Commit();
            return snapshot;
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Bind only the exact persisted accepted job. Recovery may also inspect an
    /// Unconfirmed observation of that known job, never an attempt whose acceptance was unknown.</summary>
    internal static ProtectedComicPanelAttempt? BindProtectedAttempt(SqliteConnection connection,
        ComicPanelScope scope, ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel,
        ComicPanelState state, bool recoverKnownJob)
    {
        if (state.Asset is not null || !Id(state.AttemptId) || !Id(state.JobId)
            || (state.Phase != ComicPanelPhase.Accepted && !(recoverKnownJob && state.Phase == ComicPanelPhase.Unconfirmed))
            || Open(connection, scope, draft, reference, initialize: false) is not { } journal
            || !journal.Items.Any(item => item.Panel == panel && item.State == state))
            return null;
        return new(scope, journal.DraftSha256, panel.PanelId, state.AttemptId!, state.JobId!, reference);
    }

    /// <summary>One positive, read-only HistoryStore observation for an exact ordered panel.
    /// No pixel data, asset identity or remote job identity escape this check.</summary>
    internal static bool VerifyAdoptedPrivate(SqliteConnection history, ComicPanelScope scope,
        ComicStoryDraft draft, ComicPanelReference? reference, int panelNumber,
        Func<ProtectedComicPanelArchive> archive, Func<bool> ownsVisit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (panelNumber < 1 || panelNumber > ComicStoryDraft.MaximumPanels || !ownsVisit()
            || Open(history, scope, draft, reference, initialize: false) is not { } journal
            || panelNumber > journal.Items.Length)
            return false;

        ComicPanelItem exact = journal.Items[panelNumber - 1];
        ProtectedComicPanelAttempt? ObserveAttempt() => ownsVisit() ? BindProtectedAttempt(history, scope, draft,
            reference, exact.Panel, exact.State, recoverKnownJob: true) : null;
        if (ObserveAttempt() is not { } attempt || attempt.DraftSha256 != journal.DraftSha256 || !ownsVisit()) return false;
        ct.ThrowIfCancellationRequested();
        using var recovery = archive().RecoverAdoptedPrivate(attempt, () => ObserveAttempt() == attempt && ownsVisit(), ct);
        return recovery is not null && ObserveAttempt() == attempt && ownsVisit() && !ct.IsCancellationRequested;
    }

    /// <summary>Adopts one already-staged private receipt for the caller's exact saved attempt.
    /// History is read-only. This does not complete the journal or expose the attachment.</summary>
    internal static bool TryAdoptStagedPrivate(SqliteConnection history, ComicPanelScope scope,
        ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState state,
        ProtectedComicPanelAttempt expected, Func<ProtectedComicPanelArchive> archive, Func<bool> ownsVisit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected is null) return false;
        bool OwnsAttempt() => !ct.IsCancellationRequested && ownsVisit()
            && BindProtectedAttempt(history, scope, draft, reference, panel, state, recoverKnownJob: true) == expected
            && ownsVisit();
        return OwnsAttempt() && archive().TryAdoptPrivate(expected, OwnsAttempt, ct) && OwnsAttempt();
    }

    internal static bool Commit(SqliteConnection connection, ComicPanelScope scope, ComicStoryDraft expected,
        ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState previous, ComicPanelState replacement)
    {
        // There is no crash-atomic filesystem/attachment adoption in this journal.
        if (replacement.Phase == ComicPanelPhase.Completed || !Transition(previous, replacement, reference)) return false;
        try
        {
            using SqliteTransaction tx = connection.BeginTransaction();
            if (!ReadDraft(connection, tx, scope, expected, reference, out string digest)) return false;
            byte[]? before = ReadJournal(connection, tx, scope);
            if (before is null || Validate(before, scope, digest, expected, reference) is not { } current) return false;
            int index = Array.FindIndex(current.Items, item => item.Panel == panel && item.State == previous);
            if (index < 0 || current.Items.Where((_, i) => i != index).Any(item =>
                item.State.AttemptId == replacement.AttemptId ||
                (replacement.JobId is { } job && item.State.JobId == job))) return false;
            current.Items[index] = new ComicPanelItem(panel, replacement);
            byte[] after = JsonSerializer.SerializeToUtf8Bytes(current, Strict);
            if (after.Length > MaxJournalBytes) return false;
            using var command = Command(connection, tx, scope, """
                UPDATE local_comic_panel_journal SET document_json=$after
                WHERE chat_id=$chat AND revision_id=$revision AND document_json=$before;
                """);
            command.Parameters.AddWithValue("$before", before);
            command.Parameters.AddWithValue("$after", after);
            if (command.ExecuteNonQuery() != 1) return false;
            tx.Commit();
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException) { return false; }
    }

    private static bool ReadDraft(SqliteConnection connection, SqliteTransaction tx, ComicPanelScope scope,
        ComicStoryDraft expected, ComicPanelReference? reference, out string digest)
    {
        digest = string.Empty;
        // The current draft contract has no explicit parent revision yet. Its own exact marker IDs
        // supply the initial story and revision identity; do not infer continuity by title or ordinal.
        if (!Id(scope.ChatId) || !Id(scope.RevisionId) || scope.StoryId != scope.RevisionId ||
            expected.Panels is not { } expectedPanels || !expected.IsValid(expectedPanels.Length)) return false;
        using var command = Command(connection, tx, scope, """
            SELECT document_json FROM conversations WHERE id=$chat
              AND typeof(document_json)='text' AND length(CAST(document_json AS BLOB)) BETWEEN 1 AND $max;
            """);
        command.Parameters.AddWithValue("$max", MaxChatBytes);
        if (command.ExecuteScalar() is not string json) return false;
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (!CanonicalFields(root, RootFields) || Text(root, "Id") != scope.ChatId || !root.TryGetProperty("IsIncognito", out var incognito) ||
            incognito.ValueKind != JsonValueKind.False || !root.TryGetProperty("Messages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array) return false;
        JsonElement active = default, activePin = default;
        int matches = 0;
        foreach (var message in messages.EnumerateArray())
        {
            if (!CanonicalFields(message, MarkerFields)) return false;
            if (Text(message, "MessageId") == scope.RevisionId) matches++;
            string? action = Text(message, "CharacterReferenceAction");
            if (action == DraftAction) active = message;
            if (action is "pin" or "clear" && Text(message, "CharacterReferenceOwnerId") == scope.ChatId)
            {
                if (Text(message, "Role") != "user" || !CanonicalFields(message, PinFields)) return false;
                activePin = action == "pin" ? message : default;
            }
        }
        if (matches != 1 || Text(active, "Role") != "assistant" || Text(active, "MessageId") != scope.RevisionId ||
            Text(active, "CharacterReferenceOwnerId") != scope.ChatId || !active.TryGetProperty("ComicStory", out var draft))
            return false;
        if (!NullOrText(active, "CharacterStoryLifecycleParentId") || !NullOrText(active, "CharacterReferenceDigest")) return false;
        string? pin = Text(active, "CharacterStoryLifecycleParentId");
        string? fingerprint = Text(active, "CharacterReferenceDigest");
        if (reference is null ? pin is not null || fingerprint is not null :
            reference.ChatId != scope.ChatId || !Id(reference.AttachmentId) || pin != reference.AttachmentId ||
            !Hash(reference.Sha256) || !string.Equals(fingerprint, reference.Sha256, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!MatchesDurablePin(activePin, reference)) return false;
        if (draft.Deserialize<ComicStoryDraft>(Strict) is not { } persisted || !persisted.IsValid(expectedPanels.Length)) return false;
        byte[] expectedJson = JsonSerializer.SerializeToUtf8Bytes(expected, Strict);
        if (!expectedJson.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(persisted, Strict))) return false;
        digest = Convert.ToHexString(SHA256.HashData(expectedJson)).ToLowerInvariant();
        return true;
    }

    private static bool MatchesDurablePin(JsonElement pin, ComicPanelReference? reference)
    {
        if (reference is null) return pin.ValueKind == JsonValueKind.Undefined;
        if (pin.ValueKind != JsonValueKind.Object
            || !string.Equals(Text(pin, "CharacterReferenceDigest"), reference.Sha256, StringComparison.OrdinalIgnoreCase)
            || !pin.TryGetProperty("Attachments", out var attachments) || attachments.ValueKind != JsonValueKind.Array)
            return false;

        int count = attachments.GetArrayLength(), selected = 1;
        bool hasIndex = pin.TryGetProperty("CharacterReferenceIndex", out var index) && index.ValueKind != JsonValueKind.Null;
        bool hasDigests = pin.TryGetProperty("CharacterReferenceDigests", out var digests) && digests.ValueKind != JsonValueKind.Null;
        if (hasIndex || hasDigests)
        {
            if (count is < 2 or > 3 || !hasIndex || index.ValueKind != JsonValueKind.Number
                || !index.TryGetInt32(out selected) || selected < 1 || selected > count
                || !hasDigests || digests.ValueKind != JsonValueKind.Array || digests.GetArrayLength() != count)
                return false;
            var seenDigests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in digests.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: 64 } value
                    || !value.All(char.IsAsciiHexDigit) || !seenDigests.Add(value)) return false;
            }
            if (!string.Equals(digests[selected - 1].GetString(), reference.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        }
        else if (count != 1) return false;

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attachment in attachments.EnumerateArray())
        {
            string? id = Text(attachment, "Id");
            if (!CanonicalFields(attachment, AttachmentFields) || !Id(id) || !seenIds.Add(id!)) return false;
        }
        return Text(attachments[selected - 1], "Id") == reference.AttachmentId;
    }

    private static byte[]? ReadJournal(SqliteConnection connection, SqliteTransaction tx, ComicPanelScope scope)
    {
        using var command = Command(connection, tx, scope, """
            SELECT CASE WHEN typeof(document_json)='blob' AND length(document_json) BETWEEN 1 AND $max
              THEN document_json ELSE X'' END
            FROM local_comic_panel_journal WHERE chat_id=$chat AND revision_id=$revision;
            """);
        command.Parameters.AddWithValue("$max", MaxJournalBytes);
        return command.ExecuteScalar() as byte[];
    }

    private static ComicPanelJournalSnapshot? Validate(byte[] bytes, ComicPanelScope scope, string digest,
        ComicStoryDraft draft, ComicPanelReference? reference)
    {
        if (bytes.Length is < 1 or > MaxJournalBytes ||
            JsonSerializer.Deserialize<ComicPanelJournalSnapshot>(bytes, Strict) is not { } value ||
            value.Version != Version || value.Scope != scope || value.Reference != reference ||
            value.DraftSha256 != digest || value.Items is null || value.Items.Length != draft.Panels.Length)
            return null;
        var seenPanels = new HashSet<string>();
        var seenJobs = new HashSet<string>();
        var seenAttempts = new HashSet<string>();
        for (int i = 0; i < value.Items.Length; i++)
        {
            if (value.Items[i] is not { Panel: { } panel, State: { } state } ||
                !Id(panel.PanelId) || !seenPanels.Add(panel.PanelId) || panel.Number != i + 1 ||
                panel.Caption != draft.Panels[i].Caption || panel.Prompt != draft.Panels[i].ImagePrompt ||
                !ValidState(state, reference) || (state.JobId is { } job && !seenJobs.Add(job)) ||
                (state.AttemptId is { } attempt && !seenAttempts.Add(attempt))) return null;
        }
        // Reject structurally plausible missing/defaulted members rather than reopening an assumed NotStarted row.
        return bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(value, Strict)) ? value : null;
    }

    // Recovery may restore only the original bytes of a journal that the
    // normal exact-draft validator would reopen. No archive or job is opened.
    internal static bool CanRecoverExactJournal(SqliteConnection projected, SqliteTransaction write,
        string chat, string revision, string parentDocument, byte[] bytes)
    {
        if (bytes.Length is < 1 or > MaxJournalBytes || !Id(chat) || !Id(revision)) return false;
        try
        {
            ComicPanelScope scope = new(chat, revision, revision);
            if (JsonSerializer.Deserialize<ComicPanelJournalSnapshot>(bytes, Strict) is not { } journal
                || journal.Scope != scope) return false;
            using var parent = JsonDocument.Parse(parentDocument,
                new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
            if (!parent.RootElement.TryGetProperty("Messages", out var messages)
                || messages.ValueKind != JsonValueKind.Array) return false;
            ComicStoryDraft? draft = null;
            foreach (var marker in messages.EnumerateArray())
            {
                if (Text(marker, "MessageId") != revision || Text(marker, "CharacterReferenceAction") != DraftAction)
                    continue;
                if (draft is not null || !marker.TryGetProperty("ComicStory", out var value)) return false;
                draft = value.Deserialize<ComicStoryDraft>(Strict);
                if (draft is null) return false;
            }
            return draft is not null && ReadDraft(projected, write, scope, draft, journal.Reference, out string digest)
                && Validate(bytes, scope, digest, draft, journal.Reference) is not null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { return false; }
    }

    private static bool ValidState(ComicPanelState state, ComicPanelReference? reference) =>
        state.Asset is null && (state.Phase == ComicPanelPhase.NotStarted
            ? state == new ComicPanelState()
            : state.Reference == reference && Id(state.AttemptId) && (state.Phase switch
            {
                ComicPanelPhase.Submitting => state.JobId is null,
                ComicPanelPhase.Accepted or ComicPanelPhase.Cancelled or ComicPanelPhase.Failed => Id(state.JobId),
                ComicPanelPhase.Unconfirmed => state.JobId is null || Id(state.JobId),
                _ => false,
            }));

    private static bool Transition(ComicPanelState a, ComicPanelState b, ComicPanelReference? reference) =>
        ValidState(a, reference) && ValidState(b, reference) && (a.Phase == ComicPanelPhase.NotStarted
            ? b.Phase == ComicPanelPhase.Submitting
            : a.AttemptId == b.AttemptId && (a.Phase, b.Phase) switch
            {
                (ComicPanelPhase.Submitting, ComicPanelPhase.Accepted) => true,
                (ComicPanelPhase.Submitting, ComicPanelPhase.Unconfirmed) => b.JobId is null,
                (ComicPanelPhase.Accepted or ComicPanelPhase.Unconfirmed, ComicPanelPhase.Unconfirmed) => a.JobId == b.JobId,
                (ComicPanelPhase.Accepted or ComicPanelPhase.Unconfirmed, ComicPanelPhase.Failed or ComicPanelPhase.Cancelled) =>
                    a.JobId is not null && a.JobId == b.JobId,
                _ => false,
            });

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction tx, ComicPanelScope scope, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$chat", scope.ChatId);
        command.Parameters.AddWithValue("$revision", scope.RevisionId);
        return command;
    }

    private static readonly string[] RootFields = ["Id", "IsIncognito", "Messages"];
    private static readonly string[] MarkerFields = ["Role", "MessageId", "CharacterReferenceAction", "CharacterReferenceOwnerId",
        "CharacterStoryLifecycleParentId", "CharacterReferenceDigest", "ComicStory"];

    private static readonly string[] PinFields = ["Attachments", "CharacterReferenceIndex", "CharacterReferenceDigests"];
    private static readonly string[] AttachmentFields = ["Id"];

    private static bool CanonicalFields(JsonElement element, string[] fields)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (JsonProperty property in element.EnumerateObject())
            foreach (string field in fields)
                if (!property.NameEquals(field) && string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase))
                    return false;
        return true;
    }

    private static bool NullOrText(JsonElement obj, string name) =>
        !obj.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.String;
    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    private static bool Id(string? id) => Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N");
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
