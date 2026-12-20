using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

/// <summary>Transient local discussion anchored to one exact in-memory draft and pin.</summary>
internal sealed class ComicDiscussionMode(Conversation owner, ChatMessage draftMessage, ComicStoryDraft draft,
    ChatMessage? pin, string? pinAttachmentId, string? pinDigest)
{
    private readonly string _ownerId = owner.Id;
    private readonly string? _draftId = draftMessage.MessageId;
    // Discussions and contextual edit previews can outlive a send. A mutable panel
    // slot must not inherit the previous text's discussion or approval just because
    // the outer draft record has not changed.
    private readonly ComicStoryPanel[]? _reviewedPanels = draft.Panels?.ToArray();
    private readonly List<ComicStoryDiscussionTurn> _recent = [];
    private readonly Dictionary<int, List<ComicStoryDiscussionTurn>> _panelRecent = [];

    internal bool Matches(Conversation live, ChatMessage? latestDraft, ChatMessage? livePin, string? attachmentId, string? digest) =>
        ReferenceEquals(owner, live) && owner.Id == _ownerId && !live.IsIncognito
        && latestDraft is not null && ReferenceEquals(draftMessage, latestDraft) && ReferenceEquals(draft, latestDraft.ComicStory)
        && _reviewedPanels is not null && draft.Panels is { } currentPanels
        && currentPanels.SequenceEqual(_reviewedPanels)
        && latestDraft.MessageId == _draftId && ChatCharacterReferencePolicy.IsOwnedBy(live, latestDraft)
        && ReferenceEquals(pin, livePin) && attachmentId == pinAttachmentId && digest == pinDigest
        && latestDraft.CharacterStoryLifecycleParentId == pinAttachmentId && latestDraft.CharacterReferenceDigest == pinDigest;

    internal ComicDiscussionMode? RebindAfterSavedRevision(Conversation live, ChatMessage revision, ChatMessage? livePin,
        string? attachmentId, string? digest) =>
        Matches(live, draftMessage, livePin, attachmentId, digest)
        && LocalStoryboardRenderArchive.IsCanonicalId(_draftId)
        && revision.MessageId != _draftId && LocalStoryboardRenderArchive.IsCanonicalId(revision.MessageId)
        && revision.Role == "assistant" && revision.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && live.Messages.Count > 0 && ReferenceEquals(live.Messages[^1], revision) && live.Messages.Contains(draftMessage)
        && revision.CharacterStoryPromptEditId == _draftId && ChatCharacterReferencePolicy.IsOwnedBy(live, revision)
        && revision.CharacterStoryLifecycleParentId == pinAttachmentId && revision.CharacterReferenceDigest == pinDigest
        && revision.ComicStory is { } updated && ComicDraftRevisionShape.Matches(draft, updated, revision.ComicStoryBatchFields)
        ? new(live, revision, updated, livePin, attachmentId, digest) : null;

    internal ComicStoryDiscussionTurn[] Recent() => _recent.ToArray();

    internal ComicStoryDiscussionTurn[]? RecentForPanel(int number) =>
        IsReviewedPanel(number) && _panelRecent.TryGetValue(number, out var turns) ? turns.ToArray() : null;

    internal void Remember(string question, string reply, int? panelNumber = null)
    {
        if (!ComicStoryDraft.ValidLine(question, ComicStoryDraft.MaximumQuestionLength)
            || !ComicStoryDraft.ValidLine(reply, ComicStoryDraft.MaximumDiscussionReplyLength)) return;
        List<ComicStoryDiscussionTurn> turns = _recent;
        if (panelNumber is int number)
        {
            if (!IsReviewedPanel(number)) return;
            if (!_panelRecent.TryGetValue(number, out var panelTurns))
                _panelRecent.Add(number, panelTurns = []);
            turns = panelTurns;
        }
        if (turns.Count == ComicStoryDraft.MaximumDiscussionTurns) turns.RemoveAt(0);
        turns.Add(new(question, reply));
    }

    private bool IsReviewedPanel(int number) => _reviewedPanels is { } panels
        && number >= 1 && number <= ComicStoryDraft.MaximumPanels && number <= panels.Length
        && panels[number - 1] is { } panel && panel.Number == number;

}

