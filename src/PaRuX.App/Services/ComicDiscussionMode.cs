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
        && revision.ComicStory is { } updated && ComicDraftRevisionShape.Matches(draft, updated)
        ? new(live, revision, updated, livePin, attachmentId, digest) : null;

    internal ComicStoryDiscussionTurn[] Recent() => _recent.ToArray();

    internal void Remember(string question, string reply)
    {
        if (!ComicStoryDraft.ValidLine(question, ComicStoryDraft.MaximumQuestionLength)
            || !ComicStoryDraft.ValidLine(reply, ComicStoryDraft.MaximumDiscussionReplyLength)) return;
        if (_recent.Count == ComicStoryDraft.MaximumDiscussionTurns) _recent.RemoveAt(0);
        _recent.Add(new(question, reply));
    }
}

internal static class ComicPreviousDraft
{
    internal static ComicStoryDraft? Resolve(Conversation owner, ChatMessage current)
    {
        if (owner.IsIncognito || !IsOwnedDraft(owner, current)
            || current.MessageId is not { } currentId || !LocalStoryboardRenderArchive.IsCanonicalId(currentId)
            || current.CharacterStoryPromptEditId is not { } previousId || previousId == currentId
            || !LocalStoryboardRenderArchive.IsCanonicalId(previousId)
            || current.ComicStory is not { Panels: { } currentPanels } currentDraft || !currentDraft.IsValid(currentPanels.Length))
            return null;

        ChatMessage? prior = null;
        bool sawCurrent = false;
        int currentMatches = 0, previousMatches = 0;
        for (int i = owner.Messages.Count - 1; i >= 0; i--)
        {
            ChatMessage message = owner.Messages[i];
            if (message.MessageId == currentId) currentMatches++;
            if (message.MessageId == previousId) previousMatches++;
            if (!IsOwnedDraft(owner, message)) continue;
            if (!sawCurrent)
            {
                if (!ReferenceEquals(current, message)) return null;
                sawCurrent = true;
            }
            else if (prior is null) prior = message;
        }

        if (!sawCurrent || currentMatches != 1 || previousMatches != 1
            || prior is null || prior.MessageId != previousId
            || prior.CharacterStoryLifecycleParentId != current.CharacterStoryLifecycleParentId
            || prior.CharacterReferenceDigest != current.CharacterReferenceDigest
            || prior.ComicStory is not { } previous || !ComicDraftRevisionShape.Matches(previous, currentDraft)
            || !CanRestoreChange(previous, currentDraft))
            return null;

        return previous with { Panels = previous.Panels.ToArray() };
    }

    private static bool CanRestoreChange(ComicStoryDraft previous, ComicStoryDraft current)
    {
        bool titleChanged = previous.Title != current.Title;
        bool continuityChanged = previous.Continuity != current.Continuity;
        bool contentChanged = previous.Narrative != current.Narrative || !previous.Panels.SequenceEqual(current.Panels);
        if (!titleChanged && !continuityChanged) return contentChanged;

        // A metadata-only edit can be reversed through its exact stored parent.
        // Mixing metadata and other fields does not match the shipped edit operations.
        return !contentChanged && titleChanged != continuityChanged;
    }

    private static bool IsOwnedDraft(Conversation owner, ChatMessage candidate) =>
        candidate.Role == "assistant" && candidate.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && ChatCharacterReferencePolicy.IsOwnedBy(owner, candidate);
}

internal static class ComicDraftRevisionShape
{
    internal static bool Matches(ComicStoryDraft former, ComicStoryDraft latter)
    {
        if (!former.IsValid(former.Panels?.Length ?? 0) || !latter.IsValid(latter.Panels?.Length ?? 0)) return false;
        int difference = former.Panels!.Length - latter.Panels!.Length;
        if (difference == 0) return true;
        if (Math.Abs(difference) != 1 || former.Title != latter.Title || former.Narrative != latter.Narrative
            || former.Continuity != latter.Continuity) return false;
        ComicStoryDraft longer = difference == 1 ? former : latter, shorter = difference == 1 ? latter : former;
        // A count change is only an exact single deletion or the inverse when restoring the prior draft.
        return Enumerable.Range(1, longer.Panels.Length).Any(number =>
            longer.RemovePanel(number) is { } reduced && reduced.Panels.SequenceEqual(shorter.Panels));
    }
}
