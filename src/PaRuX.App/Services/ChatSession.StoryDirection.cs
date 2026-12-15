using System;
using System.Linq;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private void CopyStoryboardDirection(StoryCommand command, bool incompatibleInput)
    {
        Conversation owner = Conversation;
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => ReferenceEquals(owner, Conversation) && owner.Id == ownerId && ConversationRevision == revision
            && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive;
        void Notice(string text, bool error)
        {
            if (Current()) RecordStoryNotice(text, error, persist: false);
        }

        if (!Current()) return;
        if (incompatibleInput || _comicDiscussion is not null || command.Operation is not ("direction-copy" or NamedDirectionCopy))
        {
            Notice(T(
                "In the saved storyboard chat, say “Copy visual direction from storyboard scene 1 to scene 2” without attachments or a skill. Exit comic discussion first.",
                "Nella chat con lo storyboard salvato, scrivi «Copia la regia visiva dalla scena 1 alla scena 2 dello storyboard» senza allegati o skill. Esci prima dalla discussione del fumetto."), error: true);
            return;
        }

        var board = ReadStoryboard(owner);
        var pinEvent = CurrentComicPin(owner);
        var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
        if (board is null || pinEvent is null || pin is null || !IsManagedCharacterImage(pin))
        {
            Notice(T("Open the saved storyboard with its local character reference first. Nothing was changed.",
                "Apri prima lo storyboard salvato con il suo riferimento locale. Nessuna modifica effettuata."), error: true);
            return;
        }
        StoryCommand? named = command.Operation == NamedDirectionCopy ? command : null;
        if (named is not null)
        {
            if (BindNamedDirectionCopy(board, named) is not { } exact)
            {
                Notice(T("Each title must identify one different saved scene. If titles repeat, use the scene numbers. Nothing was changed.",
                    "Ogni titolo deve identificare una scena salvata diversa. Se i titoli si ripetono, usa i numeri delle scene. Nessuna modifica effettuata."), error: true);
                return;
            }
            command = exact;
        }
        var (admission, fields) = PrepareSceneDirectionCopy(owner, board, command, pin, digest,
            HistoryStore.ReadStoryRenderResume(owner));
        if (admission != SceneDuplicateAdmission.Allowed || fields is null)
        {
            Notice(admission switch
            {
                SceneDuplicateAdmission.HasResume => StoryResumePendingNotice(),
                SceneDuplicateAdmission.Busy => T("Wait for the current storyboard job to finish. Nothing was changed.",
                    "Attendi la fine del lavoro sullo storyboard. Nessuna modifica effettuata."),
                SceneDuplicateAdmission.MissingScene => T("Both scenes must exist in the current storyboard. Nothing was changed.",
                    "Entrambe le scene devono esistere nello storyboard corrente. Nessuna modifica effettuata."),
                SceneDuplicateAdmission.Allowed => T("The destination already has both prompts. Its revision and media were kept.",
                    "La destinazione ha già entrambe le descrizioni. Revisione e media sono rimasti invariati."),
                _ => T("The storyboard or reference changed. Nothing was copied.",
                    "Lo storyboard o il riferimento è cambiato. Non è stato copiato nulla.")
            }, error: admission != SceneDuplicateAdmission.Allowed);
            return;
        }

        var source = board.Scenes[command.Number - 1];
        var target = board.Scenes[command.Destination - 1];
        var edit = new ChatMessage
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = fields,
            CharacterReferenceAction = StoryEdit, CharacterReferenceOwnerId = ownerId,
            CharacterStorySceneId = target.Id, CharacterStoryScopeId = board.ScopeId
            // No still-parent/asset receipt: this text copy cannot make old media active.
        };
        var notice = new ChatMessage
        {
            Role = "assistant", CharacterReferenceAction = StorySummary, CharacterReferenceOwnerId = ownerId,
            Content = T(
                $"Copied both visual prompts from scene {command.Number} to scene {command.Destination}. The destination keeps its title and needs its own media. Say Undo the last storyboard prompt edit to restore both prompts.",
                $"Copiate entrambe le descrizioni dalla scena {command.Number} alla scena {command.Destination}. La destinazione conserva il titolo, ma richiede i propri media. Scrivi Annulla l’ultima modifica dei prompt dello storyboard per ripristinarle entrambe.")
        };

        lock (_persistGate)
        {
            var liveResume = HistoryStore.ReadStoryRenderResume(owner);
            var (livePin, liveDigest) = ChooseEditSource(owner, null, CharacterImageLimit);
            var (liveAdmission, liveFields) = PrepareSceneDirectionCopy(owner, board, command, livePin, liveDigest, liveResume);
            if (!Current() || _comicDiscussion is not null
                || !ReferenceEquals(pinEvent, CurrentComicPin(owner))
                || livePin is null || livePin.Id != pin.Id || livePin.LocalPath != pin.LocalPath
                || livePin.FileName != pin.FileName || livePin.MediaType != pin.MediaType || livePin.SizeBytes != pin.SizeBytes
                || liveDigest != digest || !IsManagedCharacterImage(livePin)
                || (named is not null && (ReadStoryboard(owner) is not { } liveBoard || BindNamedDirectionCopy(liveBoard, named) != command))
                || liveAdmission != SceneDuplicateAdmission.Allowed || liveFields != fields)
                return;

            var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true);
            if (!Current()) return;
            if (checkpoint is null || !MatchesNamedSceneEditCheckpoint(owner, checkpoint.Conversation, board)
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))
            {
                Notice(T("The open chat no longer matches the saved storyboard. Reopen it before copying direction.",
                    "La chat aperta non coincide più con lo storyboard salvato. Riaprila prima di copiare la regia."), error: true);
                return;
            }

            var expected = target with { RevisionId = edit.MessageId!, Still = source.Still, Motion = source.Motion,
                StillLineage = null, StillAnchor = null };
            owner.Messages.Add(edit);
            bool saved = false;
            try
            {
                var projected = ReadStoryboard(owner);
                if (Current() && _comicDiscussion is null && projected is not null && projected.Title == board.Title
                    && projected.ScopeId == board.ScopeId && projected.ReopenedById == board.ReopenedById
                    && projected.Scenes.SequenceEqual(board.Scenes.Select((scene, i) => i == command.Destination - 1 ? expected : scene)))
                {
                    owner.Messages.Add(notice);
                    saved = HistoryStore.SaveStoryboardDirectionCopy(owner, checkpoint, board, expected, fields);
                }
            }
            finally
            {
                if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(edit); }
            }
            if (!saved)
            {
                Notice(T("The direction copy could not be saved. Nothing was changed.",
                    "Impossibile salvare la copia della regia. Nessuna modifica effettuata."), error: true);
                return;
            }
        }

        if (!Current()) return;
        try
        {
            MessageAdded?.Invoke(edit);
            if (Current()) MessageAdded?.Invoke(notice);
        }
        catch (Exception) { } // View observers cannot undo the committed local edit.
    }
}
