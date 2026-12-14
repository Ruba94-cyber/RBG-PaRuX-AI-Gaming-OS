using System;
using System.Linq;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private void CommitStoryboardSceneRemoval(Conversation owner, long revision, Storyboard before, int number)
    {
        string ownerId = owner.Id;
        ChatMessage? removal = null;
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
            int index = number - 1;
            if (admission != StoryboardChangeAdmission.Allowed || !SameBoard(board)
                || !board!.Scenes.SequenceEqual(before.Scenes))
                notice = Notice(admission switch
                {
                    StoryboardChangeAdmission.HasResume => StoryResumePendingNotice(),
                    StoryboardChangeAdmission.Busy => T("Wait for the current storyboard job to finish before removing a scene.",
                        "Attendi la fine del lavoro sullo storyboard prima di rimuovere una scena."),
                    _ => T("The active storyboard could not be confirmed. Nothing was changed.",
                        "Impossibile confermare lo storyboard attivo. Nessuna modifica effettuata.")
                }, true);
            else if (index < 0 || index >= board.Scenes.Count)
                notice = Notice(T("That scene number does not exist in this storyboard.",
                    "Quel numero di scena non esiste in questo storyboard."), true);
            else
            {
                Scene scene = board.Scenes[index];
                string removalId = Guid.NewGuid().ToString("N");
                removal = new ChatMessage
                {
                    Role = "user", MessageId = removalId, Content = "remove", CharacterReferenceAction = StoryRemove,
                    CharacterReferenceOwnerId = ownerId, CharacterStorySceneId = scene.Id, CharacterStoryScopeId = board.ScopeId
                };
                notice = Notice(T(
                    "Scene removed. Its files were kept. To undo before the next scene edit, say Restore the last removed storyboard scene.",
                    "Scena rimossa. I file sono stati conservati. Per annullare prima di un’altra modifica, scrivi Ripristina l’ultima scena rimossa dallo storyboard."), false);
                owner.Messages.Add(removal);
                owner.Messages.Add(notice);
                bool saved = false;
                try
                {
                    var projection = ReadStoryboard(owner);
                    if (Current() && SameBoard(projection) && projection!.UndoRemoval == new RemovedScene(scene, index, removalId)
                        && projection.Scenes.SequenceEqual(before.Scenes.Where((_, i) => i != index)))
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
                        owner.Messages.Remove(removal);
                        removal = null;
                    }
                }
                if (!saved)
                    notice = Notice(T("The scene removal could not be saved. Nothing was changed.",
                        "Impossibile salvare la rimozione della scena. Nessuna modifica effettuata."), true);
            }
            if (removal is null) owner.Messages.Add(notice);
        }
        if (!Current()) return;
        if (removal is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, removal, null));
        PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, removal));
        if (notifySharedSave && Current()) ConversationPersisted?.Invoke();
    }
}
