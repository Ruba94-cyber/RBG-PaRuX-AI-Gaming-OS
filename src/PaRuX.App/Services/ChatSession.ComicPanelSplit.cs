using System;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    // Null split is the explicit Restore Previous for a proven split, not
    // a general restore or a request to derive missing text from assets.
    private bool TryCommitExactComicPanelSplit(ChatMessage? target, ComicPanelSplit.Edit? split, bool incompatibleInput,
        ComicDiscussionMode? discussionMode)
    {
        Conversation owner = Conversation;
        string ownerId = owner.Id;
        long visit = ConversationRevision;
        bool OwnsVisit() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && ConversationRevision == visit
            && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;
        bool Refuse(string message)
        {
            if (ReferenceEquals(owner, Conversation) && owner.Id == ownerId && ConversationRevision == visit)
                RecordStoryNotice(message, error: true, persist: false);
            return false;
        }
        if (incompatibleInput || owner.IsIncognito || (split is not null && !ComicPanelSplit.Valid(split)))
            return Refuse(T("In a saved chat, use “Split comic panel 2: first caption | second caption | new image description” without attachments or a skill.",
                "In una chat salvata, usa «Dividi la vignetta 2 del fumetto: prima didascalia | seconda didascalia | nuova descrizione» senza allegati o skill."));

        string unchanged = T("The same saved text-only draft, distinct captions and a new image description are required, with space for one more panel. No text or images changed.",
            "Servono la stessa bozza testuale salvata, due didascalie distinte, una nuova descrizione e spazio per un’altra vignetta. Nessun testo o immagine è cambiato.");
        ChatMessage request, revision;
        lock (_persistGate)
        {
            if (!OwnsVisit() || !ReferenceEquals(_comicDiscussion, discussionMode)
                || (discussionMode is not null && !MatchesComicDiscussion(discussionMode))) return false;
            target ??= LatestComicDraft(owner);
            if (target is not { MessageId: { } draftId, Attachments.Count: 0 }
                || CaptureComicDraft(target) is not { } exact
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                return Refuse(unchanged);

            ComicStoryDraft? updated;
            if (split is not null)
                updated = ComicPanelSplit.FromSaved(checkpoint.Conversation, draftId, split);
            else
            {
                var saved = LatestComicDraft(checkpoint.Conversation);
                updated = saved?.MessageId == draftId
                    && ComicPreviousDraft.ResolveMarker(checkpoint.Conversation, saved, requireUnchangedPinEvent: true) is { } predecessor
                    && ComicPanelSplit.MatchesRecordedSplit(checkpoint.Conversation, predecessor, saved)
                    ? ComicStoryChat.CaptureRequestDraft(predecessor.ComicStory) : null;
            }
            if (updated is null) return Refuse(unchanged);

            var updatedSnapshot = ComicStoryChat.CaptureRequestDraft(updated);
            request = new()
            {
                Role = "user", Content = split is null
                    ? T("Restore previous comic draft text.", "Ripristina il testo della bozza precedente.")
                    : split.Command(italian: T("en", "it") == "it"),
                MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
                CharacterReferenceOwnerId = ownerId
            };
            revision = new()
            {
                Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
                CharacterReferenceOwnerId = ownerId, CharacterStoryPromptEditId = draftId,
                CharacterStoryLifecycleParentId = target.CharacterStoryLifecycleParentId,
                CharacterReferenceDigest = target.CharacterReferenceDigest, ComicStory = updated,
                Content = FormatComicDraft(updated, textOnlyNotice: split is null
                    ? T("Restored the original text-only panel arrangement. Images are unchanged.",
                        "Ripristinata la disposizione originale delle vignette testuali. Le immagini non sono cambiate.")
                    : T($"Split panel {split.Panel} into two text beats. The narrative, character reference and existing images are unchanged.",
                        $"Vignetta {split.Panel} divisa in due momenti testuali. Il racconto, il personaggio di riferimento e le immagini esistenti non cambiano."))
            };

            bool staged = false;
            bool OwnsWrite()
            {
                if (!OwnsVisit() || !ReferenceEquals(_comicDiscussion, discussionMode)
                    || !ReferenceEquals(LatestComicDraft(owner), staged ? revision : target)
                    || target.Attachments.Count != 0) return false;
                if (staged && (owner.Messages.Count < 2 || !ReferenceEquals(owner.Messages[^2], request)
                    || !ReferenceEquals(owner.Messages[^1], revision)
                    || !ComicStoryChat.MatchesRequestDraft(revision.ComicStory, updatedSnapshot))) return false;
                var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
                var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
                return exact.Matches(owner, target, pin, image?.Id, digest);
            }
            if (!OwnsWrite()) return false;
            owner.Messages.Add(request);
            owner.Messages.Add(revision);
            staged = true;
            bool savedRevision = false;
            try
            {
                savedRevision = HistoryStore.SaveExactComicPanelSplit(owner, checkpoint, draftId, split,
                    request.MessageId!, revision.MessageId!, OwnsWrite);
            }
            finally
            {
                if (!savedRevision)
                {
                    owner.Messages.Remove(revision);
                    owner.Messages.Remove(request);
                }
            }
            if (!savedRevision)
                return OwnsVisit() && Refuse(T("The saved edit could not be confirmed. No text or image changed.",
                    "Non è stato possibile confermare la modifica salvata. Nessun testo o immagine è cambiato."));
            // Only a successful guarded write can reset the transient discussion.
            if (discussionMode is not null && OwnsWrite())
            {
                var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
                var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
                _comicDiscussion = new(owner, revision, updated, pin, image?.Id, digest);
            }
        }

        if (OwnsVisit())
        {
            PublishWholeSceneEditRow(new(owner, ownerId, visit, request, revision));
            PublishWholeSceneEditRow(new(owner, ownerId, visit, revision, request));
            try { if (discussionMode is not null && OwnsVisit()) RaiseState(); }
            catch (Exception) { } // The local checkpoint already committed.
        }
        return true;
    }
}
