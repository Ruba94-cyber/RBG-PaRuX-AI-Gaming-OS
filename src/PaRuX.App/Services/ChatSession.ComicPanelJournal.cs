using System;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    // Called only with the device-local HistoryStore connection. The lock protects the live
    // path; the journal separately verifies the currently committed draft in its SQL transaction.
    private ComicPanelJournalSnapshot? OpenComicPanelJournal(SqliteConnection connection,
        Conversation owner, ChatMessage marker, ComicStoryDraft draft, ComicPanelReference? reference, bool initialize)
    {
        lock (_persistGate)
        {
            if (!TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var scope)) return null;
            ComicPanelJournal.EnsureSchema(connection);
            return ComicPanelJournal.Open(connection, scope, draft, reference, initialize);
        }
    }

    private bool CommitComicPanelJournal(SqliteConnection connection, Conversation owner,
        ChatMessage marker, ComicStoryDraft draft, ComicPanelReference? reference,
        ComicPanelPlan panel, ComicPanelState previous, ComicPanelState replacement)
    {
        lock (_persistGate)
        {
            return TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var scope) &&
                ComicPanelJournal.Commit(connection, scope, draft, reference, panel, previous, replacement);
        }
    }

    // Dormant prerequisites only: the coordinator's existing HistoryStore journal must
    // continue refusing Completed. These methods neither expose a route nor adopt stored
    // bytes into the transcript, and make no atomicity claim across the two databases.
    private bool TryStageProtectedComicPanel(SqliteConnection history, Conversation owner, ChatMessage marker,
        ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState accepted,
        ComicPanelAsset asset, ReadOnlySpan<byte> bytes, long visit, CancellationToken ct)
    {
        lock (_persistGate)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryBuildProtectedComicPanelKey(history, owner, marker, draft, reference, panel, accepted, asset, visit, out var key))
                return false;
            return ProtectedComicPanelArchive.ForCurrentDevice().TryStage(key, bytes,
                () => TryBuildProtectedComicPanelKey(history, owner, marker, draft, reference, panel, accepted, asset, visit, out var current)
                    && current == key, ct);
        }
    }

    private byte[]? ReadProtectedComicPanel(SqliteConnection history, Conversation owner, ChatMessage marker,
        ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState accepted,
        ComicPanelAsset asset, long visit, CancellationToken ct)
    {
        lock (_persistGate)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryBuildProtectedComicPanelKey(history, owner, marker, draft, reference, panel, accepted, asset, visit, out var key))
                return null;
            return ProtectedComicPanelArchive.ForCurrentDevice().Read(key,
                () => TryBuildProtectedComicPanelKey(history, owner, marker, draft, reference, panel, accepted, asset, visit, out var current)
                    && current == key, ct);
        }
    }

    // Restarts can recover a staged panel through its saved attempt, not a leaked attachment ID.
    // A durable Unconfirmed state can rediscover already-staged bytes only when it
    // retains the exact accepted job. The result remains private; no phase changes.
    private ProtectedComicPanelRecovery? RecoverProtectedComicPanel(SqliteConnection history, Conversation owner,
        ChatMessage marker, ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel,
        ComicPanelState state, long visit, CancellationToken ct)
    {
        lock (_persistGate)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryBuildProtectedComicPanelAttempt(history, owner, marker, draft, reference, panel, state, visit, recoverKnownJob: true, out var attempt))
                return null;
            return ProtectedComicPanelArchive.ForCurrentDevice().Recover(attempt,
                () => TryBuildProtectedComicPanelAttempt(history, owner, marker, draft, reference, panel, state, visit, recoverKnownJob: true, out var current)
                    && current == attempt, ct);
        }
    }

    // Dormant production seam: an owner-reviewed, already-staged receipt can be
    // adopted privately without completing a panel or enrolling any transcript attachment.
    private bool TryAdoptStagedComicPanel(Conversation owner, ChatMessage marker, ComicStoryDraft draft,
        ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState state,
        ProtectedComicPanelAttempt expected, long visit, CancellationToken ct)
    {
        lock (_persistGate)
        {
            ct.ThrowIfCancellationRequested();
            if (expected is null || owner.IsIncognito || !ReferenceEquals(owner, Conversation)) return false;
            var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
            bool OwnsVisit() => !ct.IsCancellationRequested && visit == ConversationRevision
                && ReferenceEquals(owner, Conversation) && !owner.IsIncognito
                && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake
                && !marker.IsStreaming && !marker.IsError
                && ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                && TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var scope)
                && scope == expected.Scope;
            if (!OwnsVisit()) return false;
            try
            {
                using var history = HistoryStore.OpenHistoryInspection();
                return ComicPanelJournal.TryAdoptStagedPrivate(history, expected.Scope, draft, reference, panel, state,
                    expected, ProtectedComicPanelArchive.ForCurrentDevice, OwnsVisit, ct);
            }
            catch (Exception ex) when (ex is SqliteException or System.IO.IOException
                or UnauthorizedAccessException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    // Local diagnostic seam. A positive means the exact private receipt was backed
    // by verified data during the observation, not that it can be published or that
    // the two SQLite stores share a transaction. No attachment identity is returned.
    internal bool VerifyAdoptedComicPanel(Conversation owner, ChatMessage marker, int panelNumber, long visit,
        CancellationToken ct)
    {
        lock (_persistGate)
        {
            ct.ThrowIfCancellationRequested();
            if (owner.IsIncognito || marker.IsStreaming || marker.IsError || marker.ComicStory is not { } draft
                || panelNumber < 1 || panelNumber > ComicStoryDraft.MaximumPanels
                || visit != ConversationRevision || !ReferenceEquals(owner, Conversation)
                || GamingManager.Current.IsActive || IsBusy || _characterIntake)
                return false;

            var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
            var (attachment, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            ComicPanelReference? reference = null;
            if (pin is not null)
            {
                if (attachment is null || !LocalStoryboardRenderArchive.IsCanonicalId(attachment.Id)
                    || !ChatCharacterReferencePolicy.IsDigest(digest)) return false;
                reference = new(owner.Id, attachment.Id, digest!.ToLowerInvariant());
            }
            if (!TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var scope)) return false;

            bool OwnsVisit() => !ct.IsCancellationRequested && visit == ConversationRevision
                && ReferenceEquals(owner, Conversation) && !owner.IsIncognito
                && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake
                && !marker.IsStreaming && !marker.IsError
                && ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                && TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var live) && live == scope;

            try
            {
                if (!OwnsVisit()) return false;
                using var history = HistoryStore.OpenHistoryInspection();
                return ComicPanelJournal.VerifyAdoptedPrivate(history, scope, draft, reference, panelNumber,
                    ProtectedComicPanelArchive.ForCurrentDevice, OwnsVisit, ct);
            }
            catch (Exception ex) when (ex is SqliteException or System.IO.IOException
                or UnauthorizedAccessException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    // Dormant deletion prerequisite. A future delete coordinator must supply
    // acknowledgement of the exact user-requested deletion; absence alone is not consent.
    // This does not retry, alter or coordinate the normal history/sync operation.
    private static ProtectedComicPanelDeletion InvalidateAcknowledgedComicChatDeletion(
        SqliteConnection history, string exactDeletedChatId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(exactDeletedChatId, "N", out var id) || id == Guid.Empty || exactDeletedChatId != id.ToString("N"))
            return ProtectedComicPanelDeletion.Invalid;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var command = history.CreateCommand();
            command.CommandText = "SELECT 1 FROM conversations WHERE id=$chat;";
            command.Parameters.AddWithValue("$chat", exactDeletedChatId);
            if (command.ExecuteScalar() is not null) return ProtectedComicPanelDeletion.Unavailable;
            return ProtectedComicPanelArchive.ForCurrentDevice().InvalidateDeletedChat(exactDeletedChatId, ct);
        }
        catch (SqliteException) { return ProtectedComicPanelDeletion.Unavailable; }
    }

    private bool TryBuildProtectedComicPanelKey(SqliteConnection history, Conversation owner, ChatMessage marker,
        ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState accepted,
        ComicPanelAsset asset, long visit, out ProtectedComicPanelKey key)
    {
        key = null!;
        if (!TryBuildProtectedComicPanelAttempt(history, owner, marker, draft, reference, panel, accepted, visit, recoverKnownJob: false, out var current))
            return false;
        key = new(current.Scope, current.DraftSha256, current.PanelId, current.AttemptId, current.JobId, current.Reference, asset);
        return true;
    }

    private bool TryBuildProtectedComicPanelAttempt(SqliteConnection history, Conversation owner, ChatMessage marker,
        ComicStoryDraft draft, ComicPanelReference? reference, ComicPanelPlan panel, ComicPanelState state,
        long visit, bool recoverKnownJob, out ProtectedComicPanelAttempt current)
    {
        current = null!;
        if (ConversationRevision != visit || GamingManager.Current.IsActive
            || !TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var scope)
            || ComicPanelJournal.BindProtectedAttempt(history, scope, draft, reference, panel, state, recoverKnownJob) is not { } attempt
            || ConversationRevision != visit || GamingManager.Current.IsActive
            || !TryBindLiveComicPanelJournal(owner, marker, draft, reference, out var after) || after != scope)
            return false;
        current = attempt;
        return true;
    }

    private bool TryBindLiveComicPanelJournal(Conversation owner, ChatMessage marker,
        ComicStoryDraft draft, ComicPanelReference? reference, out ComicPanelScope scope)
    {
        scope = null!;
        if (!ReferenceEquals(owner, Conversation) || owner.IsIncognito ||
            !ReferenceEquals(draft, marker.ComicStory) || marker.Role != "assistant" ||
            marker.CharacterReferenceOwnerId != owner.Id || marker.MessageId is not { } markerId ||
            !ReferenceEquals(marker, owner.Messages.LastOrDefault(m => m.CharacterReferenceAction ==
                ChatCharacterReferencePolicy.StoryComicDraft))) return false;
        var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        if (reference is null)
        {
            if (pin is not null) return false;
        }
        else
        {
            var (attachment, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            if (pin is null || reference.ChatId != owner.Id || attachment?.Id != reference.AttachmentId ||
                !string.Equals(digest, reference.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        }
        scope = new(owner.Id, markerId, markerId);
        return true;
    }
}
