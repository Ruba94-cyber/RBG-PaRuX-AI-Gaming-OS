using System;
using System.Linq;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal sealed record WholeSceneEditRow(Conversation Owner, string OwnerId, long Revision,
        ChatMessage Message, ChatMessage? CommittedEdit);

    internal event Action<WholeSceneEditRow>? WholeSceneEditRowAdded;

    internal sealed record NumberedMotionEditRefusal(Conversation Owner, string OwnerId, long Revision, long Epoch, string Text);
    internal event Action<NumberedMotionEditRefusal>? NumberedMotionEditRefused;
    private long _numberedMotionFeedbackEpoch;

    internal bool OwnsNumberedMotionEditRefusal(NumberedMotionEditRefusal refusal)
    {
        lock (_persistGate)
        {
            return ReferenceEquals(Conversation, refusal.Owner) && ConversationRevision == refusal.Revision
                && refusal.Owner.Id == refusal.OwnerId && !refusal.Owner.IsIncognito
                && refusal.Epoch == _numberedMotionFeedbackEpoch && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;
        }
    }

    private void RefuseNumberedMotionWithoutStoryboard(Conversation owner, long revision)
    {
        NumberedMotionEditRefusal refusal;
        lock (_persistGate)
        {
            if (!ReferenceEquals(owner, Conversation) || revision != ConversationRevision || owner.IsIncognito
                || IsBusy || _characterIntake || GamingManager.Current.IsActive || ReadStoryboard(owner) is not null) return;
            refusal = new(owner, owner.Id, revision, ++_numberedMotionFeedbackEpoch,
                T("Open a saved storyboard before changing a scene’s motion. Nothing was changed.",
                    "Apri uno storyboard salvato prima di modificare il movimento di una scena. Nessuna modifica effettuata."));
        }
        PublishNumberedMotionEditRefusal(refusal);
    }

    private void PublishNumberedMotionEditRefusal(NumberedMotionEditRefusal refusal)
    {
        if (!OwnsNumberedMotionEditRefusal(refusal)) return;
        // A refused numbered edit must not become a timeline row on a later
        // unrelated save. Report it only to the same current visual visit.
        try { NumberedMotionEditRefused?.Invoke(refusal); }
        catch (Exception) { }
    }

    internal bool OwnsWholeSceneEditRow(WholeSceneEditRow row)
    {
        lock (_persistGate)
        {
            return ReferenceEquals(Conversation, row.Owner) && ConversationRevision == row.Revision
                && row.Owner.Id == row.OwnerId && !row.Owner.IsIncognito
                && row.Owner.Messages.Exists(message => ReferenceEquals(message, row.Message))
                && (row.CommittedEdit is null
                    || row.Owner.Messages.Exists(message => ReferenceEquals(message, row.CommittedEdit)));
        }
    }

    private void PublishWholeSceneEditRow(WholeSceneEditRow row)
    {
        if (!OwnsWholeSceneEditRow(row) || GamingManager.Current.IsActive) return;
        try { WholeSceneEditRowAdded?.Invoke(row); }
        catch (Exception) { } // An observer cannot undo the local checkpoint.
    }

    private void CommitStoryboardReopen(Conversation owner, long revision)
    {
        string ownerId = owner.Id;
        ChatMessage? marker = null;
        ChatMessage notice;
        bool notifySharedSave = false;
        bool Current() => ReferenceEquals(owner, Conversation) && revision == ConversationRevision
            && owner.Id == ownerId && !owner.IsIncognito && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake
            && !HasActiveStoryJobs(owner);
        ChatMessage Notice(string content, bool error) => new()
        {
            Role = "assistant", Content = content, IsError = error, CharacterReferenceAction = StorySummary,
            CharacterReferenceOwnerId = ownerId
        };

        lock (_persistGate)
        {
            if (!Current()) return;
            var closed = PrepareStoryboardReopen(owner);
            if (closed is null)
                notice = Notice(T("There is no closed storyboard to reopen for the current character in this chat.",
                    "Non c’è uno storyboard chiuso da riaprire per il personaggio corrente in questa chat."), true);
            else
            {
                ChatMessage? pin = CurrentComicPin(owner);
                var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId);
                var saved = checkpoint?.Conversation;
                if (!Current()) return;
                if (pin is null || !ReferenceEquals(CurrentComicPin(owner), pin) || PrepareStoryboardReopen(owner) != closed
                    || checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                    || saved is null || saved.IsIncognito || saved.Id != ownerId || PrepareStoryboardReopen(saved) != closed
                    || CurrentComicPin(saved) is not { } savedPin || pin.MessageId != savedPin.MessageId
                    || pin.CharacterReferenceIndex != savedPin.CharacterReferenceIndex)
                    notice = Notice(T("The closed storyboard does not match this chat’s saved history. Nothing was changed.",
                        "Lo storyboard chiuso non coincide con la cronologia salvata di questa chat. Nessuna modifica effettuata."), true);
                else
                {
                    marker = new ChatMessage
                    {
                        Role = "user", Content = "reopen", MessageId = Guid.NewGuid().ToString("N"),
                        CharacterReferenceAction = StoryReopen, CharacterReferenceOwnerId = ownerId,
                        CharacterReferenceDigest = closed.PinDigest, CharacterStoryScopeId = closed.ScopeId,
                        CharacterStoryLifecycleParentId = closed.CloseId
                    };
                    notice = Notice(T("Storyboard reopened. Its scenes and existing media were kept. Nothing was generated.",
                        "Storyboard riaperto. Le scene e i media esistenti sono rimasti invariati. Non è stato generato nulla."), false);
                    owner.Messages.Add(marker);
                    owner.Messages.Add(notice);
                    bool committed = false;
                    try
                    {
                        if (Current() && ReferenceEquals(CurrentComicPin(owner), pin)
                            && ReadStoryboard(owner) is { } reopened && reopened.ScopeId == closed.ScopeId
                            && reopened.ReopenedById == marker.MessageId)
                        {
                            bool localCheckpoint = owner.Messages.Any(message => message.IsStreaming && message.TextGenerationId != null);
                            committed = HistoryStore.SaveStoryboardReopen(owner, localCheckpoint, checkpoint, closed, marker.MessageId!);
                            notifySharedSave = committed && !localCheckpoint;
                        }
                    }
                    finally
                    {
                        if (!committed)
                        {
                            owner.Messages.Remove(notice);
                            owner.Messages.Remove(marker);
                            marker = null;
                        }
                    }
                    if (!committed)
                        notice = Notice(T("The storyboard could not be reopened in saved history. Nothing was changed.",
                            "Impossibile riaprire lo storyboard nella cronologia salvata. Nessuna modifica effettuata."), true);
                }
            }
            if (marker is null) owner.Messages.Add(notice);
        }
        if (!Current()) return;
        if (marker is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, marker, null));
        PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, marker));
        if (notifySharedSave && Current()) ConversationPersisted?.Invoke();
    }

    private void CommitStoryboardSceneDuplicate(Conversation owner, long revision, Storyboard board, int number, int before)
    {
        ChatMessage? copy = null;
        WholeSceneEditRow noticeRow;
        string ownerId = owner.Id;
        bool Current() => ReferenceEquals(owner, Conversation) && revision == ConversationRevision
            && owner.Id == ownerId && !owner.IsIncognito && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;

        lock (_persistGate)
        {
            if (!Current()) return;
            ChatMessage? pinEvent = CurrentComicPin(owner);
            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            StoryRenderResumeTicket? resume = HistoryStore.ReadStoryRenderResume(owner);
            var (admission, fields) = PrepareSceneDuplicate(owner, board, number, pin, digest, resume);
            Scene? anchor = null;
            if (before != 0 && admission == SceneDuplicateAdmission.Allowed && fields is not null)
                (admission, anchor) = PrepareSceneInsertion(owner, board, before, fields, pin, digest, resume);
            if (!Current()) return;
            ChatMessage Notice(string content, bool error) => new()
            {
                Role = "assistant", Content = content, IsError = error, CharacterReferenceAction = StorySummary,
                CharacterReferenceOwnerId = ownerId
            };

            ChatMessage notice;
            if (admission == SceneDuplicateAdmission.Allowed && fields is not null && pinEvent is not null
                && (before == 0 || anchor is not null)
                && ReferenceEquals(CurrentComicPin(owner), pinEvent) && pin is not null && IsDigest(digest)
                && string.Equals(pinEvent.CharacterReferenceDigest, digest, StringComparison.OrdinalIgnoreCase)
                && LocalStoryboardRenderArchive.IsCanonicalId(board.Scenes[number - 1].Id)
                && LocalStoryboardRenderArchive.IsCanonicalId(board.Scenes[number - 1].RevisionId))
            {
                string copyId = Guid.NewGuid().ToString("N");
                Scene source = board.Scenes[number - 1];
                Scene expected = new(copyId, copyId, source.Title, source.Still, source.Motion);
                int copyIndex = anchor is null ? board.Scenes.Count : before - 1;
                copy = new ChatMessage
                {
                    Role = "user", MessageId = copyId, Content = fields,
                    CharacterReferenceAction = anchor is null ? StoryScene : StoryInsert,
                    CharacterReferenceOwnerId = ownerId, CharacterStoryScopeId = board.ScopeId,
                    CharacterStorySceneId = anchor?.Id,
                    CharacterReferenceDigest = anchor is null ? null : digest,
                    CharacterStoryLifecycleParentId = anchor is null ? null : board.ReopenedById ?? board.ScopeId,
                    CharacterStoryInsertion = anchor is null ? null : new StorySceneInsertionReceipt(before, anchor.RevisionId)
                };
                notice = Notice(T($"Scene copied to position {copyIndex + 1}. Only the title and prompts were copied.",
                    $"Scena copiata in posizione {copyIndex + 1}. Sono stati copiati solo il titolo e le descrizioni."), false);
                owner.Messages.Add(copy);
                owner.Messages.Add(notice);
                bool saved = false;
                try
                {
                    var projected = ReadStoryboard(owner);
                    if (Current() && ReferenceEquals(CurrentComicPin(owner), pinEvent)
                        && projected is not null && projected.ScopeId == board.ScopeId && projected.Title == board.Title
                        && projected.ReopenedById == board.ReopenedById
                        && projected.Scenes.SequenceEqual(board.Scenes.Take(copyIndex).Append(expected).Concat(board.Scenes.Skip(copyIndex))))
                        saved = HistoryStore.Save(owner, localCheckpoint: true);
                }
                finally
                {
                    if (!saved)
                    {
                        owner.Messages.Remove(notice);
                        owner.Messages.Remove(copy);
                        copy = null;
                    }
                }
                if (!saved)
                {
                    notice = Notice(T("The scene copy could not be saved. Nothing was changed.",
                        "Impossibile salvare la copia della scena. Nessuna modifica effettuata."), true);
                    owner.Messages.Add(notice);
                }
            }
            else
            {
                notice = Notice(admission switch
                {
                    SceneDuplicateAdmission.Busy => T("Wait for the current storyboard job to finish before duplicating a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di duplicare una scena."),
                    SceneDuplicateAdmission.HasResume => StoryResumePendingNotice(),
                    SceneDuplicateAdmission.MissingScene => T("That scene number does not exist in this storyboard.",
                        "Quel numero di scena non esiste in questo storyboard."),
                    SceneDuplicateAdmission.FullBoard => T("The storyboard is full. Remove a scene before duplicating one.",
                        "Lo storyboard è pieno. Rimuovi una scena prima di duplicarne una."),
                    _ => T("The active storyboard or character reference could not be confirmed. Nothing was changed.",
                        "Impossibile confermare lo storyboard o il riferimento del personaggio. Nessuna modifica effettuata.")
                }, true);
                owner.Messages.Add(notice);
            }
            noticeRow = new(owner, ownerId, revision, notice, copy);
        }
        // Use the existing exact visit and membership guarded visual channel, not MessageAdded.
        if (copy is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, copy, null));
        PublishWholeSceneEditRow(noticeRow);
    }

    private void CommitWholeStoryboardSceneEdit(Conversation owner, long revision, Storyboard board, StoryCommand command)
    {
        ChatMessage? edit = null, notice = null;
        string? text = null;
        NumberedMotionEditRefusal? refusal = null;
        bool error = true;
        bool namedStillEdit = command.Operation == NamedSceneStillEdit;
        bool namedTitleEdit = command.Operation == NamedSceneTitleEdit;
        bool namedMotionEdit = command.Operation == NamedSceneMotionEdit;
        bool numberedMotionEdit = command.Operation == "edit-motion";
        bool namedEdit = command.Operation == NamedSceneEdit || namedStillEdit || namedTitleEdit || namedMotionEdit;
        bool titleOnly = command.Operation == "rename-scene" || namedTitleEdit, notifySharedSave = false;
        string? ownerId = null;
        lock (_persistGate)
        {
            if (!ReferenceEquals(owner, Conversation) || revision != ConversationRevision || owner.IsIncognito
                || IsBusy || _characterIntake || GamingManager.Current.IsActive) return;
            ownerId = owner.Id;
            long feedbackEpoch = numberedMotionEdit ? ++_numberedMotionFeedbackEpoch : 0;
            HistoryStore.NamedStoryboardCheckpoint? checkpoint = null;
            if (namedEdit)
            {
                int[] matches = command.TargetTitle is { } title ? NamedSceneOrdinals(board, title) : [];
                if (matches.Length != 1)
                    text = matches.Length == 0
                        ? T("No scene has that full title. Nothing was changed.", "Nessuna scena ha quel titolo completo. Nessuna modifica effettuata.")
                        : T($"More than one scene matches that title ({string.Join(", ", matches)}). Use its scene number.",
                            $"Più scene corrispondono a quel titolo ({string.Join(", ", matches)}). Usa il numero della scena.");
                else if ((checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id)) is null
                    || !MatchesNamedSceneEditCheckpoint(owner, checkpoint.Conversation, board)
                    || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                    text = T("The open chat or selected scene does not match the saved storyboard. Reopen the chat before editing.",
                        "La chat aperta o la scena selezionata non coincide con lo storyboard salvato. Riapri la chat prima di modificarla.");
                else if (namedStillEdit)
                {
                    if (BindNamedStoryboardStillEdit(board, command, matches[0]) is { } bound)
                        command = bound;
                    else
                        text = T("The exact scene still prompt could not be changed. Nothing was changed.",
                            "Impossibile modificare la descrizione dell’immagine di quella scena. Nessuna modifica effettuata.");
                }
                else if (namedMotionEdit)
                {
                    if (BindNamedStoryboardMotionEdit(board, command, matches[0]) is { } bound)
                        command = bound;
                    else
                        text = T("The exact scene motion prompt could not be changed. Nothing was changed.",
                            "Impossibile modificare la descrizione del movimento di quella scena. Nessuna modifica effettuata.");
                }
                else if (namedTitleEdit)
                {
                    if (BindNamedStoryboardTitleEdit(board, command, matches[0]) is { } bound)
                        command = bound;
                    else
                        text = T("The exact scene could not be renamed. Nothing was changed.",
                            "Impossibile rinominare quella scena. Nessuna modifica effettuata.");
                }
                else
                    command = command with { Operation = "edit", Number = matches[0] };
                if (!Current() || IsBusy || _characterIntake) return;
            }
            if (text is null)
            {
                var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
                StoryRenderResumeTicket? resume = HistoryStore.ReadStoryRenderResume(owner);
                string fields = command.Text;
                SceneDuplicateAdmission admission;
                Scene? proposed;
                if (titleOnly)
                {
                    (admission, string? titleFields) = PrepareSceneTitleChange(owner, board, command.Number, command.Text, pin, digest, resume);
                    fields = titleFields ?? string.Empty;
                    proposed = titleFields is null ? null : board.Scenes[command.Number - 1] with { Title = command.Text };
                }
                else if (numberedMotionEdit)
                {
                    (admission, string? motionFields) = PrepareScenePromptChange(owner, board, command, pin, digest, resume);
                    fields = motionFields ?? string.Empty;
                    // A no-op keeps this exact scene; a motion edit may only copy
                    // its literal title and still prompt into the existing checked commit.
                    proposed = admission != SceneDuplicateAdmission.Allowed ? null : motionFields is null
                        ? board.Scenes[command.Number - 1]
                        : board.Scenes[command.Number - 1] with { Motion = command.Text.Trim() };
                }
                else
                    (admission, proposed) = PrepareWholeSceneEdit(owner, board, command, pin, digest, resume);
                if (admission == SceneDuplicateAdmission.HasResume)
                    text = StoryResumePendingNotice();
                else if (admission == SceneDuplicateAdmission.Busy && titleOnly)
                    text = T("Wait for the current storyboard job to finish before renaming a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di rinominare una scena.");
                else if (admission == SceneDuplicateAdmission.Busy && numberedMotionEdit)
                    text = T("Wait for the current storyboard job to finish before changing the prompt.",
                        "Attendi la fine del lavoro sullo storyboard prima di cambiare la descrizione.");
                else if (admission == SceneDuplicateAdmission.MissingScene)
                    text = T("That scene number does not exist in this storyboard.",
                        "Quel numero di scena non esiste in questo storyboard.");
                else if (admission != SceneDuplicateAdmission.Allowed || proposed is null)
                    text = T("The idle storyboard and scene could not be confirmed. Nothing was changed.",
                        "Impossibile confermare lo storyboard inattivo e la scena. Nessuna modifica effettuata.");
                else
                {
                    if (!Current() || IsBusy || _characterIntake) return;
                    Scene current = board.Scenes[command.Number - 1];
                    bool promptsChanged = current.Still != proposed.Still || current.Motion != proposed.Motion;
                    bool motionOnly = current.Still == proposed.Still && current.Motion != proposed.Motion;
                    if (motionOnly && checkpoint is null)
                        checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
                    if (!promptsChanged && current.Title == proposed.Title)
                    {
                        text = titleOnly
                            ? T("This scene already has that title.", "Questa scena ha già questo titolo.")
                            : numberedMotionEdit ? T("This scene already uses that prompt.", "Questa scena usa già quella descrizione.")
                            : T("The title and both prompts already match. Nothing was changed.",
                            "Il titolo e le due descrizioni coincidono già. Nessuna modifica effettuata.");
                        error = false;
                    }
                    else if (motionOnly && (checkpoint is not { } exactHistory
                        || !MatchesNamedSceneEditCheckpoint(owner, exactHistory.Conversation, board)
                        || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, exactHistory)))
                    {
                        text = T("The scene or its saved chat changed. Reopen the chat before changing the motion.",
                            "La scena o la chat salvata è cambiata. Riapri la chat prima di modificare il movimento.");
                    }
                    else
                    {
                        WholeSceneStillReuse? reuse = motionOnly ? ReviewWholeSceneStillReuse(owner, checkpoint!.Conversation,
                            board, command.Number, proposed, CharacterImageLimit, IsManagedCharacterImage) : null;
                        edit = new ChatMessage
                        {
                            Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = fields,
                            CharacterReferenceAction = StoryEdit, CharacterReferenceOwnerId = owner.Id,
                            CharacterStorySceneId = current.Id, CharacterStoryScopeId = board.ScopeId,
                            CharacterReferenceDigest = reuse?.PinDigest, CharacterStoryStillParentRevisionId = reuse?.ParentRevision,
                            CharacterStoryStillReuseReceipt = reuse?.Anchor
                        };
                        Scene expected = promptsChanged ? proposed with
                            { RevisionId = edit.MessageId!, StillLineage = reuse?.Lineage, StillAnchor = reuse?.Anchor }
                            : current with { Title = proposed.Title };
                        string success = reuse is not null
                            ? T("Motion updated. The same saved still can be animated once its file is verified. Earlier clips and narration remain in this chat but are not part of this revision.",
                                "Movimento aggiornato. Puoi animare la stessa immagine salvata dopo la verifica del file. Le clip e la narrazione precedenti restano nella chat, ma non fanno parte di questa revisione.")
                            : namedStillEdit
                            ? T("Image description updated. The title and movement were kept. The new revision needs its own media; none was generated.",
                                "Descrizione dell’immagine aggiornata. Titolo e movimento invariati. La nuova revisione richiede propri media: non è stato generato nulla.")
                            : namedMotionEdit || numberedMotionEdit
                            ? T("Movement description updated. The title and image description were kept. The new revision needs its own media; none was generated.",
                                "Descrizione del movimento aggiornata. Titolo e descrizione dell’immagine invariati. La nuova revisione richiede propri media: non è stato generato nulla.")
                            : promptsChanged
                            ? T("Scene updated. The new revision needs its own media. Nothing was generated.",
                                "Scena aggiornata. La nuova revisione richiede propri media. Non è stato generato nulla.")
                            : T("Scene title updated. Its prompts and existing media links were kept.",
                                "Titolo della scena aggiornato. Descrizioni e collegamenti ai media invariati.");
                        owner.Messages.Add(edit);
                        bool saved = false;
                        try
                        {
                            var projected = ReadStoryboard(owner);
                            if (Current() && !IsBusy && !_characterIntake
                                && projected is not null && projected.ScopeId == board.ScopeId && projected.Title == board.Title
                                && projected.ReopenedById == board.ReopenedById
                                && projected.Scenes.SequenceEqual(board.Scenes.Select((scene, i) =>
                                    i == command.Number - 1 ? expected : scene)))
                            {
                                notice = MakeNotice(success, false);
                                owner.Messages.Add(notice);
                                // Numbered title-only edits retain their ordinary sync eligibility.
                                // Named changes use the existing exact local checkpoint comparison.
                                bool localCheckpoint = namedEdit || !titleOnly
                                    || owner.Messages.Any(message => message.IsStreaming && message.TextGenerationId != null);
                                saved = motionOnly
                                    ? HistoryStore.SaveWholeStoryboardMotionEdit(owner, checkpoint!, board, command.Number,
                                        expected, fields, reuse, CharacterImageLimit, IsManagedCharacterImage,
                                        () => Current() && !IsBusy && !_characterIntake)
                                    : namedEdit ? HistoryStore.SaveNamedStoryboardSceneEdit(owner, board, checkpoint!)
                                    : HistoryStore.Save(owner, localCheckpoint);
                                notifySharedSave = saved && !localCheckpoint;
                            }
                        }
                        finally
                        {
                            if (!saved)
                            {
                                if (notice is not null) owner.Messages.Remove(notice);
                                owner.Messages.Remove(edit);
                                edit = notice = null;
                            }
                        }
                        if (!saved)
                            text = T("The scene change could not be saved. Nothing was changed.",
                                "Impossibile salvare la modifica della scena. Nessuna modifica effettuata.");
                    }
                }
            }
            if (notice is null && text is not null)
            {
                if (numberedMotionEdit && error)
                    refusal = new(owner, ownerId, revision, feedbackEpoch, text);
                else
                {
                    // Existing non-numbered feedback and true no-ops retain their local notice.
                    notice = MakeNotice(text, error);
                    owner.Messages.Add(notice);
                }
            }
        }
        ChatMessage MakeNotice(string content, bool isError) => new()
        {
            Role = "assistant", Content = content, IsError = isError, CharacterReferenceAction = StorySummary,
            CharacterReferenceOwnerId = owner.Id
        };
        bool Current() => ReferenceEquals(owner, Conversation) && revision == ConversationRevision
            && owner.Id == ownerId && !owner.IsIncognito && !GamingManager.Current.IsActive;
        if (ownerId is null || !Current()) return;
        if (refusal is not null) PublishNumberedMotionEditRefusal(refusal);
        if (edit is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, edit, null));
        if (notice is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, edit));
        if (notifySharedSave && Current()) ConversationPersisted?.Invoke();
    }
}
