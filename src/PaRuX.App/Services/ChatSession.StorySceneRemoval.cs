using System;
using System.Linq;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private void CommitStoryboardSceneRemoval(Conversation owner, long revision, Storyboard before, int number) =>
        CommitStoryboardRemovalChange(owner, revision, before, number);

    private void CommitStoryboardSceneRestore(Conversation owner, long revision, Storyboard before) =>
        CommitStoryboardRemovalChange(owner, revision, before, removalNumber: null);

    private void CommitStoryboardRemovalChange(Conversation owner, long revision, Storyboard before, int? removalNumber)
    {
        bool restore = removalNumber is null;
        string ownerId = owner.Id;
        ChatMessage? mutation = null;
        ChatMessage notice;
        bool notifySharedSave = false;
        bool Current() => ReferenceEquals(owner, Conversation) && revision == ConversationRevision
            && owner.Id == ownerId && !owner.IsIncognito && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake;
        ChatMessage Notice(string content, bool error) => new()
        {
            Role = "assistant", Content = content, IsError = error, CharacterReferenceAction = StorySummary,
            CharacterReferenceOwnerId = ownerId
        };
        bool SameBoard(Storyboard? board) => board is not null && board.ScopeId == before.ScopeId
            && board.ReopenedById == before.ReopenedById && board.Title == before.Title;

        lock (_persistGate)
        {
            if (!Current()) return;
            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            var admission = AdmitIdleStoryboardChange(owner, before, pin, digest, HistoryStore.ReadStoryRenderResume(owner));
            var board = ReadStoryboard(owner);
            if (!Current()) return;
            RemovedScene? entry = restore ? before.UndoRemoval : null;
            int index = restore ? entry?.Index ?? -1 : removalNumber!.Value - 1;
            if (admission != StoryboardChangeAdmission.Allowed || !SameBoard(board)
                || !board!.Scenes.SequenceEqual(before.Scenes) || (restore && board.UndoRemoval != entry))
                notice = Notice(admission switch
                {
                    StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                    StoryboardChangeAdmission.Busy when restore => T("Wait for the current storyboard job to finish before restoring a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di ripristinare una scena."),
                    StoryboardChangeAdmission.Busy => T("Wait for the current storyboard job to finish before removing a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di rimuovere una scena."),
                    _ => T("The active storyboard could not be confirmed. Nothing was changed.",
                        "Impossibile confermare lo storyboard attivo. Nessuna modifica effettuata.")
                }, true);
            else if (restore && (entry is null || index < 0 || index > board.Scenes.Count))
                notice = Notice(T("There is no scene removal to undo on this storyboard.",
                    "Non c’è una rimozione da annullare in questo storyboard."), true);
            else if (!restore && (index < 0 || index >= board.Scenes.Count))
                notice = Notice(T("That scene number does not exist in this storyboard.",
                    "Quel numero di scena non esiste in questo storyboard."), true);
            else
            {
                Scene scene = restore ? entry!.Scene : board.Scenes[index];
                string mutationId = Guid.NewGuid().ToString("N");
                mutation = new ChatMessage
                {
                    Role = "user", MessageId = mutationId,
                    Content = restore ? T("Restore the last removed storyboard scene", "Ripristina l’ultima scena rimossa dallo storyboard") : "remove",
                    CharacterReferenceAction = restore ? StoryRestore : StoryRemove,
                    CharacterReferenceOwnerId = ownerId, CharacterStorySceneId = scene.Id, CharacterStoryScopeId = board.ScopeId,
                    CharacterStoryRemovalId = entry?.RemovalId
                };
                notice = Notice(restore
                    ? T("Scene restored to its original position. Its previous media is unchanged.",
                        "Scena ripristinata nella posizione originale. I suoi media non sono cambiati.")
                    : T("Scene removed. Its files were kept. To undo before the next scene edit, say Restore the last removed storyboard scene.",
                        "Scena rimossa. I file sono stati conservati. Per annullare prima di un’altra modifica, scrivi Ripristina l’ultima scena rimossa dallo storyboard."),
                    false);
                owner.Messages.Add(mutation);
                owner.Messages.Add(notice);
                bool saved = false;
                try
                {
                    var projection = ReadStoryboard(owner);
                    var projectedUndo = restore ? null : new RemovedScene(scene, index, mutationId);
                    var expectedScenes = restore
                        ? before.Scenes.Take(index).Append(scene).Concat(before.Scenes.Skip(index))
                        : before.Scenes.Where((_, i) => i != index);
                    if (Current() && SameBoard(projection) && projection!.UndoRemoval == projectedUndo
                        && projection.Scenes.SequenceEqual(expectedScenes))
                    {
                        // This existed on the ordinary Persist route; do not broaden its sync eligibility.
                        bool localCheckpoint = owner.Messages.Any(message => message.IsStreaming && message.TextGenerationId != null);
                        saved = HistoryStore.Save(owner, localCheckpoint);
                        notifySharedSave = saved && !localCheckpoint;
                    }
                }
                finally
                {
                    if (!saved)
                    {
                        owner.Messages.Remove(notice);
                        owner.Messages.Remove(mutation);
                        mutation = null;
                    }
                }
                if (!saved)
                    notice = Notice(restore
                        ? T("The scene restore could not be saved. Nothing was changed.",
                            "Impossibile salvare il ripristino della scena. Nessuna modifica effettuata.")
                        : T("The scene removal could not be saved. Nothing was changed.",
                            "Impossibile salvare la rimozione della scena. Nessuna modifica effettuata."), true);
            }
            if (mutation is null) owner.Messages.Add(notice);
        }
        if (!Current()) return;
        if (mutation is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, mutation, null));
        PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, mutation));
        if (notifySharedSave && Current()) ConversationPersisted?.Invoke();
    }
}
