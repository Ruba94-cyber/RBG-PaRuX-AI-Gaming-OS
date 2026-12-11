using System;
using System.Linq;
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
