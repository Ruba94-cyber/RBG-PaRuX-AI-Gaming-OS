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
    private readonly List<ComicStoryDiscussionTurn> _recent = [];

    internal bool Matches(Conversation live, ChatMessage? latestDraft, ChatMessage? livePin, string? attachmentId, string? digest) =>
        ReferenceEquals(owner, live) && owner.Id == _ownerId && !live.IsIncognito
        && latestDraft is not null && ReferenceEquals(draftMessage, latestDraft) && ReferenceEquals(draft, latestDraft.ComicStory)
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
        && revision.ComicStory is { } updated && updated.IsValid(draft.Panels.Length)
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
            || prior.ComicStory is not { } previous || !previous.IsValid(currentPanels.Length)
            || previous.Title != currentDraft.Title || previous.Continuity != currentDraft.Continuity
            || (previous.Narrative == currentDraft.Narrative && previous.Panels.SequenceEqual(currentPanels)))
            return null;

        return previous with { Panels = previous.Panels.ToArray() };
    }

    private static bool IsOwnedDraft(Conversation owner, ChatMessage candidate) =>
        candidate.Role == "assistant" && candidate.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft
        && ChatCharacterReferencePolicy.IsOwnedBy(owner, candidate);
}
