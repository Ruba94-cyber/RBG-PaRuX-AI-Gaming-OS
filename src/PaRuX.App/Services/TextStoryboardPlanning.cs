using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>Text-only storyboard changes over ordinary Chat's existing scoped history records.</summary>
internal static class TextStoryboardPlanning
{
    internal sealed record Mutation(Storyboard? Before, ClosedStoryboard? ClosedBefore,
        ChatMessage Marker, Storyboard? After, ClosedStoryboard? ClosedAfter);

    internal sealed record WholeOrder(Storyboard Before, Scene[] After, int[] Inverse);
    internal sealed record WholeOrderRows(ChatMessage[] Markers, Storyboard After);

    internal static WholeOrder? ReviewWholeOrder(Conversation owner, Storyboard board, StoryCommand command)
    {
        if (command.Operation != TextStoryboardPermutation || !TryTextStoryboardPermutation(command.Text, out int[] order)
            || order.Length != board.Scenes.Count || !WholeOrderPredecessor(owner, board)) return null;
        Scene[] after = order.Select(n => board.Scenes[n - 1]).ToArray();
        if (after.SequenceEqual(board.Scenes)) return null;
        int[] inverse = new int[order.Length];
        for (int i = 0; i < order.Length; i++) inverse[order[i] - 1] = i + 1;
        return new(board, after, inverse);
    }

    internal static bool WholeOrderPredecessor(Conversation owner, Storyboard board) =>
        !owner.IsIncognito && (owner.Branches?.Count ?? 0) == 0 && !HasActiveStoryJobs(owner)
        && LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
        && (board.ReopenedById is null || LocalStoryboardRenderArchive.IsCanonicalId(board.ReopenedById))
        && board.Scenes.Count is >= 2 and <= MaximumScenes
        && board.Scenes.Select(scene => scene.Id).Distinct(StringComparer.Ordinal).Count() == board.Scenes.Count
        && board.Scenes.All(scene => LocalStoryboardRenderArchive.IsCanonicalId(scene.Id)
            && LocalStoryboardRenderArchive.IsCanonicalId(scene.RevisionId))
        && CurrentComicPin(owner) is null && ReadStoryboard(owner) is null && PrepareStoryboardReopen(owner) is null
        && ReadTextStoryboard(owner) is { Active: { } active, Closed: null } && Same(board, active);

    // All rows are ordinary legacy moves. A single enclosing HistoryStore transaction
    // publishes them together; old readers still replay the exact same scene projection.
    internal static WholeOrderRows? StageWholeOrder(Conversation staging, WholeOrder review, IReadOnlyList<string> markerIds)
    {
        if (!WholeOrderPredecessor(staging, review.Before) || markerIds.Count != review.After.Length - 1
            || markerIds.Any(id => !LocalStoryboardRenderArchive.IsCanonicalId(id))
            || markerIds.Distinct(StringComparer.Ordinal).Count() != markerIds.Count
            || staging.Messages.Any(row => row.MessageId is { } used && markerIds.Contains(used, StringComparer.Ordinal))
            || review.After.Length != review.Before.Scenes.Count || !review.Before.Scenes.All(review.After.Contains)
            || review.After.Distinct().Count() != review.Before.Scenes.Count)
            return null;
        var working = review.Before.Scenes.ToList();
        var rows = new List<ChatMessage>();
        Storyboard current = review.Before;
        for (int i = 0; i < working.Count - 1; i++)
        {
            int from = working.IndexOf(review.After[i]);
            if (from < i) return null;
            if (from == i) continue;
            if (Prepare(staging, new("move", string.Empty, from + 1, i + 1), markerIds[rows.Count]) is not { After: { } after } step
                || !Same(current, step.Before)) return null;
            Scene item = working[from];
            working.RemoveAt(from);
            working.Insert(i, item);
            if (!working.SequenceEqual(after.Scenes)) return null;
            rows.Add(step.Marker);
            staging.Messages.Add(step.Marker);
            current = after;
        }
        return rows.Count > 0 && current.Scenes.SequenceEqual(review.After)
            && current.Title == review.Before.Title && current.ScopeId == review.Before.ScopeId
            && current.ReopenedById == review.Before.ReopenedById
            && current.UndoRemoval is null && current.UndoPromptEdit is null
            ? new(rows.ToArray(), current) : null;
    }

