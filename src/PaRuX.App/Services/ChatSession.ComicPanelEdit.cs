using System;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal ComicDiscussionMode? PrepareComicPanelEdit(ChatMessage target) => CaptureComicDraft(target);

    internal bool SavePreparedComicStoryText(ComicDiscussionMode selection, ComicStoryTextField field, string text, Func<bool> ownsReview)
    {
        ComicStoryCommand? command = field switch
        {
            ComicStoryTextField.Title => new(text.Trim(), 0, Discuss: false, Valid: true, RenameTitle: true),
            ComicStoryTextField.Narrative => new(text.Trim(), 0, Discuss: false, Valid: true, ReplaceNarrative: true),
            ComicStoryTextField.Continuity => new(text.Trim(), 0, Discuss: false, Valid: true, EditContinuity: true),
            _ => null
        };
        return command is not null && ApplyLiteralComicPanelEdit(command, incompatibleInput: false,
            discussionMode: _comicDiscussion, expectedDraft: selection, ownsPreparedStoryReview: ownsReview);
    }

    internal bool SavePreparedComicStoryTextChanges(ComicDiscussionMode selection, ComicStoryTextChanges changes, Func<bool> ownsReview) =>
        changes.FieldMask switch
        {
            ComicStoryTextChanges.TitleField => SavePreparedComicStoryText(selection, ComicStoryTextField.Title, changes.Title!, ownsReview),
            ComicStoryTextChanges.NarrativeField => SavePreparedComicStoryText(selection, ComicStoryTextField.Narrative, changes.Narrative!, ownsReview),
            ComicStoryTextChanges.ContinuityField => SavePreparedComicStoryText(selection, ComicStoryTextField.Continuity, changes.Continuity!, ownsReview),
            int batch when ComicStoryTextChanges.IsBatchMask(batch) => ApplyLiteralComicPanelEdit(
                new(string.Empty, 0, Discuss: false, Valid: true), incompatibleInput: false,
                discussionMode: _comicDiscussion, expectedDraft: selection,
                ownsPreparedStoryReview: ownsReview, preparedStoryChanges: changes),
            _ => false
        };

    internal bool SavePreparedComicPanelEdit(ComicDiscussionMode selection, int number, ComicPanelField field, string text) =>
        ApplyLiteralComicPanelEdit(new(text.Trim(), number, Discuss: false, Valid: true, EditPanelField: field),
            incompatibleInput: false, discussionMode: _comicDiscussion, expectedDraft: selection);

    internal bool SavePreparedComicPanelText(ComicDiscussionMode selection, int number, string caption, string imagePrompt) =>
        ApplyLiteralComicPanelEdit(new(caption.Trim(), number, Discuss: false, Valid: true),
            incompatibleInput: false, discussionMode: _comicDiscussion, expectedDraft: selection,
            pairedImagePrompt: imagePrompt.Trim());

    internal bool SavePreparedComicPanelAppend(ComicDiscussionMode selection, string caption, string imagePrompt) =>
        ApplyLiteralComicPanelEdit(new(caption.Trim(), 0, Discuss: false, Valid: true, AppendPanel: true,
            AppendImagePrompt: imagePrompt.Trim()), incompatibleInput: false, discussionMode: _comicDiscussion,
            expectedDraft: selection);

    internal bool SavePreparedComicPanelInsertionBefore(ComicDiscussionMode selection, int number, string caption, string imagePrompt) =>
        ApplyLiteralComicPanelEdit(new(caption.Trim(), 0, Discuss: false, Valid: true,
            InsertBefore: number, AppendImagePrompt: imagePrompt.Trim()), incompatibleInput: false,
            discussionMode: _comicDiscussion, expectedDraft: selection);

    internal bool SavePreparedComicPanelMove(ComicDiscussionMode selection, int number, int position) =>
        ApplyLiteralComicPanelEdit(new(string.Empty, number, Discuss: false, Valid: true, MovePanelTo: position),
            incompatibleInput: false, discussionMode: _comicDiscussion, expectedDraft: selection);

    internal bool SavePreparedComicPanelImageSwap(ComicDiscussionMode selection, int number, int other) =>
        ApplyLiteralComicPanelEdit(new(string.Empty, number, Discuss: false, Valid: true,
            SwapPanelWith: other, SwapOnlyImagePrompts: true), incompatibleInput: false,
            discussionMode: _comicDiscussion, expectedDraft: selection);

    internal bool SavePreparedComicPanelRemoval(ComicDiscussionMode selection, int number) =>
        ApplyLiteralComicPanelEdit(new(string.Empty, number, Discuss: false, Valid: true, RemovePanel: true),
            incompatibleInput: false, discussionMode: _comicDiscussion, expectedDraft: selection);

    internal bool RestorePreviousComicDraftFromChat(bool incompatibleInput, ComicDiscussionMode? expectedDiscussion)
    {
        if (incompatibleInput)
        {
            PublishComicRestoreRefusal(Conversation, ConversationRevision);
            return false;
        }
        var owner = Conversation;
        long visit = ConversationRevision;
        if (LatestComicDraft(owner) is { } target)
        {
            if (ComicPanelSplit.HasSplitRequest(owner, target))
            {
                if (TryCommitExactComicPanelSplit(target, split: null, incompatibleInput: false, expectedDiscussion))
                    return true;
                RecordStoryNotice(T("The previous draft for this comic and reference could not be restored. Nothing changed.",
                    "Non è stato possibile ripristinare la bozza precedente di questo fumetto e riferimento. Nessuna modifica effettuata."), error: true);
                return false;
            }
            if (TryRestorePreviousComicDraft(target, expectedDiscussion)) return true;
        }

        // A refusal must not call Persist against a possibly newer durable conversation.
        if (ReferenceEquals(owner, Conversation) && ConversationRevision == visit && !owner.IsIncognito)
            PublishComicRestoreRefusal(owner, visit);
        return false;
    }

    // Card rendering consults only the live text projection. The click still
    // needs the independently checked durable history, reference and visit.
    internal bool CanOfferComicTextRestore(ChatMessage target)
    {
        lock (_persistGate)
        {
            var owner = Conversation;
            return !owner.IsIncognito && target.Attachments.Count == 0
                && ReferenceEquals(target, LatestComicDraft(owner))
                && ComicPreviousDraft.ResolveMarker(owner, target,
                    requireUnchangedPinEvent: target.ComicStoryBatchFields is not null) is { Attachments.Count: 0 };
        }
    }

    internal bool TryRestorePreviousComicDraft(ChatMessage target, Func<bool> ownsCard)
    {
        if (!ownsCard()) return false;
        return ComicPanelSplit.HasSplitRequest(Conversation, target)
            ? TryCommitExactComicPanelSplit(target, split: null, incompatibleInput: false, _comicDiscussion)
            : TryRestorePreviousComicDraft(target, _comicDiscussion, ownsCard);
    }

    internal event Action<Conversation, long>? ComicRestoreRefused;

    private void PublishComicRestoreRefusal(Conversation owner, long visit)
    {
        try { ComicRestoreRefused?.Invoke(owner, visit); }
        catch (Exception) { } // Feedback does not change the stored conversation.
    }

    private bool TryRestorePreviousComicDraft(ChatMessage target, ComicDiscussionMode? expectedDiscussion, Func<bool>? ownsCard = null)
    {
        Conversation owner = Conversation;
        string ownerId = owner.Id;
        long visit = ConversationRevision;
        bool OwnsVisit() => (ownsCard?.Invoke() ?? true) && ReferenceEquals(owner, Conversation)
            && owner.Id == ownerId && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;
        ChatMessage request, revision;
        bool discussionChanged = false;
        lock (_persistGate)
        {
            if (!OwnsVisit() || CaptureComicDraft(target) is not { } exact || target.MessageId is not { } draftId
                || !ReferenceEquals(_comicDiscussion, expectedDiscussion)
                || (expectedDiscussion is { } active && !MatchesComicDiscussion(active))
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || ComicPreviousDraft.RestoreOrdinaryFromSaved(checkpoint.Conversation, draftId) is not { } restored)
                return false;

            var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
            var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            request = new()
            {
                Role = "user", Content = T("Restore previous comic draft text.", "Ripristina il testo della bozza precedente."),
                MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
                CharacterReferenceOwnerId = ownerId
            };
            revision = new()
            {
                Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
                CharacterReferenceOwnerId = ownerId, CharacterStoryPromptEditId = draftId,
                CharacterStoryLifecycleParentId = image?.Id, CharacterReferenceDigest = digest, ComicStory = restored,
                ComicStoryBatchFields = target.ComicStoryBatchFields,
                Content = FormatComicDraft(restored, textOnlyNotice: T(
                    "Restored the previous text as a new local draft. No images changed.",
                    "Il testo precedente è stato ripristinato in una nuova bozza locale. Nessuna immagine è stata modificata."))
            };

            bool staged = false;
            bool OwnsWrite()
            {
                if (!OwnsVisit() || !ReferenceEquals(_comicDiscussion, expectedDiscussion)
                    || !ReferenceEquals(LatestComicDraft(owner), staged ? revision : target)
                    || (staged && (owner.Messages.Count < 2 || !ReferenceEquals(owner.Messages[^2], request)
                        || !ReferenceEquals(owner.Messages[^1], revision)))) return false;
                var currentPin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
                var (currentImage, currentDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
                return exact.Matches(owner, target, currentPin, currentImage?.Id, currentDigest);
            }

            if (!OwnsWrite()) return false;
            owner.Messages.Add(request);
            owner.Messages.Add(revision);
            staged = true;
            bool saved = false;
            try
            {
                saved = HistoryStore.SaveExactOrdinaryComicRestore(owner, checkpoint, draftId, request.MessageId!,
                    revision.MessageId!, OwnsWrite);
            }
            finally
            {
                if (!saved)
                {
                    owner.Messages.Remove(revision);
                    owner.Messages.Remove(request);
                }
            }
            if (!saved) return false;
            if (_comicDiscussion is { } discussion && OwnsWrite())
            {
                _comicDiscussion = discussion.RebindAfterSavedRevision(owner, revision, pin, image?.Id, digest);
                discussionChanged = true;
            }
        }

        if (OwnsVisit())
        {
            PublishWholeSceneEditRow(new(owner, ownerId, visit, request, revision));
            PublishWholeSceneEditRow(new(owner, ownerId, visit, revision, request));
            try { if (discussionChanged && OwnsVisit()) RaiseState(); }
            catch (Exception) { } // The local checkpoint already committed.
        }
        return true;
    }

    private bool ApplyLiteralComicPanelEdit(ComicStoryCommand command, bool incompatibleInput,
        ComicDiscussionMode? discussionMode, ComicDiscussionMode? expectedDraft = null, string? pairedImagePrompt = null,
        Func<bool>? ownsPreparedStoryReview = null, ComicStoryTextChanges? preparedStoryChanges = null)
    {
        Conversation owner = Conversation;
        long ownerRevision = ConversationRevision;
        string ownerId = owner.Id;
        bool PreparedReviewCurrent() => ownsPreparedStoryReview is null
            || (owner.Id == ownerId && ConversationRevision == ownerRevision && ownsPreparedStoryReview());
        int? moveTo = command.MovePanelTo;
        int? swapWith = command.SwapPanelWith;
        int? copyCaptionTo = command.CopyCaptionTo;
        int? reuseVisualIn = command.ReuseVisualPromptIn;
        int? insertCopiedCaption = command.InsertCopiedCaptionAfter;
        bool duplicatePanel = command.DuplicatePanelWithVisualChange;
        bool replaceEnding = command.ReplaceEnding;
        bool OwnsDuplicateVisit() => ReferenceEquals(owner, Conversation) && ConversationRevision == ownerRevision
            && owner.Id == ownerId && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;
        bool restorePanelField = command.RestorePanelFieldFromPrevious;
        bool fromChatPair = command.PairedImagePrompt is not null;
        pairedImagePrompt ??= command.PairedImagePrompt;
        void Refuse(string text) => RecordStoryNotice(text, error: true, persist: !command.RequireSavedCharacter && !duplicatePanel && !reuseVisualIn.HasValue && !replaceEnding);
        if (IsBusy || _characterIntake || GamingManager.Current.IsActive || !PreparedReviewCurrent()) return false;
        bool DiscussionMatches() => discussionMode is null ? _comicDiscussion is null : MatchesComicDiscussion(discussionMode);
        if (owner.IsIncognito || incompatibleInput || !command.Valid || !DiscussionMatches())
        {
            if (expectedDraft is null) Refuse(command.RequireSavedCharacter
                ? T("In a saved chat, use “Using the same saved character, update the text of comic panel 2: caption | image description” without attachments or a skill.",
                    "In una chat salvata, usa «Con lo stesso personaggio salvato, aggiorna il testo della vignetta 2 del fumetto: didascalia | descrizione» senza allegati o skill.")
                : fromChatPair
                ? T("In a saved chat, use “Update the text of comic panel 2: caption | image description” without attachments or a skill.",
                    "In una chat salvata, usa «Aggiorna il testo della vignetta 2 del fumetto: didascalia | descrizione» senza allegati o skill.")
                : restorePanelField
                ? T("In a saved chat, use “Restore the previous caption for comic panel 2” or ask for its previous image description, without attachments or a skill.",
                    "In una chat salvata, usa «Ripristina la didascalia precedente della vignetta 2» oppure chiedi la descrizione precedente, senza allegati o skill.")
                : replaceEnding
                ? T("In a saved chat, use “Replace the comic ending: The keeper returns.” without attachments or a skill.",
                    "In una chat salvata, usa «Sostituisci il finale del fumetto: Il custode torna.» senza allegati o skill.")
                : command.ReplaceNarrative
                ? T("In a saved chat, use “Replace the comic story text: Your new story” without attachments or a skill.",
                    "In una chat salvata, usa «Sostituisci il racconto del fumetto: Il tuo nuovo racconto» senza allegati o skill.")
                : command.EditContinuity
                ? T("In a saved chat, use “Change comic continuity: Shared details” without attachments or a skill.",
                    "In una chat salvata, usa «Cambia la continuità del fumetto: Dettagli condivisi» senza allegati o skill.")
                : command.RenameTitle
                ? T("In a saved chat, use “Rename the comic: New title” without attachments or a skill.",
                    "In una chat salvata, usa «Rinomina il fumetto: Nuovo titolo» senza allegati o skill.")
                : duplicatePanel
                ? T("Use “Duplicate comic panel 2 after panel 4 with this visual change: a closer view” in the saved chat, without attachments or a skill.",
                    "Usa «Duplica la vignetta 2 del fumetto dopo la vignetta 4 con questa modifica visiva: un’inquadratura più ravvicinata» nella chat salvata, senza allegati o skill.")
                : insertCopiedCaption.HasValue
                ? T("In a saved chat, use “Reuse the caption from comic panel 2 in a new panel after 3: new image description” without attachments or a skill.",
                    "In una chat salvata, usa «Riusa la didascalia della vignetta 2 del fumetto in una nuova vignetta dopo la vignetta 3: nuova descrizione» senza allegati o skill.")
                : command.InsertBefore.HasValue
                ? T("In a saved chat, use “Insert a comic panel before 1: caption | image description” without attachments or a skill.",
                    "In una chat salvata, usa «Inserisci una vignetta del fumetto prima della vignetta 1: didascalia | descrizione» senza allegati o skill.")
                : command.InsertAfter.HasValue
                ? T("In a saved chat, use “Insert a comic panel after 2: caption | image description” without attachments or a skill.",
                    "In una chat salvata, usa «Inserisci una vignetta del fumetto dopo la vignetta 2: didascalia | descrizione» senza allegati o skill.")
                : command.AppendPanel
                ? T("In a saved chat, use “Add a comic panel: caption | image description” without attachments or a skill.",
                    "In una chat salvata, usa «Aggiungi una vignetta al fumetto: didascalia | descrizione» senza allegati o skill.")
                : command.RemovePanel
                ? T("In a saved chat, use “Remove comic panel 2” without attachments or a skill.",
                    "In una chat salvata, usa «Rimuovi la vignetta 2 dal fumetto» senza allegati o skill.")
                : reuseVisualIn.HasValue
                ? T("Use “Reuse the image description from comic panel 1 in panel 2 with this visual change: side angle” in the saved chat, without attachments or a skill.",
                    "Usa «Riusa la descrizione dell’immagine della vignetta 1 nella vignetta 2 con questa modifica visiva: inquadratura laterale» nella chat salvata, senza allegati o skill.")
                : copyCaptionTo.HasValue
                ? T("In a saved chat, use “Copy the caption from comic panel 2 to panel 3” without attachments or a skill.",
                    "In una chat salvata, usa «Copia la didascalia della vignetta 2 del fumetto nella vignetta 3» senza allegati o skill.")
                : command.SwapOnlyCaptions
                ? T("In a saved chat, use “Swap captions for comic panels 1 and 3” without attachments or a skill.",
                    "In una chat salvata, usa «Scambia le didascalie delle vignette 1 e 3 del fumetto» senza allegati o skill.")
                : command.SwapOnlyImagePrompts
                ? T("In a saved chat, use “Swap image descriptions for comic panels 1 and 3” without attachments or a skill.",
                    "In una chat salvata, usa «Scambia le descrizioni delle vignette 1 e 3 del fumetto» senza allegati o skill.")
                : swapWith.HasValue
                ? T("In a saved chat, use “Swap comic panels 1 and 3” without attachments or a skill.",
                    "In una chat salvata, usa «Scambia le vignette 1 e 3 del fumetto» senza allegati o skill.")
                : moveTo.HasValue ? T("In a saved chat, use “Move comic panel 3 to position 1” without attachments or a skill.",
                    "In una chat salvata, usa «Sposta la vignetta 3 del fumetto alla posizione 1» senza allegati o skill.")
                : T("In a saved chat, specify one panel and its replacement text. Do not attach files or select a skill for this edit.",
                    "In una chat salvata, indica una vignetta e il testo da sostituire. Non allegare file né selezionare una skill per questa modifica."));
            return false;
        }

        var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        var (image, digest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
        string? pinId = image?.Id;
        ChatMessage? parent = LatestComicDraft(owner);
        ComicStoryDraft? draft = parent?.ComicStory;
        string? parentId = parent?.MessageId;
        if (expectedDraft is not null && !expectedDraft.Matches(owner, parent, pin, pinId, digest)) return false;
        string? precedingId = restorePanelField ? parent?.CharacterStoryPromptEditId : null;
        ComicStoryDraft? restoreCurrent = restorePanelField && draft is { Panels: { } currentPanels } && draft.IsValid(currentPanels.Length)
            ? ComicStoryChat.CaptureRequestDraft(draft) : null;
        ComicStoryDraft? pairSnapshot = fromChatPair && draft is { Panels: { } pairedPanels } && draft.IsValid(pairedPanels.Length)
            ? ComicStoryChat.CaptureRequestDraft(draft) : null;
        ComicStoryDraft? restorePrevious = restorePanelField && parent is not null
            ? ComicPreviousDraft.Resolve(owner, parent, requireUnchangedPinEvent: true) : null;
        ComicStoryDraft? duplicateSnapshot = duplicatePanel ? ComicStoryChat.CaptureRequestDraft(draft) : null;
        ComicStoryDraft? visualSnapshot = reuseVisualIn.HasValue && draft is { Panels: { } visualPanels } && draft.IsValid(visualPanels.Length)
            ? ComicStoryChat.CaptureRequestDraft(draft) : null;
        string VisualReuseRefusal() => T("The exact saved edit could not be confirmed. Use two current panels and a new visual direction that fits. No text or image changed.",
            "Non è stato possibile confermare la modifica salvata. Usa due vignette correnti e una nuova direzione visiva entro il limite. Nessun testo o immagine è cambiato.");
        bool OwnsVisualReuse()
        {
            if (!OwnsDuplicateVisit() || parent is null || parent.MessageId != parentId || !owner.Messages.Contains(parent)
                || !ReferenceEquals(parent.ComicStory, draft) || !ReferenceEquals(_comicDiscussion, discussionMode)
                || !ComicStoryChat.MatchesRequestDraft(parent.ComicStory, visualSnapshot)
                || !ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner)))
                return false;
            var (liveImage, liveDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            return liveImage?.Id == pinId && liveDigest == digest
                && parent.CharacterStoryLifecycleParentId == pinId && parent.CharacterReferenceDigest == digest;
        }

        ComicStoryDraft? endingSnapshot = replaceEnding && draft is { Panels: { } endingPanels } && draft.IsValid(endingPanels.Length)
            ? ComicStoryChat.CaptureRequestDraft(draft) : null;
        ChatMessage? stagedEndingRevision = null;
        bool OwnsEnding()
        {
            ChatMessage? latest = LatestComicDraft(owner);
            if (!OwnsDuplicateVisit() || parent is null || parent.MessageId != parentId || !owner.Messages.Contains(parent)
                || (!ReferenceEquals(parent, latest) && (stagedEndingRevision is null || !ReferenceEquals(stagedEndingRevision, latest)))
                || !ReferenceEquals(parent.ComicStory, draft)
                || !ReferenceEquals(_comicDiscussion, discussionMode)
                || !ComicStoryChat.MatchesRequestDraft(parent.ComicStory, endingSnapshot)
                || !ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner)))
                return false;
            var (liveImage, liveDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            return liveImage?.Id == pinId && liveDigest == digest
                && parent.CharacterStoryLifecycleParentId == pinId && parent.CharacterReferenceDigest == digest;
        }

        bool matchesSavedCharacter = false;
        ComicStoryDraft? updated = preparedStoryChanges is not null ? preparedStoryChanges.ApplyTo(draft)
            : command.RequireSavedCharacter
            ? ComicStoryChat.EditPanelWithSavedCharacter(pairSnapshot, command.Count, command.Text, pairedImagePrompt,
                pin is not null && LocalStoryboardRenderArchive.IsCanonicalId(pinId)
                && ChatCharacterReferencePolicy.IsDigest(digest), pinId, digest,
                parent?.CharacterStoryLifecycleParentId, parent?.CharacterReferenceDigest, out matchesSavedCharacter)
            : restorePanelField
            ? ComicPreviousDraft.RestorePanelField(restoreCurrent, restorePrevious, command.Count, command.EditPanelField)
            : replaceEnding ? ComicEndingReplacement.Prepare(endingSnapshot, command.Text)
            : command.ReplaceNarrative ? draft?.EditStoryText(ComicStoryTextField.Narrative, command.Text)
            : command.EditContinuity ? draft?.EditStoryText(ComicStoryTextField.Continuity, command.Text)
            : command.RenameTitle ? draft?.EditStoryText(ComicStoryTextField.Title, command.Text)
            : insertCopiedCaption is { } reuseAfter ? ComicCaptionInsertion.Prepare(duplicatePanel ? duplicateSnapshot : draft,
                command.Count, reuseAfter, command.AppendImagePrompt, duplicatePanel)
            : command.InsertBefore is { } beforeAnchor ? draft?.InsertPanelBefore(beforeAnchor, command.Text, command.AppendImagePrompt)
            : command.InsertAfter is { } anchor ? draft?.InsertPanelAfter(anchor, command.Text, command.AppendImagePrompt)
            : command.AppendPanel ? draft?.AppendPanel(command.Text, command.AppendImagePrompt)
            : command.RemovePanel ? draft?.RemovePanel(command.Count)
            : reuseVisualIn is { } visualTarget ? ComicVisualReuse.Prepare(visualSnapshot, command.Count, visualTarget, command.Text)
            : copyCaptionTo is { } copyTarget ? draft?.CopyPanelCaption(command.Count, copyTarget)
            : swapWith is { } other
            ? (command.SwapOnlyCaptions ? draft?.SwapPanelCaptions(command.Count, other)
                : command.SwapOnlyImagePrompts
                ? draft?.SwapPanelImagePrompts(command.Count, other)
                : draft?.SwapPanels(command.Count, other))
            : moveTo is { } position
            ? draft?.MovePanel(command.Count, position)
            : pairedImagePrompt is not null ? (fromChatPair ? pairSnapshot : draft)?.EditPanelText(command.Count, command.Text, pairedImagePrompt)
            : draft?.EditPanel(command.Count, command.EditPanelField, command.Text);
        if (command.RequireSavedCharacter && !matchesSavedCharacter)
        {
            Refuse(T("The current draft does not match this chat’s saved character. No text, reference or images changed.",
                "La bozza corrente non corrisponde al personaggio salvato in questa chat. Testo, riferimento e immagini non sono cambiati."));
            return false;
        }
        if (parent is null || !LocalStoryboardRenderArchive.IsCanonicalId(parentId)
            || (pin is not null && (image is null || !LocalStoryboardRenderArchive.IsCanonicalId(pinId)
                || !ChatCharacterReferencePolicy.IsDigest(digest)))
            || parent.CharacterStoryLifecycleParentId != pinId || parent.CharacterReferenceDigest != digest
            || updated is null)
        {
            if (expectedDraft is null) Refuse(restorePanelField
                ? T("The matching previous text for that panel could not be verified. No draft or image was changed.",
                    "Non è stato possibile verificare il testo precedente di quella vignetta. Nessuna bozza o immagine è cambiata.")
                : replaceEnding
                ? T("The current draft has no distinct final sentence to replace, or the new ending is not one different sentence. Nothing changed.",
                    "La bozza non ha una frase finale distinta oppure il nuovo finale non è una singola frase diversa. Nessuna modifica effettuata.")
                : command.ReplaceNarrative
                ? T("The story text could not be replaced in the current draft. Nothing changed.",
                    "Il testo del racconto non può essere sostituito nella bozza corrente. Nessuna modifica effettuata.")
                : command.EditContinuity
                ? T("Continuity could not be changed in the current draft. Nothing changed.",
                    "La continuità non può essere modificata nella bozza corrente. Nessuna modifica effettuata.")
                : command.RenameTitle
                ? T("The title could not be changed in the current draft. Nothing changed.",
                    "Il titolo non può essere modificato nella bozza corrente. Nessuna modifica effettuata.")
                : duplicatePanel
                ? T("Use two existing panel positions, leave room in the draft and provide a distinct visual change that fits the source description. Nothing was added.",
                    "Usa due posizioni esistenti, lascia spazio nella bozza e indica una modifica visiva distinta che rientri nel limite. Non è stato aggiunto nulla.")
                : insertCopiedCaption.HasValue
                ? T("Use two existing panel positions, leave room for a new panel, and provide a distinct image description. Nothing was added.",
                    "Usa due posizioni esistenti, lascia spazio per una nuova vignetta e indica una descrizione diversa. Non è stato aggiunto nulla.")
                : command.InsertBefore.HasValue
                ? T("Insert before an existing panel in the current draft with space and a distinct image description. Nothing was added.",
                    "Inserisci prima di una vignetta esistente nella bozza corrente, con spazio e una descrizione nuova. Non è stato aggiunto nulla.")
                : command.InsertAfter.HasValue
                ? T("Insert after an existing panel in the current draft with space and a distinct image description. Nothing was added.",
                    "Inserisci dopo una vignetta esistente nella bozza corrente, con spazio e una descrizione nuova. Non è stato aggiunto nulla.")
                : command.AppendPanel
                ? T("Adding a panel needs a current draft with space and a distinct image description. Nothing was added.",
                    "Per aggiungere una vignetta serve una bozza corrente con spazio e una descrizione nuova. Non è stato aggiunto nulla.")
                : command.RemovePanel
                ? T("Use a panel from the current draft with at least two panels and an unchanged reference. Nothing was removed.",
                    "Serve una vignetta della bozza corrente, con almeno due vignette e un riferimento invariato. Non è stato rimosso nulla.")
                : reuseVisualIn.HasValue ? VisualReuseRefusal()
                : copyCaptionTo.HasValue
                ? T("Both panels must be in the current draft with different captions and an unchanged reference. Nothing was copied.",
                    "Le due vignette devono essere nella bozza corrente, con didascalie diverse e un riferimento invariato. Non è stato copiato nulla.")
                : command.SwapOnlyCaptions
                ? T("Both panels must be in the current draft with different captions and an unchanged reference. Nothing was swapped.",
                    "Le due vignette devono essere nella bozza corrente, con didascalie diverse e un riferimento invariato. Nessuno scambio effettuato.")
                : swapWith.HasValue
                ? T("The current draft does not have both distinct panels, or its reference changed. Nothing was swapped.",
                    "La bozza corrente non contiene entrambe le vignette distinte o il suo riferimento è cambiato. Nessuno scambio effettuato.")
                : moveTo.HasValue ? T("The current comic draft does not have both requested positions, or its reference changed. Nothing was moved.",
                    "La bozza corrente non contiene entrambe le posizioni richieste o il suo riferimento è cambiato. Nessuna vignetta è stata spostata.")
                : T("This panel or text could not be used in the current comic draft. The draft and images were not changed.",
                    "Non è stato possibile usare questa vignetta o questo testo nella bozza corrente. Bozza e immagini non sono cambiate."));
            return false;
        }

        bool caption = command.EditPanelField == ComicPanelField.Caption;
        string label = caption ? T("caption", "didascalia") : T("image description", "descrizione dell’immagine");
        string notice = preparedStoryChanges is not null
            ? (preparedStoryChanges.Narrative is not null
                ? T("Saved the reviewed story changes in one revision. Images are unchanged. Existing panels may no longer fit the story.",
                    "Modifiche confermate salvate in un’unica revisione. Le immagini non cambiano. Le vignette esistenti potrebbero non corrispondere al nuovo racconto.")
                : T("Saved the reviewed story changes in one revision. The reference, panels and images are unchanged.",
                    "Modifiche confermate salvate in un’unica revisione. Riferimento, vignette e immagini non cambiano."))
            : restorePanelField
            ? (caption
                ? T($"Restored only the previous caption for panel {command.Count}. Other text, history and images were kept.",
                    $"Ripristinata solo la didascalia precedente della vignetta {command.Count}. Gli altri testi, la cronologia e le immagini sono rimasti invariati.")
                : T($"Restored only the previous image description for panel {command.Count}. Other text, history and images were kept.",
                    $"Ripristinata solo la descrizione precedente della vignetta {command.Count}. Gli altri testi, la cronologia e le immagini sono rimasti invariati."))
            : replaceEnding
            ? T("Replaced only the final sentence. The opening, panels, previous draft and images were kept.",
                "È cambiata solo la frase finale. L’inizio, le vignette, la bozza precedente e le immagini restano invariati.")
            : command.ReplaceNarrative
            ? T("Replaced only the story text. The previous draft and images were kept. The panels may no longer fit the story.",
                "È cambiato solo il testo del racconto. La bozza precedente e le immagini sono rimaste invariate. Le vignette potrebbero non corrispondere al racconto.")
            : command.EditContinuity
            ? T("Changed only the shared story notes. The reference, panels and existing images were not changed.",
                "Sono cambiate solo le note condivise della storia. Il riferimento, le vignette e le immagini esistenti sono rimasti invariati.")
            : command.RenameTitle
            ? T("Changed only the title. The previous draft and images were kept.",
                "È cambiato solo il titolo. La bozza precedente e le immagini sono rimaste invariate.")
            : duplicatePanel && insertCopiedCaption is { } duplicateAfter
            ? T($"Duplicated the text of panel {command.Count} after panel {duplicateAfter}, including your visual change. The original draft and its images are unchanged.",
                $"Testo della vignetta {command.Count} duplicato dopo la vignetta {duplicateAfter} con la tua modifica visiva. La bozza originale e le immagini non sono cambiate.")
            : insertCopiedCaption is { } copiedAfter
            ? T($"Reused the caption of panel {command.Count} in a new text panel after {copiedAfter}. The previous draft and images were kept. No image was copied or generated.",
                $"La didascalia della vignetta {command.Count} è stata riusata in una nuova vignetta testuale dopo la vignetta {copiedAfter}. La bozza precedente e le immagini sono rimaste invariate. Nessuna immagine è stata copiata o generata.")
            : command.InsertBefore is { } insertedBefore
            ? T($"Inserted a text panel before panel {insertedBefore}. The narrative and the previous draft were kept. No images were moved, reused, or generated.",
                $"È stata inserita una vignetta testuale prima della vignetta {insertedBefore}. Il racconto e la bozza precedente sono rimasti invariati. Nessuna immagine è stata spostata, riutilizzata o generata.")
            : command.InsertAfter is { } insertedAfter
            ? T($"Inserted a text panel after panel {insertedAfter}. The narrative and the previous draft were kept. No images were moved, reused, or generated.",
                $"È stata inserita una vignetta testuale dopo la vignetta {insertedAfter}. Il racconto e la bozza precedente sono rimasti invariati. Nessuna immagine è stata spostata, riutilizzata o generata.")
            : command.AppendPanel
            ? T("Added one panel to a new text draft. The previous draft and images were kept. No image was generated.",
                "È stata aggiunta una vignetta a una nuova bozza testuale. La bozza precedente e le immagini sono rimaste invariate. Nessuna immagine è stata generata.")
            : command.RemovePanel
            ? T($"Removed panel {command.Count} from a new text draft. The narrative still may mention that panel. The previous draft and images were kept.",
                $"Vignetta {command.Count} rimossa da una nuova bozza testuale. Il racconto potrebbe ancora citarla. La bozza precedente e le immagini sono rimaste invariate.")
            : reuseVisualIn is { } reusedIn
            ? T($"Updated only the image description for panel {reusedIn} using panel {command.Count} and your visual change. Captions and the previous draft were kept. Existing images are unchanged; a new image would require an explicit render.",
                $"È cambiata solo la descrizione dell’immagine della vignetta {reusedIn}, usando la vignetta {command.Count} e la tua modifica visiva. Didascalie e bozza precedente sono rimaste invariate. Le immagini esistenti non sono cambiate: per una nuova immagine serve una richiesta esplicita.")
            : copyCaptionTo is { } copiedTo
            ? T($"Copied only the caption from panel {command.Count} to panel {copiedTo}. The image descriptions and previous draft were kept. No image was reused or generated.",
                $"È stata copiata solo la didascalia dalla vignetta {command.Count} alla vignetta {copiedTo}. Le descrizioni e la bozza precedente sono rimaste invariate. Nessuna immagine è stata riutilizzata o generata.")
            : swapWith is { } captions && command.SwapOnlyCaptions
            ? T($"Swapped only the captions for panels {command.Count} and {captions}. Visual prompts and the previous draft were kept. No image was moved or generated.",
                $"Scambiate solo le didascalie delle vignette {command.Count} e {captions}. Le descrizioni delle immagini e la bozza precedente sono rimaste invariate. Nessuna immagine è stata spostata o generata.")
            : swapWith is { } descriptions && command.SwapOnlyImagePrompts
            ? T($"Swapped only the image descriptions for panels {command.Count} and {descriptions}. Captions and the previous draft were kept. No image was moved or generated.",
                $"Scambiate solo le descrizioni delle immagini delle vignette {command.Count} e {descriptions}. Le didascalie e la bozza precedente sono rimaste invariate. Nessuna immagine è stata spostata o generata.")
            : swapWith is { } swapped
            ? T($"Swapped text panels {command.Count} and {swapped} in a new draft. All other panel positions and images were kept.",
                $"Vignette testuali {command.Count} e {swapped} scambiate in una nuova bozza. Le altre posizioni e le immagini sono rimaste invariate.")
            : moveTo is { } destination
            ? T($"Moved panel {command.Count} to position {destination} in a new text draft. The narrative and previous draft were kept. No images were moved, reused, or generated.",
                $"Vignetta {command.Count} spostata alla posizione {destination} in una nuova bozza testuale. Il racconto e la bozza precedente sono rimasti invariati. Nessuna immagine è stata spostata, riutilizzata o generata.")
            : command.RequireSavedCharacter
            ? T($"Updated only panel {command.Count} text. The same saved character, previous draft and images were kept. No image was generated.",
                $"Aggiornato solo il testo della vignetta {command.Count}. Il personaggio salvato, la bozza precedente e le immagini restano invariati. Nessuna immagine è stata generata.")
            : pairedImagePrompt is not null
            ? T($"Updated the text of panel {command.Count} in a single draft. The previous draft and images were kept.",
                $"Il testo della vignetta {command.Count} è stato aggiornato in un’unica bozza. La bozza precedente e le immagini sono rimaste invariate.")
            : T($"Changed only panel {command.Count} {label}. The previous draft and any existing images were kept. No image was generated or changed.",
            $"Modificata solo la {label} della vignetta {command.Count}. La bozza precedente e le eventuali immagini sono rimaste invariate. Nessuna immagine è stata generata o modificata.");
        var request = new ChatMessage
        {
            Role = "user", Content = preparedStoryChanges is not null
                ? T("Save the reviewed story text changes.", "Salva le modifiche confermate al testo della storia.")
                : restorePanelField
                ? (caption
                    ? T($"Restore the previous caption for comic panel {command.Count}.",
                        $"Ripristina la didascalia precedente della vignetta {command.Count}.")
                    : T($"Restore the previous image description for comic panel {command.Count}.",
                        $"Ripristina la descrizione precedente della vignetta {command.Count}."))
                : replaceEnding
                ? T("Replace the comic ending: ", "Sostituisci il finale del fumetto: ") + command.Text
                : command.ReplaceNarrative
                ? T("Replace the comic story text: ", "Sostituisci il racconto del fumetto: ") + command.Text
                : command.EditContinuity
                ? T("Change comic continuity: ", "Cambia la continuità del fumetto: ") + command.Text
                : command.RenameTitle
                ? T("Rename the comic: ", "Rinomina il fumetto: ") + command.Text
                : duplicatePanel && insertCopiedCaption is { } afterDuplicate
                ? T($"Duplicate comic panel {command.Count} after panel {afterDuplicate} with this visual change: ",
                    $"Duplica la vignetta {command.Count} del fumetto dopo la vignetta {afterDuplicate} con questa modifica visiva: ") + command.AppendImagePrompt
                : insertCopiedCaption is { } afterCopy
                ? T($"Reuse the caption from comic panel {command.Count} in a new panel after {afterCopy}: ",
                    $"Riusa la didascalia della vignetta {command.Count} del fumetto in una nuova vignetta dopo la vignetta {afterCopy}: ") + command.AppendImagePrompt
                : command.InsertBefore is { } before
                ? T($"Insert a comic panel before {before}: ", $"Inserisci una vignetta del fumetto prima della vignetta {before}: ") + command.Text + " | " + command.AppendImagePrompt
                : command.InsertAfter is { } after
                ? T($"Insert a comic panel after {after}: ", $"Inserisci una vignetta del fumetto dopo la vignetta {after}: ") + command.Text + " | " + command.AppendImagePrompt
                : command.AppendPanel
                ? T("Add a comic panel: ", "Aggiungi una vignetta al fumetto: ") + command.Text + " | " + command.AppendImagePrompt
                : command.RemovePanel
                ? T($"Remove comic panel {command.Count}.", $"Rimuovi la vignetta {command.Count} dal fumetto.")
                : reuseVisualIn is { } visualDestination
                ? T($"Reuse the image description from comic panel {command.Count} in panel {visualDestination} with this visual change: ",
                    $"Riusa la descrizione dell’immagine della vignetta {command.Count} nella vignetta {visualDestination} con questa modifica visiva: ") + command.Text
                : copyCaptionTo is { } captionTarget
                ? T($"Copy the caption from comic panel {command.Count} to panel {captionTarget}.",
                    $"Copia la didascalia della vignetta {command.Count} del fumetto nella vignetta {captionTarget}.")
                : swapWith is { } captionSwapTarget && command.SwapOnlyCaptions
                ? T($"Swap captions for comic panels {command.Count} and {captionSwapTarget}.",
                    $"Scambia le didascalie delle vignette {command.Count} e {captionSwapTarget} del fumetto.")
                : swapWith is { } descriptionTarget && command.SwapOnlyImagePrompts
                ? T($"Swap image descriptions for comic panels {command.Count} and {descriptionTarget}.",
                    $"Scambia le descrizioni delle vignette {command.Count} e {descriptionTarget} del fumetto.")
                : swapWith is { } second
                ? T($"Swap comic panels {command.Count} and {second}.",
                    $"Scambia le vignette {command.Count} e {second} del fumetto.")
                : moveTo is { } newIndex
                ? T($"Move comic panel {command.Count} to position {newIndex}.",
                    $"Sposta la vignetta {command.Count} del fumetto alla posizione {newIndex}.")
                : command.RequireSavedCharacter
                ? T($"Using the same saved character, update the text of comic panel {command.Count}: ",
                    $"Con lo stesso personaggio salvato, aggiorna il testo della vignetta {command.Count} del fumetto: ")
                    + command.Text + " | " + pairedImagePrompt
                : fromChatPair
                ? T($"Update the text of comic panel {command.Count}: ", $"Aggiorna il testo della vignetta {command.Count} del fumetto: ")
                    + command.Text + " | " + pairedImagePrompt
                : pairedImagePrompt is not null
                ? T($"Update the text of comic panel {command.Count}.", $"Aggiorna il testo della vignetta {command.Count}.")
                : T($"Change comic panel {command.Count} {label}: ", $"Cambia la {label} della vignetta {command.Count}: ") + command.Text,
            MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDiscussion,
            CharacterReferenceOwnerId = owner.Id
        };
        var revision = new ChatMessage
        {
            Role = "assistant", Content = FormatComicDraft(updated, textOnlyNotice: notice),
            MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
            CharacterReferenceOwnerId = owner.Id, CharacterStoryPromptEditId = parentId,
            CharacterStoryLifecycleParentId = pinId, CharacterReferenceDigest = digest, ComicStory = updated,
            ComicStoryBatchFields = preparedStoryChanges?.FieldMask
        };

        lock (_persistGate)
        {
            var (currentImage, currentDigest) = ChatCharacterReferencePolicy.ChooseEditSource(owner, null, CharacterImageLimit);
            if (!ReferenceEquals(owner, Conversation) || owner.IsIncognito || IsBusy || _characterIntake || GamingManager.Current.IsActive
                || !PreparedReviewCurrent()
                || !DiscussionMatches() || !ReferenceEquals(parent, LatestComicDraft(owner))
                || (expectedDraft is not null && !expectedDraft.Matches(owner, parent, pin, currentImage?.Id, currentDigest))
                || parent.MessageId != parentId || !ReferenceEquals(parent.ComicStory, draft)
                || (fromChatPair && !ComicStoryChat.MatchesRequestDraft(parent.ComicStory, pairSnapshot))
                || (duplicatePanel && !ComicStoryChat.MatchesRequestDraft(parent.ComicStory, duplicateSnapshot))
                || (reuseVisualIn.HasValue && !OwnsVisualReuse())
                || (restorePanelField && (parent.CharacterStoryPromptEditId != precedingId
                    || !ComicStoryChat.MatchesRequestDraft(parent.ComicStory, restoreCurrent)
                    || !ComicStoryChat.MatchesRequestDraft(
                        ComicPreviousDraft.Resolve(owner, parent, requireUnchangedPinEvent: true), restorePrevious)))
                || ((moveTo.HasValue || swapWith.HasValue || copyCaptionTo.HasValue || command.RemovePanel || command.AppendPanel
                    || command.InsertBefore.HasValue || insertCopiedCaption.HasValue || command.RenameTitle || command.EditContinuity
                    || command.ReplaceNarrative || pairedImagePrompt is not null || preparedStoryChanges is not null)
                    && owner.Messages.Count(message => message.MessageId == parentId) != 1)
                || !ReferenceEquals(pin, ChatCharacterReferencePolicy.CurrentComicPin(owner))
                || currentImage?.Id != pinId || currentDigest != digest
                || parent.CharacterStoryLifecycleParentId != pinId || parent.CharacterReferenceDigest != digest) return false;

            HistoryStore.NamedStoryboardCheckpoint? insertionCheckpoint = null;
            if (insertCopiedCaption is { } insertionAfter)
            {
                insertionCheckpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true);
                if (insertionCheckpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, insertionCheckpoint)
                    || !ComicStoryChat.MatchesRequestDraft(updated, ComicCaptionInsertion.FromSaved(
                        insertionCheckpoint.Conversation, parentId!, command.Count, insertionAfter, command.AppendImagePrompt, duplicatePanel))
                    || ownerRevision != ConversationRevision || !ReferenceEquals(owner, Conversation) || owner.IsIncognito)
                    return false;
            }

            HistoryStore.NamedStoryboardCheckpoint? endingCheckpoint = null;
            if (replaceEnding)
            {
                endingCheckpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true);
                if (endingCheckpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, endingCheckpoint)
                    || !ComicStoryChat.MatchesRequestDraft(updated, ComicEndingReplacement.FromSaved(
                        endingCheckpoint.Conversation, parentId!, command.Text))
                    || !OwnsEnding())
                {
                    if (OwnsEnding()) Refuse(T("The saved ending could not be confirmed. Nothing changed.",
                        "Non è stato possibile confermare il finale salvato. Nessuna modifica effettuata."));
                    return false;
                }
            }

            HistoryStore.NamedStoryboardCheckpoint? visualCheckpoint = null;
            if (reuseVisualIn is { } visualAnchor)
            {
                visualCheckpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true);
                if (visualCheckpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, visualCheckpoint)
                    || !ComicStoryChat.MatchesRequestDraft(updated, ComicVisualReuse.FromSaved(
                        visualCheckpoint.Conversation, parentId!, command.Count, visualAnchor, command.Text))
                    || !OwnsVisualReuse())
                {
                    if (OwnsVisualReuse()) Refuse(VisualReuseRefusal());
                    return false;
                }
            }

            if (replaceEnding) stagedEndingRevision = revision;
            owner.Messages.Add(request);
            owner.Messages.Add(revision);
            bool saved = false;
            try
            {
                if (PreparedReviewCurrent() && (!duplicatePanel || OwnsDuplicateVisit()))
                    saved = replaceEnding
                        ? endingCheckpoint is not null && HistoryStore.SaveComicEndingReplacement(owner, endingCheckpoint, parentId!,
                            command.Text, request.MessageId!, revision.MessageId!, OwnsEnding)
                        : reuseVisualIn is { } committedVisual
                        ? visualCheckpoint is not null && HistoryStore.SaveComicVisualReuse(owner, visualCheckpoint, parentId!,
                            command.Count, committedVisual, command.Text, request.MessageId!, revision.MessageId!, OwnsVisualReuse)
                        : insertionCheckpoint is not null && insertCopiedCaption is { } committedAnchor
                        ? HistoryStore.SaveComicCaptionInsertion(owner, insertionCheckpoint, parentId!, command.Count,
                            committedAnchor, command.AppendImagePrompt, request.MessageId!, revision.MessageId!, duplicatePanel)
                        : HistoryStore.Save(owner, localCheckpoint: true);
            }
            finally
            {
                if (!saved)
                {
                    owner.Messages.Remove(revision);
                    owner.Messages.Remove(request);
                }
            }
            if (!saved)
            {
                if (reuseVisualIn.HasValue && OwnsVisualReuse()) Refuse(VisualReuseRefusal());
                if (replaceEnding && OwnsEnding()) Refuse(T("The saved ending could not be confirmed. Nothing changed.",
                    "Non è stato possibile confermare il finale salvato. Nessuna modifica effettuata."));
                return false;
            }
            if (discussionMode is not null && ReferenceEquals(_comicDiscussion, discussionMode))
                _comicDiscussion = discussionMode.RebindAfterSavedRevision(owner, revision, pin, pinId, digest);
        }

        if (ownsPreparedStoryReview is not null)
        {
            if (PreparedReviewCurrent())
            {
                PublishWholeSceneEditRow(new(owner, ownerId, ownerRevision, request, revision));
                PublishWholeSceneEditRow(new(owner, ownerId, ownerRevision, revision, request));
                try { if (discussionMode is not null && PreparedReviewCurrent()) RaiseState(); }
                catch (Exception) { } // An observer cannot undo the local checkpoint.
            }
            return true;
        }

        try
        {
            if ((duplicatePanel || reuseVisualIn.HasValue || replaceEnding) && !OwnsDuplicateVisit()) return true;
            MessageAdded?.Invoke(request);
            if (duplicatePanel || reuseVisualIn.HasValue || replaceEnding ? OwnsDuplicateVisit() : ReferenceEquals(owner, Conversation))
            {
                MessageAdded?.Invoke(revision);
                if (discussionMode is not null) RaiseState();
            }
        }
        catch (Exception) { }
        return true;
    }
}
