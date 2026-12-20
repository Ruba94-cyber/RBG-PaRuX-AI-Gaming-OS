using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>Unpinned text-only batch preview. This witness authorizes no write, model or media action.</summary>
internal sealed class TextComicBatchSelection
{
    private sealed record Revision(string Id, string? ParentId, ComicStoryDraft Draft);
    private readonly Revision[] _lineage;
    private readonly Storyboard _board;
    private readonly int _messageCount;
    private readonly string _ownerId;
    private readonly HashSet<string> _historyIds;

    private TextComicBatchSelection(Conversation owner, Storyboard board, Revision[] lineage,
        ComicStoryboardBridge.BatchAppendReview review)
    {
        _ownerId = owner.Id;
        _messageCount = owner.Messages.Count;
        _historyIds = owner.Messages.Select(row => row.MessageId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        _board = board with { Scenes = Array.AsReadOnly(board.Scenes.ToArray()) };
        _lineage = lineage;
        Review = review;
    }

    internal string ScopeId => _board.ScopeId!;
    internal string? ActivationId => _board.ReopenedById;
    internal string ComicRevisionId => _lineage[0].Id;
    internal ComicStoryboardBridge.BatchAppendReview Review { get; }

    internal static IReadOnlyList<ComicStoryPanel>? PreviewPanels(Conversation owner, ComicStoryboardBridge.PanelRange range)
    {
        if (!TryObserve(owner, out var board, out var lineage) || !range.Fits(lineage[0].Draft, board))
            return null;
        ComicStoryPanel[] selections = range.Ordinals().Select(number => lineage[0].Draft.Panels[number - 1]).ToArray();
        // Check that the existing image text can be represented verbatim before offering review.
        return selections.All(panel => ExactStoryboardSceneFields("pending", "Title", panel.ImagePrompt, "Motion") is not null)
            ? Array.AsReadOnly(selections) : null;
    }

    internal static TextComicBatchSelection? Prepare(Conversation owner, ComicStoryboardBridge.PanelRange range,
        IReadOnlyList<(string Title, string Motion)> inputs)
    {
        if (!TryObserve(owner, out var board, out var lineage)
            || ComicStoryboardBridge.SelectBatchAppend(lineage[0].Draft, board, range, inputs) is not { } review)
            return null;
        return new(owner, board, lineage, review);
    }

    /// <summary>Re-observe against either the active conversation or the durable predecessor under its write reservation.</summary>
    internal bool MatchesPredecessor(Conversation owner)
    {
        if (owner.Id != _ownerId || owner.Messages.Count != _messageCount
            || !TryObserve(owner, out var board, out var lineage) || !ComicStoryboardBridge.MatchesBoard(_board, board)
            || _board.UndoRemoval != board.UndoRemoval || _board.UndoMove != board.UndoMove
            || _board.UndoPromptEdit != board.UndoPromptEdit || _lineage.Length != lineage.Length)
            return false;
        for (int i = 0; i < _lineage.Length; i++)
        {
            Revision before = _lineage[i], now = lineage[i];
            if (before.Id != now.Id || before.ParentId != now.ParentId || before.Draft.Title != now.Draft.Title
                || before.Draft.Narrative != now.Draft.Narrative || before.Draft.Continuity != now.Draft.Continuity
                || !before.Draft.Panels.SequenceEqual(now.Draft.Panels)) return false;
        }
        return true;
    }

    /// <summary>Exact immutable expectation for a future one-checkpoint batch. This does not save it.</summary>
    internal IReadOnlyList<Scene>? ExpectedScenes(IReadOnlyList<string> ids)
    {
        if (ids.Count != Review.Entries.Count || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count
            || ids.Any(id => !LocalStoryboardRenderArchive.IsCanonicalId(id) || _historyIds.Contains(id)))
            return null;
        return Array.AsReadOnly(ComicStoryboardBridge.ExpectedAfterBatchAppend(_board, Review, ids).Scenes.ToArray());
    }

    private static bool TryObserve(Conversation owner, out Storyboard board, out Revision[] lineage)
    {
        board = null!;
        lineage = [];
        if (owner.IsIncognito || owner.Messages.Count is 0 or > 20_000 || HasActiveStoryJobs(owner)
            || CurrentComicPin(owner) is not null || ReadStoryboard(owner) is not null
            || PrepareStoryboardReopen(owner) is not null || ReadTextStoryboard(owner).Active is not { } plan
            || !LocalStoryboardRenderArchive.IsCanonicalId(plan.ScopeId))
            return false;

        var locations = new Dictionary<string, int>(StringComparer.Ordinal);
        int lastComic = -1;
        for (int i = 0; i < owner.Messages.Count; i++)
        {
            ChatMessage entry = owner.Messages[i];
            if (entry.MessageId is { Length: 32 } id && !locations.TryAdd(id, i)) locations[id] = -1;
            if (entry.Role == "assistant" && entry.CharacterReferenceAction == StoryComicDraft && IsOwnedBy(owner, entry))
                lastComic = i; // Never substitute an older draft when this one is ambiguous or bound to a reference.
        }

        int Index(string? id) => id is not null && locations.TryGetValue(id, out int position) ? position : -1;
        int startIndex = Index(plan.ScopeId);
        if (startIndex < 0 || !IsUnpinnedMarker(owner.Messages[startIndex], "user", StoryTextStart)) return false;
        if (plan.ReopenedById is not null)
        {
            int reopenedIndex = Index(plan.ReopenedById);
            if (reopenedIndex <= startIndex || !IsUnpinnedMarker(owner.Messages[reopenedIndex], "user", StoryReopen)
                || owner.Messages[reopenedIndex].CharacterStoryScopeId != plan.ScopeId) return false;
        }

        bool IsUnpinnedMarker(ChatMessage row, string role, string action) =>
            row.Role == role && row.CharacterReferenceAction == action && row.CharacterReferenceOwnerId == owner.Id
            && row.CharacterReferenceDigest is null && row.Attachments is { Count: 0 };

        var revisions = new List<Revision>();
        for (int index = lastComic; index >= 0 && revisions.Count < 128;)
        {
            ChatMessage entry = owner.Messages[index];
            if (!LocalStoryboardRenderArchive.IsCanonicalId(entry.MessageId) || Index(entry.MessageId) != index
                || !IsUnpinnedMarker(entry, "assistant", StoryComicDraft) || entry.CharacterStoryLifecycleParentId is not null
                || entry.CharacterStoryScopeId is not null || entry.CharacterStorySceneId is not null
                || entry.ComicStory is not { Panels: { } panels } draft || !draft.IsValid(panels.Length))
                return false;
            revisions.Add(new(entry.MessageId!, entry.CharacterStoryPromptEditId, draft with { Panels = panels.ToArray() }));
            if (entry.CharacterStoryPromptEditId is not { } parent)
            {
                board = plan;
                lineage = revisions.ToArray();
                return true;
            }
            int parentIndex = Index(parent);
            if (!LocalStoryboardRenderArchive.IsCanonicalId(parent) || parentIndex < 0 || parentIndex >= index) return false;
            index = parentIndex;
        }
        return false;
    }
}