    internal static bool IsFieldEdit(string operation) => operation is "rename-scene" or "edit-still" or "edit-motion"
        or NamedSceneTitleEdit or NamedSceneStillEdit or NamedSceneMotionEdit or NamedSceneEdit;

    private static StoryCommand? BindFieldEdit(Storyboard board, StoryCommand command)
    {
        int position = command.Number;
        if (command.Operation is NamedSceneTitleEdit or NamedSceneStillEdit or NamedSceneMotionEdit or NamedSceneEdit)
        {
            if (command.TargetTitle is not { } title || NamedSceneOrdinals(board, title) is not [int exact])
                return null;
            position = exact;
        }
        if (NumberedScene(board, position) is not { } current) return null;
        if (command.Operation == NamedSceneEdit)
            return command with { Operation = "edit", Number = position, TargetTitle = null };

        string titleText = current.Title, still = current.Still, motion = current.Motion;
        switch (command.Operation)
        {
            case "rename-scene": case NamedSceneTitleEdit: titleText = command.Text; break;
            case "edit-still": case NamedSceneStillEdit: still = command.Text; break;
            case "edit-motion": case NamedSceneMotionEdit: motion = command.Text; break;
            default: return null;
        }
        if ((titleText, still, motion) == (current.Title, current.Still, current.Motion)
            || ExactStoryboardSceneFields(current.Id, titleText, still, motion) is not { } fields)
            return null;
        return new("edit", fields, position);
    }

