using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal sealed record TextComicBatchContext(Conversation Owner, long Visit,
        HistoryStore.NamedStoryboardCheckpoint Checkpoint, ComicStoryboardBridge.PanelRange Range,
        IReadOnlyList<ComicStoryPanel> Panels)
    {
        internal TextComicBatchSelection? Review((string Title, string Motion)[] inputs) =>
            TextComicBatchSelection.Prepare(Checkpoint.Conversation, Range, inputs);
    }

    private bool OwnsTextComicBatchVisit(Conversation owner, long visit) => ReferenceEquals(owner, Conversation)
        && ConversationRevision == visit && !owner.IsIncognito && !IsBusy && !_characterIntake
        && _comicDiscussion is null && !GamingManager.Current.IsActive;

    internal TextComicBatchContext? PrepareTextComicStoryboardBatchAppend(Conversation owner, ComicStoryboardBridge.PanelRange range)
    {
        long visit = ConversationRevision;
        lock (_persistGate)
        {
            if (!OwnsTextComicBatchVisit(owner, visit)
                || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
                || owner.Messages.Count != checkpoint.Conversation.Messages.Count
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                || TextComicBatchSelection.PreviewPanels(checkpoint.Conversation, range) is not { } panels
                || !OwnsTextComicBatchVisit(owner, visit))
                return null;
            return new(owner, visit, checkpoint, range, panels);
        }
    }

    internal bool SaveTextComicStoryboardBatchAppend(TextComicBatchContext context, TextComicBatchSelection review,
        Func<bool> stillCurrent)
    {
        Conversation owner = context.Owner;
        string ownerId = owner.Id;
        bool Current() => stillCurrent() && owner.Id == ownerId && OwnsTextComicBatchVisit(owner, context.Visit);
        HistoryStore.TextComicStoryboardBatchCommit? saved;
        lock (_persistGate)
        {
            if (!Current() || review.Review.Range != context.Range
                || context.Review(review.Review.Entries.Select(entry => (entry.Title, entry.Motion)).ToArray()) is not { } exact
                || exact.ComicRevisionId != review.ComicRevisionId || exact.ScopeId != review.ScopeId
                || exact.ActivationId != review.ActivationId || !exact.Review.Entries.SequenceEqual(review.Review.Entries)
                || !exact.MatchesPredecessor(owner)
                || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, context.Checkpoint) || !Current())
                return false;

            string[] ids = exact.Review.Entries.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
            string notice = T($"Added panels {exact.Review.Range.Describe(italian: false)} as text-only storyboard scenes. Nothing was rendered.",
                $"Vignette {exact.Review.Range.Describe(italian: true)} aggiunte come scene dello storyboard testuale. Non è stato generato nulla.");
            saved = HistoryStore.SaveTextComicStoryboardBatchAppend(owner, context.Checkpoint, exact, ids, notice,
                () => Current() && exact.MatchesPredecessor(owner));
            if (saved is null) return false;
            // Apply the storage-owned suffix only after the guarded local commit.
            // An active visit may no longer be on screen when it next needs history.
            owner.Messages.AddRange(saved.Rows);
            owner.UpdatedUtc = saved.UpdatedUtc;
        }

        ChatMessage? previous = null;
        foreach (ChatMessage row in saved.Rows)
        {
            if (!Current()) break;
            PublishWholeSceneEditRow(new(owner, ownerId, context.Visit, row, previous));
            previous = row;
        }
        return true;
    }
}