internal static class ComicSavedPanelReview
{
    internal static ComicStoryPanel? ReadCurrent(Conversation live, Conversation durable, ChatMessage liveMarker, int number) =>
        ReadExact(live, durable, liveMarker, number, null)?.First;

    internal static (ComicStoryPanel First, ComicStoryPanel Second)? ReadPair(Conversation live, Conversation durable,
        ChatMessage liveMarker, int first, int second) =>
        ReadExact(live, durable, liveMarker, first, second) is { Second: { } panel } result ? (result.First, panel) : null;

    internal sealed record StoryReading(string Title, string Narrative, string Continuity, string[] Captions);

    internal static StoryReading? ReadStory(Conversation live, Conversation durable, ChatMessage liveMarker) =>
        ReadExactDraft(live, durable, liveMarker) is { } draft
            ? new(draft.Title, draft.Narrative, draft.Continuity, draft.Panels.Select(panel => panel.Caption).ToArray())
            : null;

    internal sealed record StoryTextChange(ComicStoryTextField Field, string Previous, string Current);

    internal static StoryTextChange[]? CompareStoryText(Conversation live, Conversation durable, ChatMessage liveMarker)
    {
        if (ReadExactRevision(live, durable, liveMarker) is not { } exact) return null;
        var (current, previous) = exact;
        var changes = new List<StoryTextChange>(3);
        Add(ComicStoryTextField.Title, previous.Title, current.Title);
        Add(ComicStoryTextField.Narrative, previous.Narrative, current.Narrative);
        Add(ComicStoryTextField.Continuity, previous.Continuity, current.Continuity);
        return changes.ToArray();

        void Add(ComicStoryTextField field, string before, string after)
        {
            if (before != after) changes.Add(new(field, before, after));
        }
    }

    internal static ComicPreviousDraft.PanelTextComparison? ComparePreviousPanel(Conversation live,
        Conversation durable, ChatMessage liveMarker, int number) =>
        ReadExactRevision(live, durable, liveMarker) is { } exact
            ? ComicPreviousDraft.ComparePanelText(exact.Current, exact.Previous, number) : null;

    private static (ComicStoryDraft Current, ComicStoryDraft Previous)? ReadExactRevision(Conversation live,
        Conversation durable, ChatMessage liveMarker)
    {
        if (ReadExactDraft(live, durable, liveMarker) is not { } current
            || durable.Messages.LastOrDefault(row => row.MessageId == liveMarker.MessageId) is not { } saved
            || liveMarker.CharacterStoryPromptEditId != saved.CharacterStoryPromptEditId
            || liveMarker.ComicStoryBatchFields != saved.ComicStoryBatchFields
            || ComicPreviousDraft.ResolveMarker(live, liveMarker, requireUnchangedPinEvent: true) is not { } livePrior
            || ComicPreviousDraft.ResolveMarker(durable, saved, requireUnchangedPinEvent: true) is not { } savedPrior
            || !ComicStoryChat.MatchesRequestDraft(livePrior.ComicStory, savedPrior.ComicStory))
            return null;

        return (current, savedPrior.ComicStory!);
    }

    private static (ComicStoryPanel First, ComicStoryPanel? Second)? ReadExact(Conversation live,
        Conversation durable, ChatMessage liveMarker, int number, int? second)
    {
        if (number is < 1 or > ComicStoryDraft.MaximumPanels
            || (second.HasValue && (second == number || second < 1 || second > ComicStoryDraft.MaximumPanels))
            || ReadExactDraft(live, durable, liveMarker) is not { Panels: { } panels }
            || number > panels.Length || second > panels.Length)
            return null;

        var firstPanel = panels[number - 1];
        var secondPanel = second.HasValue ? panels[second.Value - 1] : null;
        return (firstPanel, secondPanel);
    }

