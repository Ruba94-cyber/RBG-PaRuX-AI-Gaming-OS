using System;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal sealed record ComicStoryboardSelection(Conversation Owner, ChatMessage DraftMessage, ComicDiscussionMode Comic,
        ComicStoryDraft Draft, Storyboard Board, ChatMessage PinEvent, string PinEventId, int? PinIndex,
        string AttachmentId, string Name, string Path, string MediaType, long Size, string Digest);

    internal ComicStoryboardSelection? PrepareComicStoryboardCopy(ChatMessage message)
    {
        lock (_persistGate)
        {
            var owner = Conversation;
            if (_comicDiscussion is not null || CaptureComicDraft(message) is not { } comic
                || message.ComicStory is not { } draft || ReadStoryboard(owner) is not { } board
                || CurrentComicPin(owner) is not { MessageId: { } pinEventId } pinEvent)
                return null;
            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            if (pin is null || digest is null || !IsManagedCharacterImage(pin)
                || !ComicStoryboardBridge.ShareCurrentPin(owner, message, pinEvent, board, pin.Id, digest)
                || AdmitIdleStoryboardChange(owner, board, pin, digest, HistoryStore.ReadStoryRenderResume(owner))
                    != StoryboardChangeAdmission.Allowed) return null;

            return new(owner, message, comic, draft with { Panels = draft.Panels.ToArray() },
                board with { Scenes = board.Scenes.ToArray() }, pinEvent, pinEventId, pinEvent.CharacterReferenceIndex, pin.Id, pin.FileName, pin.LocalPath, pin.MediaType, pin.SizeBytes, digest);
        }
    }

    internal ComicStoryboardSelection? PrepareCurrentComicStoryboardAppend(Conversation owner, int panel)
    {
        lock (_persistGate)
        {
            if (!ReferenceEquals(owner, Conversation) || owner.IsIncognito || panel < 1
                || LatestComicDraft(owner) is not { } current || PrepareComicStoryboardCopy(current) is not { } selection
                || selection.Board.Scenes.Count >= MaximumScenes
                || panel > selection.Draft.Panels.Length || selection.Draft.Panels[panel - 1].Number != panel)
                return null;
            return selection;
        }
    }

    internal bool SaveComicStoryboardAppend(ComicStoryboardSelection selection, ComicStoryboardBridge.AppendReview review,
        Func<bool> stillCurrent)
    {
        Conversation owner = selection.Owner;
        long revision = ConversationRevision;
        bool Current() => stillCurrent() && ReferenceEquals(owner, Conversation) && ConversationRevision == revision
            && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive && _comicDiscussion is null;
        ChatMessage edit, notice;
        lock (_persistGate)
        {
            if (!Current() || CaptureComicDraft(selection.DraftMessage, selection.Comic) is null
                || selection.DraftMessage.ComicStory is not { } draft
                || ComicStoryboardBridge.SelectAppend(draft, selection.Board, review.Panel.Number, review.Title, review.Motion) != review
                || !ComicStoryboardBridge.MatchesBoard(selection.Board, ReadStoryboard(owner))
                || !ReferenceEquals(selection.PinEvent, CurrentComicPin(owner))
                || selection.PinEvent.MessageId != selection.PinEventId
                || selection.PinEvent.CharacterReferenceIndex != selection.PinIndex) return false;

            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            if (pin is null || pin.Id != selection.AttachmentId || pin.FileName != selection.Name || pin.LocalPath != selection.Path
                || pin.MediaType != selection.MediaType || pin.SizeBytes != selection.Size || digest != selection.Digest
                || !IsManagedCharacterImage(pin) || !ComicStoryboardBridge.ShareCurrentPin(owner, selection.DraftMessage,
                    selection.PinEvent, selection.Board, selection.AttachmentId, selection.Digest)
                || AdmitIdleStoryboardChange(owner, selection.Board, pin, digest, HistoryStore.ReadStoryRenderResume(owner))
                    != StoryboardChangeAdmission.Allowed
                || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint) || !Current()) return false;

            string id = Guid.NewGuid().ToString("N");
            edit = new ChatMessage
            {
                Role = "user", MessageId = id, Content = review.Fields,
                CharacterReferenceAction = StoryScene, CharacterReferenceOwnerId = owner.Id,
                CharacterStoryScopeId = selection.Board.ScopeId
            };
            notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceAction = StorySummary, CharacterReferenceOwnerId = owner.Id,
                Content = T($"Added panel {review.Panel.Number} as storyboard scene {review.Position}. Nothing was rendered.",
                    $"Aggiunta la vignetta {review.Panel.Number} come scena {review.Position} dello storyboard. Non è stato generato nulla.")
            };
            owner.Messages.Add(edit);
            owner.Messages.Add(notice);
            bool saved = false;
            try
            {
                if (Current() && ComicStoryboardBridge.MatchesBoard(ComicStoryboardBridge.ExpectedAfterAppend(selection.Board, review, id),
                        ReadStoryboard(owner)))
                    saved = HistoryStore.SaveComicStoryboardAppend(owner, checkpoint, selection.Board, review, id);
            }
            finally
            {
                if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(edit); }
            }
            if (!saved) return false;
        }
        if (Current())
        {
            PublishWholeSceneEditRow(new(owner, owner.Id, revision, edit, null));
            PublishWholeSceneEditRow(new(owner, owner.Id, revision, notice, edit));
        }
        return true;
    }

    internal bool SaveComicStoryboardBatchAppend(ComicStoryboardSelection selection, ComicStoryboardBridge.BatchAppendReview review,
        Func<bool> stillCurrent)
    {
        Conversation owner = selection.Owner;
        long revision = ConversationRevision;
        bool Current() => stillCurrent() && ReferenceEquals(owner, Conversation) && ConversationRevision == revision
            && !owner.IsIncognito && !IsBusy && !_characterIntake && !GamingManager.Current.IsActive && _comicDiscussion is null;

        ChatMessage[] edits;
        ChatMessage notice;
        lock (_persistGate)
        {
            if (!Current() || !ReferenceEquals(selection.DraftMessage, LatestComicDraft(owner))
                || CaptureComicDraft(selection.DraftMessage, selection.Comic) is null
                || selection.DraftMessage.ComicStory is not { } draft
                || !ComicStoryboardBridge.MatchesBatchReview(draft, selection.Board, review)
                || !ComicStoryboardBridge.MatchesBoard(selection.Board, ReadStoryboard(owner))
                || !ReferenceEquals(selection.PinEvent, CurrentComicPin(owner))
                || selection.PinEvent.MessageId != selection.PinEventId
                || selection.PinEvent.CharacterReferenceIndex != selection.PinIndex) return false;

            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            if (pin is null || pin.Id != selection.AttachmentId || pin.FileName != selection.Name || pin.LocalPath != selection.Path
                || pin.MediaType != selection.MediaType || pin.SizeBytes != selection.Size || digest != selection.Digest
                || !IsManagedCharacterImage(pin) || !ComicStoryboardBridge.ShareCurrentPin(owner, selection.DraftMessage,
                    selection.PinEvent, selection.Board, selection.AttachmentId, selection.Digest)
                || AdmitIdleStoryboardChange(owner, selection.Board, pin, digest, HistoryStore.ReadStoryRenderResume(owner))
                    != StoryboardChangeAdmission.Allowed
                || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint) || !Current()) return false;

            string[] ids = review.Entries.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
            edits = review.Entries.Select((entry, i) => new ChatMessage
            {
                Role = "user", MessageId = ids[i], Content = entry.Fields,
                CharacterReferenceAction = StoryScene, CharacterReferenceOwnerId = owner.Id,
                CharacterStoryScopeId = selection.Board.ScopeId
            }).ToArray();
            notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceAction = StorySummary, CharacterReferenceOwnerId = owner.Id,
                Content = T($"Added panels {review.Range.Describe(italian: false)} as storyboard scenes {review.Entries[0].Position} to {review.Entries[^1].Position}. Nothing was rendered.",
                    $"Aggiunte le vignette {review.Range.Describe(italian: true)} come scene dello storyboard dalla {review.Entries[0].Position} alla {review.Entries[^1].Position}. Non è stato generato nulla.")
            };
            var expectedBoard = ComicStoryboardBridge.ExpectedAfterBatchAppend(selection.Board, review, ids);
            bool AcceptsStagedSuffix() => owner.Messages.Count > edits.Length && ReferenceEquals(owner.Messages[^1], notice)
                && owner.Messages.Skip(owner.Messages.Count - edits.Length - 1).Take(edits.Length).SequenceEqual(edits)
                && ComicStoryboardBridge.MatchesBoard(expectedBoard, ReadStoryboard(owner));
            bool OwnsWrite()
            {
                if (!Current() || !ReferenceEquals(selection.DraftMessage, LatestComicDraft(owner))
                    || !AcceptsStagedSuffix()
                    || !ReferenceEquals(selection.PinEvent, CurrentComicPin(owner))
                    || selection.PinEvent.MessageId != selection.PinEventId
                    || selection.PinEvent.CharacterReferenceIndex != selection.PinIndex) return false;
                var (currentPin, currentDigest) = ChooseEditSource(owner, null, CharacterImageLimit);
                return currentPin is not null && currentPin.FileName == selection.Name && currentPin.LocalPath == selection.Path
                    && currentPin.MediaType == selection.MediaType && currentPin.SizeBytes == selection.Size
                    && selection.Comic.Matches(owner, selection.DraftMessage, selection.PinEvent, currentPin.Id, currentDigest);
            }
            owner.Messages.AddRange(edits);
            owner.Messages.Add(notice);
            bool saved = false;
            try
            {
                if (Current() && AcceptsStagedSuffix())
                    saved = HistoryStore.SaveComicStoryboardBatchAppend(owner, checkpoint, selection.Board, review, ids, OwnsWrite);
            }
            finally
            {
                if (!saved)
                {
                    owner.Messages.Remove(notice);
                    foreach (ChatMessage edit in edits) owner.Messages.Remove(edit);
                }
            }
            if (!saved) return false;
        }

        ChatMessage? previous = null;
        foreach (ChatMessage row in edits.Append(notice))
        {
            if (!Current()) break;
            PublishWholeSceneEditRow(new(owner, owner.Id, revision, row, previous));
            previous = row;
        }
        return true;
    }

    internal bool SaveComicStoryboardCopy(ComicStoryboardSelection selection, ComicStoryboardBridge.Review review,
        Func<bool> stillCurrent)
    {
        Conversation owner = selection.Owner;
        string ownerId = owner.Id;
        long revision = ConversationRevision;
        bool Current() => stillCurrent() && ReferenceEquals(owner, Conversation) && owner.Id == ownerId
            && ConversationRevision == revision && !owner.IsIncognito && !IsBusy && !_characterIntake
            && !GamingManager.Current.IsActive && _comicDiscussion is null;
        ChatMessage edit, notice;
        lock (_persistGate)
        {
            if (!Current()
                || CaptureComicDraft(selection.DraftMessage, selection.Comic) is null
                || selection.DraftMessage.ComicStory is not { } draft
                || ComicStoryboardBridge.Select(draft, selection.Board, review.PanelNumber, review.SceneNumber) != review
                || !ComicStoryboardBridge.MatchesBoard(selection.Board, ReadStoryboard(owner))
                || !ReferenceEquals(selection.PinEvent, CurrentComicPin(owner))
                || selection.PinEvent.MessageId != selection.PinEventId
                || selection.PinEvent.CharacterReferenceIndex != selection.PinIndex) return false;

            var (pin, digest) = ChooseEditSource(owner, null, CharacterImageLimit);
            if (pin is null || pin.Id != selection.AttachmentId
                || pin.FileName != selection.Name || pin.LocalPath != selection.Path || pin.MediaType != selection.MediaType
                || pin.SizeBytes != selection.Size || digest != selection.Digest || !IsManagedCharacterImage(pin)
                || !ComicStoryboardBridge.ShareCurrentPin(owner, selection.DraftMessage, selection.PinEvent,
                    selection.Board, selection.AttachmentId, selection.Digest))
                return false;

            var command = new StoryCommand("edit-still", review.Panel.ImagePrompt, review.SceneNumber);
            var (admission, fields) = PrepareScenePromptChange(owner, selection.Board, command, pin, digest,
                HistoryStore.ReadStoryRenderResume(owner));
            if (admission != SceneDuplicateAdmission.Allowed || fields is null
                || HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId) is not { } checkpoint
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint) || !Current()) return false;

            string editId = Guid.NewGuid().ToString("N");

            edit = new ChatMessage
            {
                Role = "user", MessageId = editId, Content = fields,
                CharacterReferenceAction = StoryEdit, CharacterReferenceOwnerId = owner.Id,
                CharacterStorySceneId = review.Scene.Id, CharacterStoryScopeId = selection.Board.ScopeId
                // No parent still or media fields: the new scene cannot inherit any old output.
            };
            notice = new ChatMessage
            {
                Role = "assistant", CharacterReferenceAction = StorySummary, CharacterReferenceOwnerId = owner.Id,
                Content = T(
                    $"Copied panel {review.PanelNumber}'s image description into scene {review.SceneNumber}. Its title and motion were kept. No media was copied or created. Say “Undo the last storyboard prompt edit” to restore the previous prompt.",
                    $"Copiata la descrizione della vignetta {review.PanelNumber} nella scena {review.SceneNumber}. Titolo e movimento sono invariati. Nessun media copiato o creato. Scrivi «Annulla l’ultima modifica dei prompt dello storyboard» per ripristinare la descrizione.")
            };
            owner.Messages.Add(edit);
            owner.Messages.Add(notice);
            bool saved = false;
            try
            {
                if (Current() && ComicStoryboardBridge.MatchesBoard(
                        ComicStoryboardBridge.ExpectedAfterCopy(selection.Board, review, editId), ReadStoryboard(owner)))
                    saved = HistoryStore.SaveComicStoryboardCopy(owner, checkpoint, selection.Board, review, editId, fields);
            }
            finally
            {
                if (!saved) { owner.Messages.Remove(notice); owner.Messages.Remove(edit); }
            }
            if (!saved) return false;
        }

        if (Current())
        {
            PublishWholeSceneEditRow(new(owner, ownerId, revision, edit, null));
            PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, edit));
        }
        return true;
    }
}