    internal static Mutation? Prepare(Conversation owner, StoryCommand command, string id)
    {
        if (owner.IsIncognito || HasActiveStoryJobs(owner) || !LocalStoryboardRenderArchive.IsCanonicalId(id)
            || owner.Messages.Any(row => row.MessageId == id)
            || ReadStoryboard(owner) is not null || PrepareStoryboardReopen(owner) is not null)
            return null;

        var (before, closed) = ReadTextStoryboard(owner);
        RelativeSceneMove? relativeMove = null;
        if (command.Operation is MoveStoryboardSceneBefore or MoveStoryboardSceneAfter or MoveNamedStoryboardSceneRelative)
        {
            if (before is null || BindStoryboardRelativeMove(before, command) is not { } move) return null;
            relativeMove = move;
            command = new("move", string.Empty, move.From, move.Destination);
        }
        if (command.Operation == SwapNamedStoryboardScenes)
        {
            if (before is null || BindNamedStoryboardSwap(before, command) is not { } pair) return null;
            command = new("swap", string.Empty, pair.First, pair.Second);
        }
        if (IsFieldEdit(command.Operation))
        {
            if (before is null || BindFieldEdit(before, command) is not { } change) return null;
            command = change;
        }
        string content = command.Text;
        string? scope = before?.ScopeId;
        string? scene = null, parent = null, removalId = null, moveId = null, promptEditId = null;
        StorySceneInsertionReceipt? insertion = null;
        StorySceneSwapReceipt? swap = null;
        string action;
        switch (command.Operation)
        {
            case TextStoryStartCommand when before is null && closed is null && IsStoryboardRenameTitle(content):
                action = StoryTextStart;
                break;
            case TextStoryRenameCommand when before is not null && IsStoryboardRenameTitle(content)
                && content != before.Title:
                action = StoryTextRename;
                parent = before.ReopenedById ?? before.ScopeId;
                break;
            case TextStoryReopenCommand when before is null && closed is not null:
                action = StoryReopen;
                scope = closed.ScopeId;
                parent = closed.CloseId;
                content = "reopen";
                break;
            case "plan-close" or "close" when before is not null:
                action = StoryClose;
                parent = before.ReopenedById ?? before.ScopeId;
                content = "close";
                break;
            case "scene" when before is { Scenes.Count: < MaximumScenes }:
                action = StoryScene;
                break;
            case "insert" when before is { Scenes.Count: < MaximumScenes }
                && NumberedScene(before, command.Number) is { } insertionAnchor:
                action = StoryInsert;
                scene = insertionAnchor.Id;
                parent = before.ReopenedById ?? scope;
                insertion = new(command.Number, insertionAnchor.RevisionId);
                break;
            case "duplicate" when before is { Scenes.Count: < MaximumScenes }
                && NumberedScene(before, command.Number) is { } source:
                // Start a new scene from the saved text, never from a media revision or receipt.
                content = string.Join('|', source.Title, source.Still, source.Motion);
                if (command.Destination == 0)
                    action = StoryScene;
                else if (NumberedScene(before, command.Destination) is { } anchor)
                {
                    action = StoryInsert;
                    scene = anchor.Id;
                    parent = before.ReopenedById ?? scope;
                    insertion = new(command.Destination, anchor.RevisionId);
                }
                else return null;
                break;
            case "edit" when before is not null && NumberedScene(before, command.Number) is { } editing:
                action = StoryEdit;
                scene = editing.Id;
                break;
            case "move" when before is not null && NumberedScene(before, command.Number) is { } moving
                && command.Destination >= 1 && command.Destination <= before.Scenes.Count && command.Number != command.Destination:
                action = StoryMove;
                scene = moving.Id;
                content = command.Destination.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "swap" when before is not null && NumberedScene(before, command.Number) is { } first
                && MakeSceneSwapReceipt(before, command.Number, command.Destination) is { } receipt:
                action = StoryMove;
                scene = first.Id;
                parent = before.ReopenedById ?? scope;
                swap = receipt;
                content = FormattableString.Invariant($"Swap storyboard scenes {command.Number} and {command.Destination}");
                break;
            case "undo-prompt-edit" or TextStoryUndoPromptCommand
                when before is { UndoPromptEdit: { } pending } && pending.Index >= 0
                    && pending.Index < before.Scenes.Count && before.Scenes[pending.Index] == pending.Edited:
                action = StoryTextUndoPromptEdit;
                scene = pending.Edited.Id;
                parent = before.ReopenedById ?? scope;
                promptEditId = pending.Edited.RevisionId;
                content = "undo-prompt-edit";
                break;
            case "undo-move" when before is { UndoMove: { } priorMove }:
                action = StoryUndoMove;
                scene = priorMove.Scene.Id;
                parent = before.ReopenedById ?? scope;
                moveId = priorMove.MoveId;
                content = "Undo the last storyboard move";
                break;
            case "remove" when before is not null && NumberedScene(before, command.Number) is { } removing:
                action = StoryRemove;
                scene = removing.Id;
                content = "remove";
                break;
            case "restore" when before is { UndoRemoval: { } removed, Scenes.Count: < MaximumScenes }:
                action = StoryRestore;
                scene = removed.Scene.Id;
                removalId = removed.RemovalId;
                content = "restore";
                break;
            default:
                return null;
        }

        var marker = new ChatMessage
        {
            MessageId = id, Role = "user", Content = content, CharacterReferenceAction = action,
            CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = scope,
            CharacterStorySceneId = scene, CharacterStoryLifecycleParentId = parent, CharacterStoryRemovalId = removalId,
            CharacterStoryInsertion = insertion, CharacterStorySwap = swap, CharacterStoryMoveId = moveId,
            CharacterStoryPromptEditId = promptEditId
        };
        var projected = new Conversation { Id = owner.Id, Messages = owner.Messages.Append(marker).ToList() };
        var (after, closedAfter) = ReadTextStoryboard(projected);
        if (Same(before, after) && closed == closedAfter) return null;
        if (relativeMove is not null && !MatchesRelativeMoveProjection(before!, after, relativeMove, id)) return null;
        if (command.Operation == TextStoryRenameCommand
            && (!Same(before! with { Title = content }, after) || after?.UndoPromptEdit != before!.UndoPromptEdit))
            return null;
        if (action == StoryTextUndoPromptEdit)
        {
            var pending = before!.UndoPromptEdit!;
            var restored = new Scene(pending.Previous.Id, id, pending.Previous.Title, pending.Previous.Still, pending.Previous.Motion);
            var expected = before.Scenes.Select((item, index) => index == pending.Index ? restored : item).ToArray();
            if (!Same(before with { Scenes = expected, UndoPromptEdit = null, UndoRemoval = null, UndoMove = null }, after))
                return null;
        }
        if (command.Operation == TextStoryStartCommand && (after?.ScopeId != id || after.Scenes.Count != 0))
            return null;
        if (command.Operation == "insert")
        {
            if (ParseScene(id, content) is not { } inserted) return null;
            var expected = before!.Scenes.ToList();
            expected.Insert(command.Number - 1, inserted);
            if (!Same(before with { Scenes = expected, UndoPromptEdit = null, UndoRemoval = null, UndoMove = null }, after))
                return null;
        }
        if ((command.Operation is "scene" or "duplicate") && (after is null || after.Scenes.Count != before!.Scenes.Count + 1))
            return null;
        return new(before, closed, marker, after, closedAfter);
    }