    private static ComicStoryDraft? ReadExactDraft(Conversation live, Conversation durable, ChatMessage liveMarker)
    {
        if (live.IsIncognito || durable.IsIncognito || live.Id != durable.Id
            || !ReferenceEquals(liveMarker, Latest(live)) || Latest(durable) is not { } saved
            || !LocalStoryboardRenderArchive.IsCanonicalId(liveMarker.MessageId) || saved.MessageId != liveMarker.MessageId
            || !Unique(live, liveMarker.MessageId!) || !Unique(durable, saved.MessageId!)
            || saved.IsStreaming || saved.IsError || liveMarker.IsStreaming || liveMarker.IsError
            || saved.CharacterStoryLifecycleParentId != liveMarker.CharacterStoryLifecycleParentId
            || saved.CharacterReferenceDigest != liveMarker.CharacterReferenceDigest
            || saved.ComicStory is not { Panels: { } panels } draft || !draft.IsValid(panels.Length)
            || liveMarker.ComicStory is not { Panels: { } livePanels } liveDraft || !liveDraft.IsValid(livePanels.Length)
            || !ComicStoryChat.MatchesRequestDraft(liveDraft, draft))
            return null;
        return draft;

        static ChatMessage? Latest(Conversation owner) => owner.Messages.LastOrDefault(row =>
            row.Role == "assistant" && row.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
            && ChatCharacterReferencePolicy.IsOwnedBy(owner, row));
    }

    private static bool Unique(Conversation owner, string id) =>
        owner.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;
}

internal static class ComicPreviousDraft
{
    internal static ComicStoryDraft? Resolve(Conversation owner, ChatMessage current, bool requireUnchangedPinEvent = false) =>
        ResolveMarker(owner, current, requireUnchangedPinEvent)?.ComicStory is { } previous
            ? previous with { Panels = previous.Panels.ToArray() } : null;

    internal static ChatMessage? ResolveMarker(Conversation owner, ChatMessage current, bool requireUnchangedPinEvent)
    {
        if (owner.IsIncognito || current.IsStreaming || current.IsError || !IsOwnedDraft(owner, current)
            || current.MessageId is not { } currentId || !LocalStoryboardRenderArchive.IsCanonicalId(currentId)
            || current.CharacterStoryPromptEditId is not { } previousId || previousId == currentId
            || !LocalStoryboardRenderArchive.IsCanonicalId(previousId)
            || current.ComicStory is not { Panels: { } currentPanels } currentDraft || !currentDraft.IsValid(currentPanels.Length))
            return null;

        bool recordedSplit = ComicPanelSplit.HasSplitRequest(owner, current);
        requireUnchangedPinEvent |= recordedSplit;
        ChatMessage? prior = null;
        bool sawCurrent = false;
        int currentMatches = 0, previousMatches = 0;
        for (int i = owner.Messages.Count - 1; i >= 0; i--)
        {
            ChatMessage message = owner.Messages[i];
            if (string.Equals(message.MessageId, currentId, StringComparison.OrdinalIgnoreCase)) currentMatches++;
            if (string.Equals(message.MessageId, previousId, StringComparison.OrdinalIgnoreCase)) previousMatches++;
            if (requireUnchangedPinEvent && prior is null && message.Role == "user"
                && message.CharacterReferenceAction is ChatCharacterReferencePolicy.Pin or ChatCharacterReferencePolicy.Clear
                && ChatCharacterReferencePolicy.IsOwnedBy(owner, message))
                return null;
            if (!IsOwnedDraft(owner, message)) continue;
            if (!sawCurrent)
            {
                if (!ReferenceEquals(current, message)) return null;
                sawCurrent = true;
            }
            else if (prior is null) prior = message;
        }

        if (!sawCurrent || currentMatches != 1 || previousMatches != 1
            || prior is null || prior.IsStreaming || prior.IsError || prior.MessageId != previousId
            || prior.CharacterStoryLifecycleParentId != current.CharacterStoryLifecycleParentId
            || prior.CharacterReferenceDigest != current.CharacterReferenceDigest
            || prior.ComicStory is not { } previous
            || !(recordedSplit ? ComicPanelSplit.MatchesRecordedSplit(owner, prior, current)
                : ComicDraftRevisionShape.Matches(previous, currentDraft, current.ComicStoryBatchFields)))
            return null;

        return prior;
    }

    internal static ComicStoryDraft? RestoreOrdinaryFromSaved(Conversation saved, string draftId)
    {
        if (saved.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(draftId)) return null;
        var current = saved.Messages.LastOrDefault(message => IsOwnedDraft(saved, message));
        if (current?.MessageId != draftId || ComicPanelSplit.HasSplitRequest(saved, current)
            || current.Attachments.Count != 0
            || ResolveMarker(saved, current, requireUnchangedPinEvent: current.ComicStoryBatchFields is not null)
                is not { Attachments.Count: 0 } previous)
            return null;
        return ComicStoryChat.CaptureRequestDraft(previous.ComicStory);
    }

