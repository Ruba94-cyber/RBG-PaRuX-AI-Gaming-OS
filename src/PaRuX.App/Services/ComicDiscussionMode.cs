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

    internal ComicStoryDiscussionTurn[] Recent() => _recent.ToArray();

    internal void Remember(string question, string reply)
    {
        if (!ComicStoryDraft.ValidLine(question, ComicStoryDraft.MaximumQuestionLength)
            || !ComicStoryDraft.ValidLine(reply, ComicStoryDraft.MaximumDiscussionReplyLength)) return;
        if (_recent.Count == ComicStoryDraft.MaximumDiscussionTurns) _recent.RemoveAt(0);
        _recent.Add(new(question, reply));
    }
}