    internal static (int[] Matches, Scene? Scene)? InspectSavedSceneByTitle(Conversation owner,
        Conversation persisted, Storyboard reviewed, string title)
    {
        if (!IsExactSavedTextBoard(owner, persisted, reviewed)) return null;

        int[] matches = NamedSceneOrdinals(reviewed, title);
        return (matches, matches is [int exact] ? NumberedScene(reviewed, exact) : null);
    }

    internal static StoryPromptComparison? CompareSavedPromptEdit(Conversation owner, Conversation persisted,
        Storyboard reviewed)
    {
        if (!IsExactSavedTextBoard(owner, persisted, reviewed)
            || reviewed.UndoPromptEdit is not { } edit || edit.Index < 0 || edit.Index >= reviewed.Scenes.Count
            || edit.Edited != reviewed.Scenes[edit.Index] || edit.Previous.Id != edit.Edited.Id
            || edit.Previous.RevisionId == edit.Edited.RevisionId)
            return null;
        return DescribeStoryPromptEdit(edit);
    }

    internal static StoryScenePairComparison? CompareSavedTextScenePair(Conversation owner, Conversation persisted,
        Storyboard reviewed, StoryCommand command)
    {
        if (!IsExactSavedTextBoard(owner, persisted, reviewed)) return null;
        (int First, int Second)? selected = command.Operation switch
        {
            CompareStoryboardScenes => (command.Number, command.Destination),
            CompareNamedStoryboardScenes => BindNamedStoryboardScenePair(reviewed, command),
            _ => null
        };
        return selected is { } pair && pair.First != pair.Second
            && NumberedScene(reviewed, pair.First) is { } first
            && NumberedScene(reviewed, pair.Second) is { } second
            ? DescribeScenePair(pair.First, pair.Second, first, second) : null;
    }

    internal static (bool Valid, int First, Scene[] Scenes)? ReadSavedTextSelection(
        Conversation owner, Conversation persisted, Storyboard reviewed, StoryCommand command)
    {
        if (!IsExactSavedTextBoard(owner, persisted, reviewed)) return null;

        var (first, last) = command.Operation switch
        {
            "show" or "checklist" => (1, reviewed.Scenes.Count),
            "show-scene" => (command.Number, command.Number),
            "show-scenes" => (command.Number, command.Destination),
            _ => (0, 0)
        };
        if (last == 0 && command.Operation is ("show" or "checklist"))
            return (true, 1, []);
        if (first < 1 || last < first || last > reviewed.Scenes.Count)
            return (false, 0, []);

        return (true, first, reviewed.Scenes.Skip(first - 1).Take(last - first + 1).ToArray());
    }

    internal static (int Number, string Title)[]? FindSavedSceneTitles(
        Conversation owner, Conversation persisted, Storyboard reviewed, string fragment)
    {
        if (!IsExactSavedTextBoard(owner, persisted, reviewed)
            || FindSceneTitleOrdinals(reviewed, fragment) is not { } ordinals) return null;
        return ordinals.Select(number => (number, reviewed.Scenes[number - 1].Title)).ToArray();
    }

    internal sealed record SceneOrderChange(string Title, int PreviousPosition, int CurrentPosition);