    internal static bool MatchesOrdinaryRestoreSuffix(Conversation live, Conversation saved, string draftId,
        string requestId, string revisionId)
    {
        if (RestoreOrdinaryFromSaved(saved, draftId) is not { } restored
            || !LocalStoryboardRenderArchive.IsCanonicalId(requestId) || !LocalStoryboardRenderArchive.IsCanonicalId(revisionId)
            || requestId == revisionId
            || live.Messages.Take(live.Messages.Count - 2).Any(message =>
                string.Equals(message.MessageId, requestId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(message.MessageId, revisionId, StringComparison.OrdinalIgnoreCase))
            || live.Messages is not { Count: >= 2 } messages
            || !LocalStoryboardRenderArchive.IsCanonicalId(draftId))
            return false;
        var current = saved.Messages.Last(message => IsOwnedDraft(saved, message));
        return messages[^2] is { Role: "user", IsError: false, IsStreaming: false, Attachments.Count: 0 } request
            && request.MessageId == requestId && request.CharacterReferenceOwnerId == saved.Id
            && request.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDiscussion
            && request.Content is "Restore previous comic draft text." or "Ripristina il testo della bozza precedente."
            && messages[^1] is { Role: "assistant", IsError: false, IsStreaming: false, Attachments.Count: 0 } revision
            && revision.MessageId == revisionId && revision.CharacterReferenceOwnerId == saved.Id
            && revision.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
            && revision.CharacterStoryPromptEditId == draftId
            && revision.CharacterStoryLifecycleParentId == current.CharacterStoryLifecycleParentId
            && revision.CharacterReferenceDigest == current.CharacterReferenceDigest
            && revision.ComicStoryBatchFields == current.ComicStoryBatchFields
            && ComicStoryChat.MatchesRequestDraft(revision.ComicStory, restored);
    }

    internal sealed record PanelTextComparison(ComicStoryPanel Previous, ComicStoryPanel Current);

    internal static PanelTextComparison? ComparePanelText(ComicStoryDraft? current, ComicStoryDraft? previous, int number)
    {
        if (current is not { Panels: { } latest } || previous is not { Panels: { } prior }
            || latest.Length != prior.Length || number < 1 || number > latest.Length
            || !current.IsValid(latest.Length) || !previous.IsValid(prior.Length)
            || current.Title != previous.Title || current.Narrative != previous.Narrative
            || current.Continuity != previous.Continuity) return null;

        // A single changed slot is the only supported editorial shape here.
        // Do not guess panel identity after moves, insertion, removal, or swaps.
        for (int i = 0; i < latest.Length; i++)
            if (i != number - 1 && latest[i] != prior[i]) return null;

        return latest[number - 1] == prior[number - 1] ? null : new(prior[number - 1], latest[number - 1]);
    }

    internal static ComicStoryDraft? RestorePanelField(ComicStoryDraft? current, ComicStoryDraft? previous,
        int number, ComicPanelField field)
    {
        if (field is not (ComicPanelField.Caption or ComicPanelField.ImagePrompt)
            || ComparePanelText(current, previous, number) is not { Previous: { } old }) return null;
        return current!.EditPanel(number, field, field == ComicPanelField.Caption ? old.Caption : old.ImagePrompt);
    }

    private static bool IsOwnedDraft(Conversation owner, ChatMessage candidate) =>
        candidate.Role == "assistant" && candidate.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && ChatCharacterReferencePolicy.IsOwnedBy(owner, candidate);
}

internal static class ComicDraftRevisionShape
{
    internal static bool Matches(ComicStoryDraft former, ComicStoryDraft latter, int? reviewedBatchFields = null)
    {
        if (!former.IsValid(former.Panels?.Length ?? 0) || !latter.IsValid(latter.Panels?.Length ?? 0)) return false;
        var before = former.Panels!;
        var after = latter.Panels!;
        int fields = ComicStoryTextChanges.Mask(former.Title != latter.Title,
            former.Narrative != latter.Narrative, former.Continuity != latter.Continuity);
        // Multi-field history is eligible only if it records the exact original
        // text-only review (or its inverse), never a guessed multi-edit.
        if (reviewedBatchFields is int reviewed)
            return ComicStoryTextChanges.IsBatchMask(reviewed) && fields == reviewed && before.SequenceEqual(after);
        if (fields != 0)
            return !ComicStoryTextChanges.IsBatchMask(fields) && before.SequenceEqual(after);

        int difference = before.Length - after.Length;
        if (difference != 0)
        {
            if (Math.Abs(difference) != 1) return false;
            ComicStoryDraft longer = difference == 1 ? former : latter, shorter = difference == 1 ? latter : former;
            // Accept both a single insertion/removal and its inverse when restoring.
            return Enumerable.Range(1, longer.Panels.Length).Any(number =>
                longer.RemovePanel(number) is { } reduced && reduced.Panels.SequenceEqual(shorter.Panels));
        }

        int[] changed = Enumerable.Range(0, before.Length).Where(i => before[i] != after[i]).ToArray();
        if (changed.Length <= 1) return changed.Length == 1; // One caption, one prompt, or both in the same panel.
        if (changed.Length == 2)
        {
            int first = changed[0] + 1, second = changed[1] + 1;
            if (former.SwapPanels(first, second)?.Panels.SequenceEqual(after) == true
                || former.SwapPanelImagePrompts(first, second)?.Panels.SequenceEqual(after) == true)
                return true;
        }

        // Every image prompt is distinct. A single move changes a contiguous run whose endpoints
        // are exactly the moving panel's old and new positions. Do not accept arbitrary permutations.
        int left = changed[0] + 1, right = changed[^1] + 1;
        return former.MovePanel(left, right)?.Panels.SequenceEqual(after) == true
            || former.MovePanel(right, left)?.Panels.SequenceEqual(after) == true;
    }
}


// A saved receipt describes one exact text operation. Neither a preceding receipt
// nor today's route may fill an absent receipt on a manual or restored draft.
internal sealed record ComicDraftRouteReview(ChatModelRouteInfo Current, ChatModelRouteInfo? Previous)
{
    internal static ComicDraftRouteReview? FromSaved(Conversation saved, ChatMessage marker)
    {
        if (saved.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(marker.MessageId)
            || saved.Messages.Count(message => message.MessageId == marker.MessageId) != 1
            || !ReferenceEquals(marker, saved.Messages.LastOrDefault(message => message.Role == "assistant"
                && message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
                && ChatCharacterReferencePolicy.IsOwnedBy(saved, message)))
            || marker.IsStreaming || marker.IsError
            || marker.ComicStory is not { Panels: { } panels } draft || !draft.IsValid(panels.Length)) return null;

        var prior = ComicPreviousDraft.ResolveMarker(saved, marker, requireUnchangedPinEvent: true);
        return new(Project(marker), prior is { IsStreaming: false, IsError: false } ? Project(prior) : null);

        static ChatModelRouteInfo Project(ChatMessage reply) => ChatModelRouteInfo.FromComicReply(
            reply.ModelId, reply.Locality == "local", reply.ComicTextRuntimeBackend, reply.ComicTextRoles, reply.ComicTextSelection);
    }
}


internal static class ComicCaptionInsertion
{
    internal static bool MatchesSuffix(Conversation candidate, Conversation durable, string draftId, int source, int after,
        string? imagePrompt, string requestId, string revisionId, bool keepSourcePrompt = false) =>
        !candidate.IsIncognito && candidate.Id == durable.Id
        && LocalStoryboardRenderArchive.IsCanonicalId(requestId) && LocalStoryboardRenderArchive.IsCanonicalId(revisionId)
        && requestId != revisionId && requestId != draftId && revisionId != draftId
        && FromSaved(durable, draftId, source, after, imagePrompt, keepSourcePrompt) is { } updated
        && candidate.Messages is { Count: >= 2 } messages
        && messages.Count(message => message.MessageId == requestId) == 1
        && messages.Count(message => message.MessageId == revisionId) == 1
        && messages[^2] is { Role: "user", IsStreaming: false, IsError: false, Attachments: { Count: 0 } } request && request.MessageId == requestId
        && request.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDiscussion
        && ChatCharacterReferencePolicy.IsOwnedBy(candidate, request)
        && messages[^1] is { Role: "assistant", IsStreaming: false, IsError: false, Attachments: { Count: 0 } } revision && revision.MessageId == revisionId
        && revision.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && revision.CharacterStoryPromptEditId == draftId && ChatCharacterReferencePolicy.IsOwnedBy(candidate, revision)
        && revision.CharacterStoryLifecycleParentId == durable.Messages.Single(message => message.MessageId == draftId).CharacterStoryLifecycleParentId
        && revision.CharacterReferenceDigest == durable.Messages.Single(message => message.MessageId == draftId).CharacterReferenceDigest
        && ComicStoryChat.MatchesRequestDraft(revision.ComicStory, updated);

