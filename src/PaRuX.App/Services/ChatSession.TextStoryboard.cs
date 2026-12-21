using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private bool TryHandleTextStoryboard(string prompt, StoryCommand command, IReadOnlyList<ChatAttachment>? input)
    {
        Conversation owner = Conversation;
        long visit = ConversationRevision;
        var (plan, _) = ReadTextStoryboard(owner);
        if (!IsTextStoryboardPrompt(prompt) && TextStoryboardCharacterHandoff.IsHandoffBoard(owner))
        {
            // Only a new, exact, locally saved conversion changes precedence.
            // If its receipt or saved state is stale, never pick another board.
            var exact = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (ReferenceEquals(owner, Conversation) && ConversationRevision == visit && exact is not null
                && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, exact)
                && TextStoryboardCharacterHandoff.MatchesActiveConversion(owner, exact.Conversation, CharacterImageLimit))
                return false;
            if (ReferenceEquals(owner, Conversation) && ConversationRevision == visit)
                RecordStoryNotice(T("The saved character storyboard handoff could not be confirmed. No command was applied.",
                    "Non è stato possibile confermare il passaggio allo storyboard del personaggio. Nessun comando applicato."),
                    error: true, persist: false);
            return true;
        }
        if (plan is null && !IsTextStoryboardPrompt(prompt)) return false;
        // Consume this operation even when unavailable. It is never a model or media instruction.
        if (owner.IsIncognito || IsBusy || _characterIntake || GamingManager.Current.IsActive) return true;

        if (input is { Count: > 0 } || _comicDiscussion is not null)
        {
            RecordStoryNotice(T("Use the text-only storyboard without attachments and outside comic discussion.",
                "Usa lo storyboard testuale senza allegati e fuori dalla discussione del fumetto."), error: true, persist: false);
            return true;
        }

        if (command.Operation == TextStoryboardPermutation)
        {
            CommitWholeTextStoryboardOrder(owner, visit, plan, command);
            return true;
        }

        if (command.Operation is FindTextStoryboardScenes or FindStoryboardScenes)
        {
            if (plan is null || command.Text.Length == 0)
                RecordStoryNotice(T("Open a saved text-only storyboard and put part of a scene title in quotes.",
                    "Apri uno storyboard testuale salvato e racchiudi tra virgolette parte del titolo di una scena."),
                    error: true, persist: false);
            else
                SearchSavedTextStoryboardTitles(owner, visit, plan, command.Text);
            return true;
        }

        if (command.Operation == ReviewTextStoryboardReorder)
        {
            if (plan is null)
                RecordStoryNotice(T("Open a saved text-only storyboard to review its last reorder.",
                    "Apri uno storyboard testuale salvato per rivedere l’ultimo riordino."), error: true, persist: false);
            else
                ReviewSavedTextStoryboardReorder(owner, visit, plan);
            return true;
        }

        if (plan is not null && command.Operation == ShowStoryboardProgress)
        {
            ShowSavedTextStoryboardProgress(owner, visit, plan);
            return true;
        }

        if (plan is not null && command.Operation == ComparePromptEdit)
        {
            CompareSavedTextStoryboardPromptEdit(owner, visit, plan);
            return true;
        }

        if (plan is not null && command.Operation is (CompareStoryboardScenes or CompareNamedStoryboardScenes))
        {
            CompareSavedTextStoryboardScenes(owner, visit, plan, command);
            return true;
        }

        if (plan is not null && IsNamedStoryboardSceneInspection(command.Operation))
        {
            InspectSavedTextStoryboardScene(owner, visit, plan, command.Text);
            return true;
        }

        if (plan is not null && command.Operation is ("show" or "show-scenes" or "show-scene" or "checklist"))
        {
            ShowSavedTextStoryboardOutline(owner, visit, plan, command);
            return true;
        }

        if (plan is not null && TextStoryboardPlanning.IsFieldEdit(command.Operation) && command.TargetTitle is { } title
            && NamedSceneOrdinals(plan, title) is { Length: > 1 })
        {
            RecordStoryNotice(T("More than one scene has that title. Specify its scene number; nothing was changed.",
                "Più scene hanno quel titolo. Specifica il numero della scena; nessuna modifica effettuata."),
                error: true, persist: false);
            return true;
        }

        if (!TextStoryboardPlanning.IsFieldEdit(command.Operation)
            && command.Operation is not (TextStoryStartCommand or TextStoryRenameCommand or TextStoryReopenCommand or TextStoryUndoPromptCommand or "undo-prompt-edit" or "plan-close" or "close" or "scene" or "insert" or "duplicate" or "edit" or "move" or "swap" or "undo-move" or "remove" or "restore" or SwapNamedStoryboardScenes or MoveStoryboardSceneBefore or MoveStoryboardSceneAfter or MoveNamedStoryboardSceneRelative))
        {
            RecordStoryNotice(T("This storyboard is text only. Add, insert, duplicate, edit, move, remove, restore or show scenes, or close the storyboard. It does not run any media jobs.",
                "Questo storyboard è testuale. Puoi aggiungere, inserire, duplicare, modificare, spostare, rimuovere, ripristinare o mostrare le scene, oppure chiudere lo storyboard. Non avvia lavori multimediali."),
                error: true, persist: false);
            return true;
        }

        void Refused() => RecordStoryNotice(T("The text-only storyboard could not be changed. Check the scene number, available space and active or closed storyboard, then try again.",
            "Non è stato possibile modificare lo storyboard testuale. Controlla il numero della scena, lo spazio disponibile e lo storyboard attivo o chiuso, poi riprova."),
            error: true, persist: false);
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;
        ChatMessage marker, notice;
        lock (_persistGate)
        {
            if (!Current()) return true;
            if (TextStoryboardPlanning.Prepare(owner, command, Guid.NewGuid().ToString("N")) is not { } review)
            {
                Refused();
                return true;
            }
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return true;
            bool requiresExactCheckpoint = command.Operation is TextStoryRenameCommand or TextStoryUndoPromptCommand or "undo-prompt-edit"
                or "insert" or MoveStoryboardSceneBefore or MoveStoryboardSceneAfter or MoveNamedStoryboardSceneRelative;
            if (requiresExactCheckpoint && (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)))
            {
                Refused();
                return true;
            }
            marker = review.Marker;
            notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = StorySummary,
                Content = command.Operation switch
                {
                    TextStoryStartCommand => T("Text-only storyboard saved. Add storyboard scene: <title> | <image description> | <movement>. No pinned reference is needed.",
                        "Storyboard testuale salvato. Scrivi Aggiungi una scena allo storyboard: <titolo> | <descrizione immagine> | <movimento>. Non serve fissare un riferimento."),
                    TextStoryRenameCommand => T("Storyboard title updated. Its scenes, order and media are unchanged.",
                        "Titolo dello storyboard aggiornato. Scene, ordine e media restano invariati."),
                    "plan-close" or "close" => T("Text-only storyboard closed. Say Reopen the text-only storyboard to continue the saved plan later.",
                        "Storyboard testuale chiuso. Scrivi Riapri lo storyboard testuale per continuare la bozza salvata."),
                    "insert" => T("Scene inserted before the selected scene. Existing scene text is unchanged; no media was generated.",
                        "Scena inserita prima di quella indicata. Il testo delle scene esistenti resta invariato; nessun media generato."),
                    "duplicate" => T("Scene text duplicated. No media or character reference was copied.",
                        "Testo della scena duplicato. Nessun media o riferimento al personaggio è stato copiato."),
                    MoveStoryboardSceneBefore or MoveStoryboardSceneAfter or MoveNamedStoryboardSceneRelative =>
                        T("Scene moved relative to the selected anchor. Say Undo the last storyboard move before another scene edit to restore the previous order.",
                            "Scena spostata rispetto a quella indicata. Scrivi Annulla l’ultimo spostamento dello storyboard prima di modificare un’altra scena per ripristinare l’ordine."),
                    "swap" or SwapNamedStoryboardScenes => T("Scene positions swapped. Say Undo the last storyboard move before your next scene edit to reverse it.",
                        "Posizioni delle scene scambiate. Scrivi Annulla l’ultimo spostamento dello storyboard prima di modificare un’altra scena."),
                    TextStoryUndoPromptCommand or "undo-prompt-edit" => T(
                        "The previous scene text was restored as a new text-only revision. No media was opened or generated.",
                        "Il testo precedente della scena è stato ripristinato come nuova revisione testuale. Nessun media è stato aperto o generato."),
                    "undo-move" => T("The previous scene order was restored. The scene text is unchanged.",
                        "Ordine precedente delle scene ripristinato. Il testo delle scene resta invariato."),
                    "remove" => T("Scene removed from the text-only storyboard. Say Restore the last removed storyboard scene to put it back.",
                        "Scena rimossa dallo storyboard testuale. Scrivi Ripristina l’ultima scena rimossa dallo storyboard per rimetterla al suo posto."),
                    "restore" => T("The last removed scene was restored to its original position. No media was changed.",
                        "L’ultima scena rimossa è stata ripristinata nella posizione originale. Nessun file multimediale è stato modificato."),
                    "rename-scene" or NamedSceneTitleEdit => T("Scene title updated. Its image description and movement are unchanged.",
                        "Titolo della scena aggiornato. Descrizione dell’immagine e movimento restano invariati."),
                    "edit-still" or NamedSceneStillEdit => T("Image description updated. The scene title and movement are unchanged.",
                        "Descrizione dell’immagine aggiornata. Titolo e movimento della scena restano invariati."),
                    "edit-motion" or NamedSceneMotionEdit => T("Movement updated. The scene title and image description are unchanged.",
                        "Movimento aggiornato. Titolo e descrizione dell’immagine restano invariati."),
                    _ => T("Text-only storyboard updated. No media was generated or changed.",
                        "Storyboard testuale aggiornato. Nessun media è stato generato o modificato.")
                }
            };
            owner.Messages.Add(marker);
            owner.Messages.Add(notice);
            bool saved = false;
            try { saved = Current() && (requiresExactCheckpoint ? HistoryStore.SaveTextStoryboardPlan(owner, checkpoint, review, Current)
                : HistoryStore.SaveTextStoryboardPlan(owner, checkpoint, review)); }
            finally
            {
                if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(marker); }
            }
            if (!saved)
            {
                if (Current()) Refused();
                return true;
            }
        }

        if (Current())
        {
            PublishWholeSceneEditRow(new(owner, owner.Id, visit, marker, null));
            if (Current()) PublishWholeSceneEditRow(new(owner, owner.Id, visit, notice, marker));
        }
        return true;
    }
    private void CommitWholeTextStoryboardOrder(Conversation owner, long visit, Storyboard? board, StoryCommand command)
    {
        string ownerId = owner.Id;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && ConversationRevision == visit
            && !owner.IsIncognito && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        HistoryStore.TextStoryboardWholeOrderCommit? saved = null;
        lock (_persistGate)
        {
            if (!Current()) return;
            if (board is not null && TextStoryboardPlanning.ReviewWholeOrder(owner, board, command) is { } exact
                && HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true) is { } checkpoint
                && Current())
            {
                string inverse = string.Join(", ", exact.Inverse.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                string notice = T(
                    $"Full text storyboard order saved. Scene text and existing attachments are unchanged. Undo only reverses the last move. Before any other scene change, reverse the whole reorder with: Reorder text storyboard scenes: {inverse}",
                    $"Ordine completo dello storyboard testuale salvato. Testi e allegati esistenti invariati. Annulla inverte solo l’ultimo spostamento. Prima di altre modifiche alle scene, inverti tutto il riordino con: Riordina le scene dello storyboard testuale: {inverse}");
                string[] markerIds = exact.After.Skip(1).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
                saved = HistoryStore.SaveTextStoryboardWholeOrder(owner, checkpoint, exact, markerIds, notice,
                    () => Current() && TextStoryboardPlanning.WholeOrderPredecessor(owner, exact.Before));
                if (saved is not null)
                {
                    owner.Messages.AddRange(saved.Rows);
                    owner.UpdatedUtc = saved.UpdatedUtc;
                }
            }
        }
        if (saved is null)
        {
            if (Current())
                RecordStoryNotice(T(
                    "The saved text storyboard was not changed. List each current scene number once in the new order, for example: Reorder text storyboard scenes: 3, 1, 2.",
                    "Lo storyboard testuale salvato non è stato modificato. Indica una volta ogni numero di scena nel nuovo ordine, ad esempio: Riordina le scene dello storyboard testuale: 3, 1, 2."),
                    error: true, persist: false);
            return;
        }
        ChatMessage? previous = null;
        foreach (ChatMessage row in saved.Rows)
        {
            if (!Current()) break;
            PublishWholeSceneEditRow(new(owner, ownerId, visit, row, previous));
            previous = row;
        }
    }

    private void SearchSavedTextStoryboardTitles(Conversation owner, long visit, Storyboard board, string fragment)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.FindSavedSceneTitles(owner, checkpoint.Conversation, board, fragment) is not { } matches)
            {
                RecordStoryNotice(T("The exact saved text storyboard could not be verified.",
                    "Non è stato possibile verificare lo storyboard testuale salvato."), error: true, persist: false);
                return;
            }

            if (HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                || !Current() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
            RecordStoryNotice(matches.Length == 0
                ? T("No scene titles match in this saved text storyboard.", "Nessun titolo corrisponde in questo storyboard testuale salvato.")
                : T("Matching saved scene titles:", "Titoli delle scene salvate corrispondenti:") + "\n"
                    + string.Join("\n", matches.Select(row => $"{row.Number}. {row.Title}")),
                persist: false);
        }
    }

    internal sealed record TextCharacterHandoffContext(Conversation Owner, long Visit,
        HistoryStore.NamedStoryboardCheckpoint Checkpoint, TextStoryboardCharacterHandoff.Review Review, long ImageLimit);

    internal TextCharacterHandoffContext? PrepareTextCharacterHandoff(Conversation owner)
    {
        long visit = ConversationRevision;
        long limit = CharacterImageLimit;
        lock (_persistGate)
        {
            if (!OwnsTextComicBatchVisit(owner, visit)
                || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardCharacterHandoff.Capture(checkpoint.Conversation, limit) is not { } review
                || !TextStoryboardCharacterHandoff.OnlyExactOutlineNotices(owner, visit, checkpoint.Conversation.Messages.Count, review)
                || !TextStoryboardCharacterHandoff.MatchesPredecessor(owner, review, limit)
                || !HasOrdinaryHandoffReference(owner, limit) || !OwnsTextComicBatchVisit(owner, visit)) return null;
            return new(owner, visit, checkpoint, review, limit);
        }
    }

    private static bool HasOrdinaryHandoffReference(Conversation owner, long limit)
    {
        try
        {
            var (image, _) = ChooseEditSource(owner, null, limit);
            return image is not null && CharacterReferenceFileReview.IsOrdinaryManagedReference(image,
                AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal bool SaveTextCharacterHandoff(TextCharacterHandoffContext context, Func<bool> stillCurrent)
    {
        var owner = context.Owner;
        bool Current() => stillCurrent() && OwnsTextComicBatchVisit(owner, context.Visit)
            && context.ImageLimit == CharacterImageLimit;
        HistoryStore.TextCharacterStoryboardCommit? saved;
        lock (_persistGate)
        {
            bool Owns() => Current() && HasOrdinaryHandoffReference(owner, context.ImageLimit)
                && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, context.Checkpoint)
                && TextStoryboardCharacterHandoff.OnlyExactOutlineNotices(owner, context.Visit, context.Checkpoint.Conversation.Messages.Count, context.Review)
                && TextStoryboardCharacterHandoff.MatchesPredecessor(owner, context.Review, context.ImageLimit);
            if (!Owns()) return false;
            string scope = Guid.NewGuid().ToString("N");
            string[] ids = context.Review.Draft.Scenes.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
            string notice = T("Character storyboard created from the saved text. The original draft is unchanged. No media was generated.",
                "Storyboard del personaggio creato dal testo salvato. La bozza originale è invariata. Nessun contenuto generato.");
            saved = HistoryStore.SaveTextCharacterStoryboard(owner, context.Checkpoint, context.Review, scope, ids, notice,
                context.ImageLimit, context.Visit, Owns);
            if (saved is null) return false;
            owner.Messages.AddRange(saved.Rows);
            owner.UpdatedUtc = saved.UpdatedUtc;
        }
        ChatMessage? previous = null;
        foreach (ChatMessage row in saved.Rows)
        {
            if (!Current()) break;
            PublishWholeSceneEditRow(new(owner, owner.Id, context.Visit, row, previous));
            previous = row;
        }
        return true;
    }

    private void ReadExactTextCharacterDraft(int? scene)
    {
        Conversation owner = Conversation;
        long visit = ConversationRevision;
        if (!OwnsTextComicBatchVisit(owner, visit) || ReadTextStoryboard(owner).Active is not { } text) return;
        ShowSavedTextStoryboardOutline(owner, visit, text, scene is { } exact ? new("show-scene", string.Empty, exact) : new("show", string.Empty));
    }

    private void ShowSavedTextStoryboardOutline(Conversation owner, long visit, Storyboard board, StoryCommand command)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.ReadSavedTextSelection(owner, checkpoint.Conversation, board, command) is not { } review)
            {
                RecordStoryNotice(T("The exact saved text storyboard could not be verified.",
                    "Non è stato possibile verificare lo storyboard testuale salvato."), error: true, persist: false);
                return;
            }

            if (HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                || !Current() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
            if (!review.Valid)
            {
                RecordStoryNotice(T("That selection is outside the saved text-only storyboard.",
                    "La selezione non rientra nello storyboard testuale salvato."), error: true, persist: false);
                return;
            }

            if (command.Operation == "show-scene" && review.Scenes is [var scene])
            {
                RecordOutline(T($"Scene {review.First}: {scene.Title}\nImage description: {scene.Still}\nMovement: {scene.Motion}\nSaved text only. No media was opened.",
                    $"Scena {review.First}: {scene.Title}\nDescrizione dell’immagine: {scene.Still}\nMovimento: {scene.Motion}\nSolo testo salvato. Nessun media è stato aperto."));
                return;
            }

            var outline = review.Scenes.Select((item, i) => $"{review.First + i}. {item.Title}");
            RecordOutline(T($"Saved text storyboard: {board.Title}", $"Storyboard testuale salvato: {board.Title}") + "\n"
                + (review.Scenes.Length == 0 ? T("No scenes yet.", "Nessuna scena per ora.") : string.Join("\n", outline))
                + "\n" + T("Say Show scene N from the saved text storyboard to read its full text. No render or reference is bound to this draft.",
                    "Scrivi Mostra la scena N dello storyboard testuale salvato per leggerne il testo. Nessun rendering o riferimento è associato a questa bozza."));
        }

        void RecordOutline(string text)
        {
            var notice = AddCharacterMessage("assistant", StorySummary, text);
            TextStoryboardCharacterHandoff.MarkReadOnlyOutlineNotice(owner, visit, board, notice);
        }
    }

    private void ReviewSavedTextStoryboardReorder(Conversation owner, long visit, Storyboard board)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.ReviewSavedTextReorder(owner, checkpoint.Conversation, board) is not { } changes)
            {
                RecordStoryNotice(T("The saved text storyboard reorder could not be verified.",
                    "Non è stato possibile verificare il riordino dello storyboard testuale salvato."), error: true, persist: false);
                return;
            }

            if (HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                || !Current() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
            if (changes.Length == 0)
            {
                RecordStoryNotice(T("No undoable reorder is available in this saved text storyboard.",
                    "Non c’è un riordino annullabile nello storyboard testuale salvato."), persist: false);
                return;
            }

            string rows = string.Join("\n", changes.Select(change =>
                $"{change.PreviousPosition} → {change.CurrentPosition}: {change.Title}"));
            RecordStoryNotice(T("Last reorder (previous → current):", "Ultimo riordino (prima → ora):")
                + "\n" + rows + "\n" + T(
                    "Review only. Say Undo the last storyboard move to restore the previous order.",
                    "Solo revisione. Scrivi Annulla l’ultimo spostamento dello storyboard per ripristinare l’ordine precedente."),
                persist: false);
        }
    }

    private void ShowSavedTextStoryboardProgress(Conversation owner, long visit, Storyboard board)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.ReadSavedTextProgress(owner, checkpoint.Conversation, board) is not { } progress)
            {
                RecordStoryNotice(T("Saved text storyboard progress could not be verified.",
                    "Non è stato possibile verificare l’avanzamento dello storyboard testuale salvato."), error: true, persist: false);
                return;
            }

            if (HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                || !Current() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)) return;
            RecordStoryNotice(T($"Saved text storyboard: {board.Title}\nScenes written: {progress.SceneCount}/{MaximumScenes}. Slots left: {progress.RemainingSlots}.\nThis draft has no linked media or character reference.",
                $"Storyboard testuale salvato: {board.Title}\nScene scritte: {progress.SceneCount}/{MaximumScenes}. Spazi disponibili: {progress.RemainingSlots}.\nQuesta bozza non ha media o riferimenti al personaggio associati."),
                persist: false);
        }
    }

    private void CompareSavedTextStoryboardScenes(Conversation owner, long visit, Storyboard board, StoryCommand command)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.CompareSavedTextScenePair(owner, checkpoint.Conversation, board, command) is not { } pair)
            {
                RecordStoryNotice(T("Choose two distinct scenes by number or exact unique title on the saved text storyboard.",
                    "Scegli due scene distinte per numero o titolo esatto e univoco nello storyboard testuale salvato."),
                    error: true, persist: false);
                return;
            }

            var lines = new List<string>
            {
                T($"Saved scenes {pair.First} and {pair.Second}: {pair.FirstTitle} / {pair.SecondTitle}",
                    $"Scene salvate {pair.First} e {pair.Second}: {pair.FirstTitle} / {pair.SecondTitle}"),
                T("Saved text only. No media was opened or changed.", "Solo testo salvato. Nessun media è stato aperto o modificato.")
            };
            foreach (var difference in pair.Changes)
            {
                string label = difference.Field switch
                {
                    StoryPromptField.Title => T("Scene title", "Titolo della scena"),
                    StoryPromptField.Still => T("Image description", "Descrizione dell’immagine"),
                    _ => T("Motion description", "Descrizione del movimento")
                };
                lines.Add(label + "\n" + T($"Scene {pair.First}: ", $"Scena {pair.First}: ") + difference.Before
                    + "\n" + T($"Scene {pair.Second}: ", $"Scena {pair.Second}: ") + difference.After);
            }
            if (pair.Changes.Count == 0)
                lines.Add(T("The saved scene text is identical.", "Il testo delle scene salvate è identico."));
            if (!Current() || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity
                || !Current() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
                return;
            RecordStoryNotice(string.Join("\n\n", lines), persist: false);
        }
    }

    private void InspectSavedTextStoryboardScene(Conversation owner, long visit, Storyboard board, string title)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.InspectSavedSceneByTitle(owner, checkpoint.Conversation, board, title) is not { } review)
            {
                RecordStoryNotice(T("The exact saved text storyboard could not be verified.",
                    "Non è stato possibile verificare lo storyboard testuale salvato."), error: true, persist: false);
                return;
            }

            if (review.Scene is not { } scene)
            {
                string numbers = string.Join(", ", review.Matches);
                RecordStoryNotice(review.Matches.Length == 0
                    ? T("No scene has that full title in the saved text storyboard.",
                        "Nessuna scena ha quel titolo completo nello storyboard testuale salvato.")
                    : T($"More than one scene matches that title ({numbers}). Ask by scene number.",
                        $"Più scene corrispondono a quel titolo ({numbers}). Indica il numero della scena."),
                    error: true, persist: false);
                return;
            }

            if (Current())
                RecordStoryNotice(T($"Scene {review.Matches[0]}: {scene.Title}\nImage description: {scene.Still}\nMovement: {scene.Motion}\nSaved text only. No media was opened.",
                    $"Scena {review.Matches[0]}: {scene.Title}\nDescrizione dell’immagine: {scene.Still}\nMovimento: {scene.Motion}\nSolo testo salvato. Nessun media è stato aperto."),
                    persist: false);
        }
    }

    private void CompareSavedTextStoryboardPromptEdit(Conversation owner, long visit, Storyboard board)
    {
        bool Current() => ReferenceEquals(Conversation, owner) && ConversationRevision == visit && !owner.IsIncognito
            && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;

        lock (_persistGate)
        {
            if (!Current()) return;
            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextStoryboardPlanning.CompareSavedPromptEdit(owner, checkpoint.Conversation, board) is not { } comparison)
            {
                RecordStoryNotice(T("No exact saved, undoable text storyboard edit could be confirmed.",
                    "Non è stato possibile confermare una modifica testuale salvata e annullabile dello storyboard."),
                    error: true, persist: false);
                return;
            }

            var lines = new List<string>
            {
                T($"Last undoable text edit • Scene {comparison.Number}: {comparison.Title}",
                    $"Ultima modifica testuale annullabile • Scena {comparison.Number}: {comparison.Title}"),
                T("Saved text only. No media was opened or changed.", "Solo testo salvato. Nessun media è stato aperto o modificato.")
            };
            foreach (var change in comparison.Changes)
            {
                string label = change.Field switch
                {
                    StoryPromptField.Title => T("Scene title", "Titolo della scena"),
                    StoryPromptField.Still => T("Image description", "Descrizione dell’immagine"),
                    _ => T("Motion description", "Descrizione del movimento")
                };
                lines.Add(label + "\n" + T("Before: ", "Prima: ") + change.Before
                    + "\n" + T("After: ", "Dopo: ") + change.After);
            }
            lines.Add(T("Say Undo the last scene prompt edit in the text-only storyboard to restore the previous text.",
                "Scrivi Annulla l’ultima modifica dei prompt nello storyboard testuale per ripristinare il testo precedente."));
            if (Current()) RecordStoryNotice(string.Join("\n\n", lines), persist: false);
        }
    }

}