    internal static SceneOrderChange[]? ReviewSavedTextReorder(
        Conversation owner, Conversation persisted, Storyboard reviewed)
    {
        if (!IsExactSavedTextBoard(owner, persisted, reviewed)) return null;
        if (reviewed.UndoMove is not { } moved) return [];
        IReadOnlyList<Scene> current = reviewed.Scenes;
        int from = moved.PreviousIndex, to = moved.NewIndex;
        if (!LocalStoryboardRenderArchive.IsCanonicalId(moved.MoveId)
            || from < 0 || from >= current.Count || to < 0 || to >= current.Count || from == to
            || current[to] != moved.Scene || (moved.SwapPartner is { } partner && current[from] != partner))
            return null;

        var prior = current.ToList();
        if (moved.SwapPartner is { } swapPartner)
            (prior[from], prior[to]) = (moved.Scene, swapPartner);
        else
        {
            prior.RemoveAt(to);
            prior.Insert(from, moved.Scene);
        }

        // Stable scene IDs distinguish duplicate titles. Report every position
        // affected by the last move (or swap), but never scene prompts/media.
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < prior.Count; i++)
            if (!positions.TryAdd(prior[i].Id, i + 1)) return null;
        return current.Select((scene, i) => new SceneOrderChange(scene.Title, positions[scene.Id], i + 1))
            .Where(change => change.PreviousPosition != change.CurrentPosition).ToArray();
    }

    internal static (int SceneCount, int RemainingSlots)? ReadSavedTextProgress(
        Conversation owner, Conversation persisted, Storyboard reviewed) =>
        IsExactSavedTextBoard(owner, persisted, reviewed)
            ? (reviewed.Scenes.Count, MaximumScenes - reviewed.Scenes.Count) : null;

    private static bool IsExactSavedTextBoard(Conversation owner, Conversation persisted, Storyboard reviewed)
        => !owner.IsIncognito && !persisted.IsIncognito && owner.Id == persisted.Id
            && LocalStoryboardRenderArchive.IsCanonicalId(reviewed.ScopeId)
            && ((ReadStoryboard(owner) is null && ReadStoryboard(persisted) is null)
                || TextStoryboardCharacterHandoff.MatchesActiveConversion(owner, persisted, MaximumBytes))
            && Same(reviewed, ReadTextStoryboard(owner).Active)
            && Same(reviewed, ReadTextStoryboard(persisted).Active);

    internal static bool MatchesPredecessor(Conversation durable, Mutation review)
    {
        var (board, closed) = ReadTextStoryboard(durable);
        return !durable.IsIncognito && ReadStoryboard(durable) is null && PrepareStoryboardReopen(durable) is null
            && Same(board, review.Before) && closed == review.ClosedBefore;
    }

    internal static bool MatchesSuccessor(Conversation candidate, Mutation review)
    {
        if (candidate.IsIncognito || candidate.Messages.Count < 2
            || candidate.Messages[^2] is not { Role: "user", Attachments.Count: 0 } marker
            || marker.MessageId != review.Marker.MessageId || marker.Content != review.Marker.Content
            || marker.CharacterReferenceAction != review.Marker.CharacterReferenceAction
            || marker.CharacterReferenceOwnerId != candidate.Id
            || marker.CharacterStoryScopeId != review.Marker.CharacterStoryScopeId
            || marker.CharacterStorySceneId != review.Marker.CharacterStorySceneId
            || marker.CharacterStoryLifecycleParentId != review.Marker.CharacterStoryLifecycleParentId
            || marker.CharacterStoryRemovalId != review.Marker.CharacterStoryRemovalId
            || marker.CharacterStoryInsertion != review.Marker.CharacterStoryInsertion
            || marker.CharacterStorySwap != review.Marker.CharacterStorySwap
            || marker.CharacterStoryMoveId != review.Marker.CharacterStoryMoveId
            || marker.CharacterStoryPromptEditId != review.Marker.CharacterStoryPromptEditId
            || candidate.Messages[^1] is not { Role: "assistant", Attachments.Count: 0, CharacterReferenceAction: StorySummary } notice
            || notice.CharacterReferenceOwnerId != candidate.Id
            || ReadStoryboard(candidate) is not null || PrepareStoryboardReopen(candidate) is not null)
            return false;
        var (board, closed) = ReadTextStoryboard(candidate);
        return Same(board, review.After) && closed == review.ClosedAfter;
    }

    private static bool Same(Storyboard? left, Storyboard? right) =>
        left is null ? right is null : right is not null && left.Title == right.Title && left.ScopeId == right.ScopeId
            && left.ReopenedById == right.ReopenedById && left.UndoRemoval == right.UndoRemoval && left.UndoMove == right.UndoMove
            && left.UndoPromptEdit == right.UndoPromptEdit && left.Scenes.SequenceEqual(right.Scenes);
}
