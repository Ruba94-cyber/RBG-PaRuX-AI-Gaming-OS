using System;
using System.Globalization;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    private void MoveCharacterStoryboardSceneRelative(Conversation owner, long visit, Storyboard? board, StoryCommand command)
    {
        string ownerId = owner.Id;
        bool Current() => ReferenceEquals(Conversation, owner) && owner.Id == ownerId && ConversationRevision == visit
            && !owner.IsIncognito && !IsBusy && !_characterIntake && _comicDiscussion is null && !GamingManager.Current.IsActive;
        if (!Current()) return;
        ChatMessage? marker = null, notice = null;
        lock (_persistGate)
        {
            if (!Current()) return;
            string? failure = null;
            if (board is null || BindStoryboardRelativeMove(board, command) is not { } move)
            {
                failure = T("Choose two different scene numbers or unique exact titles. A scene already in the requested position is unchanged.",
                    "Indica due numeri di scena diversi o titoli esatti e univoci. Una scena già nella posizione richiesta resta invariata.");
            }
            else
            {
                var checkpoint = HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true);
                var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
                var resume = HistoryStore.ReadStoryRenderResume(owner, readOnly: true);
                var admission = AdmitIdleStoryboardChange(owner, board, pin, digest, resume);
                if (!Current()) return;
                if (admission == StoryboardChangeAdmission.HasResume)
                    failure = StoryResumePendingNotice();
                else if (checkpoint is null || admission != StoryboardChangeAdmission.Allowed
                    || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                    || !MatchesNamedSceneEditCheckpoint(owner, checkpoint.Conversation, board))
                    failure = T("The idle saved storyboard could not be confirmed. Nothing was changed.",
                        "Non è stato possibile confermare lo storyboard inattivo salvato. Nessuna modifica effettuata.");
                else
                {
                    marker = new ChatMessage
                    {
                        Role = "user", MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = ownerId,
                        CharacterReferenceAction = StoryMove, CharacterStoryScopeId = board.ScopeId,
                        CharacterStorySceneId = move.Source.Id, Content = move.Destination.ToString(CultureInfo.InvariantCulture)
                    };
                    notice = MakeNotice(T("Scene moved relative to the selected anchor. Existing media is unchanged. Say Undo the last storyboard move before another scene edit to restore the previous order.",
                        "Scena spostata rispetto a quella indicata. I media restano invariati. Scrivi Annulla l’ultimo spostamento dello storyboard prima di modificare un’altra scena per ripristinare l’ordine."), false);
                    owner.Messages.Add(marker);
                    owner.Messages.Add(notice);
                    bool saved = false;
                    try { saved = Current() && HistoryStore.SaveRelativeStoryboardMove(owner, checkpoint, board, move, marker.MessageId!, Current); }
                    finally
                    {
                        if (!saved)
                        {
                            owner.Messages.Remove(notice);
                            owner.Messages.Remove(marker);
                            marker = notice = null;
                        }
                    }
                    if (!saved)
                        failure = T("The scene order could not be saved. Nothing was changed.",
                            "Non è stato possibile salvare l’ordine delle scene. Nessuna modifica effettuata.");
                }
            }
            if (failure is not null)
            {
                if (!Current()) return;
                notice = MakeNotice(failure, true);
                owner.Messages.Add(notice);
            }
        }
        if (!Current() || notice is null) return;
        if (marker is not null) PublishWholeSceneEditRow(new(owner, ownerId, visit, marker, null));
        if (Current()) PublishWholeSceneEditRow(new(owner, ownerId, visit, notice, marker));

        ChatMessage MakeNotice(string text, bool error) => new()
        {
            Role = "assistant", Content = text, IsError = error,
            CharacterReferenceOwnerId = ownerId, CharacterReferenceAction = StorySummary
        };
    }
}