    internal static ComicStoryDraft? FromSaved(Conversation saved, string markerId, int source, int after, string? imagePrompt,
        bool keepSourcePrompt = false)
    {
        if (saved.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(markerId)
            || saved.Messages.Count(message => message.MessageId == markerId) != 1
            || saved.Messages.LastOrDefault(message => message.Role == "assistant"
                && message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
                && ChatCharacterReferencePolicy.IsOwnedBy(saved, message)) is not { IsStreaming: false, IsError: false } marker
            || marker.MessageId != markerId)
            return null;
        return Prepare(marker.ComicStory, source, after, imagePrompt, keepSourcePrompt);
    }

    internal static ComicStoryDraft? Prepare(ComicStoryDraft? draft, int source, int after, string? imagePrompt, bool keepSourcePrompt)
    {
        if (!keepSourcePrompt) return draft?.InsertAfterWithCopiedCaption(source, after, imagePrompt);
        if (draft?.Panels is not { } panels || !draft.IsValid(panels.Length) || source < 1 || source > panels.Length
            || !ComicStoryDraft.ValidLine(imagePrompt, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt))
            || imagePrompt!.IndexOfAny(['\u2028', '\u2029']) >= 0) return null;
        // Preserve the source prompt verbatim; only an explicit, visible change
        // can make a distinct panel. Existing length and uniqueness rules still apply.
        return draft.InsertAfterWithCopiedCaption(source, after, panels[source - 1].ImagePrompt + "; " + imagePrompt);
    }
}

