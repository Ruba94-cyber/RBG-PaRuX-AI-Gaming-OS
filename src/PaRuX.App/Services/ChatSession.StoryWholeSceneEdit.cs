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

    private void CommitWholeStoryboardSceneEdit(Conversation owner, long revision, Storyboard board, StoryCommand command)
    {
        ChatMessage? edit = null, notice = null;
        string? text = null;
        bool error = true;
        string? ownerId = null;
        lock (_persistGate)
        {
            if (!ReferenceEquals(owner, Conversation) || revision != ConversationRevision || owner.IsIncognito
                || IsBusy || _characterIntake || GamingManager.Current.IsActive) return;
            ownerId = owner.Id;
            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            var (admission, proposed) = PrepareWholeSceneEdit(owner, board, command, pin, digest,
                HistoryStore.ReadStoryRenderResume(owner));
            if (admission == SceneDuplicateAdmission.HasResume)
                text = StoryResumePendingNotice();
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
                if (!promptsChanged && current.Title == proposed.Title)
                {
                    text = T("The title and both prompts already match. Nothing was changed.",
                        "Il titolo e le due descrizioni coincidono già. Nessuna modifica effettuata.");
                    error = false;
                }
                else
                {
                    edit = new ChatMessage
                    {
                        Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = command.Text,
                        CharacterReferenceAction = StoryEdit, CharacterReferenceOwnerId = owner.Id,
                        CharacterStorySceneId = current.Id, CharacterStoryScopeId = board.ScopeId
                    };
                    Scene expected = promptsChanged ? proposed with { RevisionId = edit.MessageId! }
                        : current with { Title = proposed.Title };
                    string success = promptsChanged
                        ? T("Scene updated. The new revision needs its own media. Nothing was generated.",
                            "Scena aggiornata. La nuova revisione richiede propri media. Non è stato generato nulla.")
                        : T("Scene title updated. Its prompts and existing media links were kept.",
                            "Titolo della scena aggiornato. Descrizioni e collegamenti ai media invariati.");
                    owner.Messages.Add(edit);
                    bool saved = false;
                    try
                    {
                        var projected = ReadStoryboard(owner);
                        if (projected is not null && projected.ScopeId == board.ScopeId && projected.Title == board.Title
                            && projected.ReopenedById == board.ReopenedById
                            && projected.Scenes.SequenceEqual(board.Scenes.Select((scene, i) =>
                                i == command.Number - 1 ? expected : scene)))
                        {
                            notice = MakeNotice(success, false);
                            owner.Messages.Add(notice);
                            saved = HistoryStore.Save(owner, localCheckpoint: true);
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
            if (notice is null && text is not null)
            {
                // Refusals and no-ops report locally without another save or a sync.
                notice = MakeNotice(text, error);
                owner.Messages.Add(notice);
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
        if (edit is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, edit, null));
        if (notice is not null) PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, edit));
    }
}
