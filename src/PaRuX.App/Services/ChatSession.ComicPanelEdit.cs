using System;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal ComicDiscussionMode? PrepareComicPanelEdit(ChatMessage target) => CaptureComicDraft(target);

    internal bool SavePreparedComicPanelEdit(ComicDiscussionMode selection, int number, ComicPanelField field, string text) =>
        ApplyLiteralComicPanelEdit(new(text.Trim(), number, Discuss: false, Valid: true, EditPanelField: field),
            incompatibleInput: false, discussionMode: _comicDiscussion, expectedDraft: selection);

    internal bool TryRestorePreviousComicDraft(ChatMessage target)
    {
        Conversation owner = Conversation;
        ChatMessage request, revision;
        bool discussionChanged = false;
        lock (_persistGate)
        {
            if (!ReferenceEquals(owner, Conversation) || CaptureComicDraft(target) is not { } exact
                || (_comicDiscussion is { } active && !MatchesComicDiscussion(active))
                || ComicPreviousDraft.Resolve(owner, target) is not { } restored)
                return false;
            var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
            var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            if (IsBusy || _characterIntake || GamingManager.Current.IsActive
                || !exact.Matches(Conversation, LatestComicDraft(owner), pin, image?.Id, digest))
                return false;

            request = new()
            {
                Role = "user", Content = T("Restore previous comic draft text.", "Ripristina il testo della bozza precedente."),
                MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
                CharacterReferenceOwnerId = owner.Id
            };
            revision = new()
            {
                Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
                CharacterReferenceOwnerId = owner.Id, CharacterStoryPromptEditId = target.MessageId,
                CharacterStoryLifecycleParentId = image?.Id, CharacterReferenceDigest = digest, ComicStory = restored,
                Content = FormatComicDraft(restored, textOnlyNotice: T(
                    "Restored the previous prose, captions and image descriptions as a new local draft. No images changed.",
                    "Racconto, didascalie e descrizioni precedenti sono stati ripristinati in una nuova bozza locale. Nessuna immagine è stata modificata."))
            };

            owner.Messages.Add(request);
            owner.Messages.Add(revision);
            bool saved = false;
            try { saved = HistoryStore.Save(owner, localCheckpoint: true); }
            finally
            {
                if (!saved)
                {
                    owner.Messages.Remove(revision);
                    owner.Messages.Remove(request);
                }
            }
            if (!saved) return false;
            if (_comicDiscussion is { } discussion)
            {
                _comicDiscussion = discussion.RebindAfterSavedRevision(owner, revision, pin, image?.Id, digest);
                discussionChanged = true;
            }
        }

        try
        {
            if (ReferenceEquals(owner, Conversation)) MessageAdded?.Invoke(request);
            if (ReferenceEquals(owner, Conversation))
            {
                MessageAdded?.Invoke(revision);
                if (discussionChanged) RaiseState();
            }
        }
        catch (Exception) { }
        return true;
    }

    private bool ApplyLiteralComicPanelEdit(ComicStoryCommand command, bool incompatibleInput,
        ComicDiscussionMode? discussionMode, ComicDiscussionMode? expectedDraft = null)
    {
        Conversation owner = Conversation;
        if (IsBusy || _characterIntake || GamingManager.Current.IsActive) return false;
        bool DiscussionMatches() => discussionMode is null ? _comicDiscussion is null : MatchesComicDiscussion(discussionMode);
        if (owner.IsIncognito || incompatibleInput || !command.Valid || !DiscussionMatches())
        {
            if (expectedDraft is null) RecordStoryNotice(T("In a saved chat, specify one panel and its replacement text. Do not attach files or select a skill for this edit.",
                "In una chat salvata, indica una vignetta e il testo da sostituire. Non allegare file né selezionare una skill per questa modifica."), error: true);
            return false;
        }

        var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
        string? pinId = image?.Id;
        ChatMessage? parent = LatestComicDraft(owner);
        ComicStoryDraft? draft = parent?.ComicStory;
        string? parentId = parent?.MessageId;
        if (expectedDraft is not null && !expectedDraft.Matches(owner, parent, pin, pinId, digest)) return false;
        if (parent is null || !LocalStoryboardRenderArchive.IsCanonicalId(parentId)
            || (pin is not null && (image is null || !LocalStoryboardRenderArchive.IsCanonicalId(pinId)
                || !ChatCharacterReferencePolicy.IsDigest(digest)))
            || parent.CharacterStoryLifecycleParentId != pinId || parent.CharacterReferenceDigest != digest
            || draft?.EditPanel(command.Count, command.EditPanelField, command.Text) is not { } updated)
        {
            if (expectedDraft is null) RecordStoryNotice(T("This panel or text could not be used in the current comic draft. The draft and images were not changed.",
                "Non è stato possibile usare questa vignetta o questo testo nella bozza corrente. Bozza e immagini non sono cambiate."), error: true);
            return false;
        }

        bool caption = command.EditPanelField == ComicPanelField.Caption;
        string label = caption ? T("caption", "didascalia") : T("image description", "descrizione dell’immagine");
        string notice = T($"Changed only panel {command.Count} {label}. The previous draft and any existing images were kept. No image was generated or changed.",
            $"Modificata solo la {label} della vignetta {command.Count}. La bozza precedente e le eventuali immagini sono rimaste invariate. Nessuna immagine è stata generata o modificata.");
        var request = new ChatMessage
        {
            Role = "user", Content = T($"Change comic panel {command.Count} {label}: ", $"Cambia la {label} della vignetta {command.Count}: ") + command.Text,
            MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
            CharacterReferenceOwnerId = owner.Id
        };
        var revision = new ChatMessage
        {
            Role = "assistant", Content = FormatComicDraft(updated, textOnlyNotice: notice),
            MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
            CharacterReferenceOwnerId = owner.Id, CharacterStoryPromptEditId = parentId,
            CharacterStoryLifecycleParentId = pinId, CharacterReferenceDigest = digest, ComicStory = updated
        };

        lock (_persistGate)
        {
            var (currentImage, currentDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            if (!ReferenceEquals(owner, Conversation) || owner.IsIncognito || IsBusy || _characterIntake || GamingManager.Current.IsActive
                || !DiscussionMatches() || !ReferenceEquals(parent, LatestComicDraft(owner))
                || (expectedDraft is not null && !expectedDraft.Matches(owner, parent, pin, currentImage?.Id, currentDigest))
                || parent.MessageId != parentId || !ReferenceEquals(parent.ComicStory, draft)
                || !ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                || currentImage?.Id != pinId || currentDigest != digest
                || parent.CharacterStoryLifecycleParentId != pinId || parent.CharacterReferenceDigest != digest) return false;

            owner.Messages.Add(request);
            owner.Messages.Add(revision);
            bool saved = false;
            try { saved = HistoryStore.Save(owner, localCheckpoint: true); }
            finally
            {
                if (!saved)
                {
                    owner.Messages.Remove(revision);
                    owner.Messages.Remove(request);
                }
            }
            if (!saved) return false;
            if (discussionMode is not null && ReferenceEquals(_comicDiscussion, discussionMode))
                _comicDiscussion = discussionMode.RebindAfterSavedRevision(owner, revision, pin, pinId, digest);
        }

        try
        {
            MessageAdded?.Invoke(request);
            if (ReferenceEquals(owner, Conversation))
            {
                MessageAdded?.Invoke(revision);
                if (discussionMode is not null) RaiseState();
            }
        }
        catch (Exception) { }
        return true;
    }
}