internal static class ComicVisualReuse
{
    internal static bool ValidDirection(string? value) =>
        ComicStoryDraft.ValidLine(value, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt))
        && value!.IndexOfAny(['\u2028', '\u2029']) < 0 && value.Any(char.IsLetterOrDigit);

    internal static ComicStoryDraft? Prepare(ComicStoryDraft? draft, int source, int destination, string? direction)
    {
        if (draft?.Panels is not { } panels || !draft.IsValid(panels.Length)
            || source < 1 || source > panels.Length || destination < 1 || destination > panels.Length
            || source == destination || !ValidDirection(direction)) return null;
        string sourcePrompt = panels[source - 1].ImagePrompt;
        if (string.Equals(sourcePrompt, direction, StringComparison.OrdinalIgnoreCase)) return null;
        // Keep the source text verbatim. The user must supply the new direction,
        // and the normal panel length/uniqueness rules still govern the result.
        return draft.EditPanel(destination, ComicPanelField.ImagePrompt, sourcePrompt + "; " + direction);
    }

    private static bool Unique(Conversation owner, string id) =>
        owner.Messages.Count(message => string.Equals(message.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;

    private static ChatMessage? ExactPredecessor(Conversation saved, string id) =>
        !saved.IsIncognito && LocalStoryboardRenderArchive.IsCanonicalId(id) && Unique(saved, id)
        && saved.Messages.LastOrDefault(message => message.Role == "assistant"
            && message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
            && ChatCharacterReferencePolicy.IsOwnedBy(saved, message)) is { IsStreaming: false, IsError: false } marker
        && marker.MessageId == id ? marker : null;

    internal static ComicStoryDraft? FromSaved(Conversation saved, string id, int source, int destination, string direction) =>
        Prepare(ExactPredecessor(saved, id)?.ComicStory, source, destination, direction);

    internal static bool MatchesSuffix(Conversation candidate, Conversation durable, string draftId,
        int source, int destination, string direction, string requestId, string revisionId)
    {
        if (candidate.IsIncognito || candidate.Id != durable.Id || ExactPredecessor(durable, draftId) is not { } prior
            || !LocalStoryboardRenderArchive.IsCanonicalId(requestId) || !LocalStoryboardRenderArchive.IsCanonicalId(revisionId)
            || requestId == revisionId || requestId == draftId || revisionId == draftId
            || !Unique(candidate, requestId) || !Unique(candidate, revisionId) || candidate.Messages is not { Count: >= 2 } rows
            || rows[^2] is not { Role: "user", IsStreaming: false, IsError: false, Attachments.Count: 0 } request
            || request.MessageId != requestId || request.CharacterReferenceAction != ChatCharacterReferencePolicy.StoryComicDiscussion
            || !ChatCharacterReferencePolicy.IsOwnedBy(candidate, request)
            || rows[^1] is not { Role: "assistant", IsStreaming: false, IsError: false, Attachments.Count: 0 } revision
            || revision.MessageId != revisionId || revision.CharacterReferenceAction != ChatCharacterReferencePolicy.StoryComicDraft
            || revision.CharacterStoryPromptEditId != draftId || !ChatCharacterReferencePolicy.IsOwnedBy(candidate, revision)
            || revision.CharacterStoryLifecycleParentId != prior.CharacterStoryLifecycleParentId
            || revision.CharacterReferenceDigest != prior.CharacterReferenceDigest || revision.ComicStoryBatchFields is not null
            || revision.ComicStory is not { Panels: { } panels } draft || !draft.IsValid(panels.Length))
            return false;
        return ComicStoryChat.MatchesRequestDraft(draft, Prepare(prior.ComicStory, source, destination, direction));
    }
}

internal static class ComicEndingReplacement
{
    internal static ComicStoryDraft? Prepare(ComicStoryDraft? draft, string ending) =>
        ComicStoryDraft.ValidReplacementEnding(ending) ? draft?.RewriteEnding(ending) : null;

    private static bool Unique(Conversation owner, string id) =>
        owner.Messages.Count(message => string.Equals(message.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;

    private static ChatMessage? ExactPredecessor(Conversation saved, string id) =>
        !saved.IsIncognito && LocalStoryboardRenderArchive.IsCanonicalId(id) && Unique(saved, id)
        && saved.Messages.LastOrDefault(message => message.Role == "assistant"
            && message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
            && ChatCharacterReferencePolicy.IsOwnedBy(saved, message)) is { IsStreaming: false, IsError: false } marker
        && marker.MessageId == id ? marker : null;

    internal static ComicStoryDraft? FromSaved(Conversation saved, string id, string ending) =>
        Prepare(ExactPredecessor(saved, id)?.ComicStory, ending);

    internal static bool MatchesSuffix(Conversation candidate, Conversation durable, string draftId,
        string ending, string requestId, string revisionId)
    {
        if (candidate.IsIncognito || candidate.Id != durable.Id || ExactPredecessor(durable, draftId) is not { } prior
            || !LocalStoryboardRenderArchive.IsCanonicalId(requestId) || !LocalStoryboardRenderArchive.IsCanonicalId(revisionId)
            || requestId == revisionId || requestId == draftId || revisionId == draftId
            || !Unique(candidate, requestId) || !Unique(candidate, revisionId) || candidate.Messages is not { Count: >= 2 } rows
            || rows[^2] is not { Role: "user", IsStreaming: false, IsError: false, Attachments.Count: 0 } request
            || request.MessageId != requestId || request.CharacterReferenceAction != ChatCharacterReferencePolicy.StoryComicDiscussion
            || (request.Content != ComicStoryChat.ReplaceEndingEnglish + ": " + ending
                && request.Content != ComicStoryChat.ReplaceEndingItalian + ": " + ending)
            || !ChatCharacterReferencePolicy.IsOwnedBy(candidate, request)
            || rows[^1] is not { Role: "assistant", IsStreaming: false, IsError: false, Attachments.Count: 0 } revision
            || revision.MessageId != revisionId || revision.CharacterReferenceAction != ChatCharacterReferencePolicy.StoryComicDraft
            || revision.CharacterStoryPromptEditId != draftId || !ChatCharacterReferencePolicy.IsOwnedBy(candidate, revision)
            || revision.CharacterStoryLifecycleParentId != prior.CharacterStoryLifecycleParentId
            || revision.CharacterReferenceDigest != prior.CharacterReferenceDigest || revision.ComicStoryBatchFields is not null
            || revision.ComicStory is not { Panels: { } panels } draft || !draft.IsValid(panels.Length))
            return false;
        return ComicStoryChat.MatchesRequestDraft(draft, Prepare(prior.ComicStory, ending));
    }
}
