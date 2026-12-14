using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>A text-only transfer between the two currently reviewed drafts. Never a media receipt.</summary>
internal static class ComicStoryboardBridge
{
    internal sealed record Review(int PanelNumber, int SceneNumber, ComicStoryPanel Panel, Scene Scene, string BoardTitle);

    internal sealed record AppendReview(ComicStoryPanel Panel, string BoardTitle, string Title, string Motion, string Fields, int Position);

    // null is ordinary Chat; 0 is an exact local review shape without a supported panel number.
    internal static int? AppendPanelFromComposer(string? text)
    {
        if (text is null || text.Length > 120 || text.Any(char.IsControl)) return null;
        string request = text.Trim();
        if (request.EndsWith(".", StringComparison.Ordinal)) request = request[..^1];
        return Match("Add comic panel ", " as a storyboard scene")
            ?? Match("Add comic panel ", " as a new storyboard scene")
            ?? Match("Aggiungi la vignetta ", " come scena dello storyboard")
            ?? Match("Aggiungi la vignetta ", " come nuova scena dello storyboard");

        int? Match(string prefix, string suffix)
        {
            if (!request.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !request.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                || request.Length < prefix.Length + suffix.Length) return null;
            ReadOnlySpan<char> ordinal = request.AsSpan(prefix.Length, request.Length - prefix.Length - suffix.Length);
            if (ordinal.IsEmpty || ordinal.Length > 2 || ordinal[0] == '0') return 0;
            foreach (char ch in ordinal)
                if (ch is < '0' or > '9') return 0;
            int number = ordinal[0] - '0';
            if (ordinal.Length == 2) number = number * 10 + ordinal[1] - '0';
            return number <= ComicStoryDraft.MaximumPanels ? number : 0;
        }
    }

    internal static AppendReview? SelectAppend(ComicStoryDraft draft, Storyboard board, int panelNumber, string? title, string? motion)
    {
        if (draft.Panels is not { } panels || panelNumber < 1 || panelNumber > panels.Length
            || board.Scenes.Count >= MaximumScenes || panels[panelNumber - 1] is not { } panel || panel.Number != panelNumber
            || title is null || motion is null
            || !ComicStoryDraft.ValidLine(panel.ImagePrompt, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt))
            || ExactStoryboardSceneFields("pending", title, panel.ImagePrompt, motion) is not { } fields) return null;
        return new(panel, board.Title, title, motion, fields, board.Scenes.Count + 1);
    }

    internal static Storyboard ExpectedAfterAppend(Storyboard original, AppendReview review, string id) =>
        original with { Scenes = original.Scenes.Append(new Scene(id, id, review.Title, review.Panel.ImagePrompt, review.Motion)).ToArray() };

    internal static Review? Select(ComicStoryDraft draft, Storyboard board, int panelNumber, int sceneNumber)
    {
        if (draft.Panels is not { } panels || panelNumber < 1 || panelNumber > panels.Length
            || NumberedScene(board, sceneNumber) is not { } target) return null;
        // A comic description may be longer than a storyboard field or contain a
        // storyboard delimiter. Never trim, transpose, or silently truncate it.
        if (panels[panelNumber - 1] is not { } panel || panel.Number != panelNumber || panel.ImagePrompt == target.Still
            || !ComicStoryDraft.ValidLine(panel.ImagePrompt, 1000) || panel.ImagePrompt.IndexOfAny(['|', '\u2028', '\u2029']) >= 0
            || !LocalStoryboardRenderArchive.IsCanonicalId(target.Id)
            || !LocalStoryboardRenderArchive.IsCanonicalId(target.RevisionId)) return null;
        return new(panelNumber, sceneNumber, panel, target, board.Title);
    }

    internal static bool ShareCurrentPin(Conversation owner, ChatMessage draft, ChatMessage pin, Storyboard board,
        string attachmentId, string digest)
    {
        if (owner.IsIncognito || !ReferenceEquals(pin, CurrentComicPin(owner))
            || !IsDigest(digest) || !LocalStoryboardRenderArchive.IsCanonicalId(attachmentId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(pin.MessageId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || pin.CharacterReferenceDigest != digest || owner.Messages.Count > 20_000)
            return false;

        var locations = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < owner.Messages.Count; i++)
            if (owner.Messages[i].MessageId is { Length: 32 } id && !locations.TryAdd(id, i))
                locations[id] = -1; // Never pick an occurrence of an aliased history identity.

        int Index(string? id) => id is not null && locations.TryGetValue(id, out int index) ? index : -1;
        int pinIndex = Index(pin.MessageId);
        int startIndex = Index(board.ScopeId);
        if (pinIndex < 0 || !ReferenceEquals(owner.Messages[pinIndex], pin) || startIndex <= pinIndex
            || owner.Messages[startIndex] is not { Role: "user", CharacterReferenceAction: StoryStart } start
            || !IsOwnedBy(owner, start)) return false;
        if (board.ReopenedById is not null)
        {
            int reopenedIndex = Index(board.ReopenedById);
            if (reopenedIndex <= startIndex
                || owner.Messages[reopenedIndex] is not { Role: "user", CharacterReferenceAction: StoryReopen } reopened
                || !IsOwnedBy(owner, reopened) || reopened.CharacterStoryScopeId != board.ScopeId) return false;
        }

        // A freshly edited copy of an earlier draft does not rebind the
        // underlying comic to a new pin, even if the image bytes are identical.
        ChatMessage entry = draft;
        int previousIndex = owner.Messages.Count;
        for (int revision = 0; revision < 128; revision++)
        {
            int index = Index(entry.MessageId);
            if (!LocalStoryboardRenderArchive.IsCanonicalId(entry.MessageId)
                || index <= pinIndex || index >= previousIndex || !ReferenceEquals(entry, owner.Messages[index])
                || entry.Role != "assistant" || entry.CharacterReferenceAction != StoryComicDraft
                || !IsOwnedBy(owner, entry) || entry.CharacterStoryLifecycleParentId != attachmentId
                || entry.CharacterReferenceDigest != digest) return false;
            if (entry.CharacterStoryPromptEditId is null) return true;
            int parentIndex = Index(entry.CharacterStoryPromptEditId);
            if (parentIndex <= pinIndex || parentIndex >= index) return false;
            previousIndex = index;
            entry = owner.Messages[parentIndex];
        }
        return false;
    }

    internal static bool MatchesBoard(Storyboard expected, Storyboard? actual) =>
        actual is not null && expected.ScopeId == actual.ScopeId && expected.ReopenedById == actual.ReopenedById
        && expected.Title == actual.Title && expected.Scenes.SequenceEqual(actual.Scenes);

    internal static Storyboard ExpectedAfterCopy(Storyboard original, Review review, string revisionId) =>
        original with { Scenes = original.Scenes.Select((scene, index) => index == review.SceneNumber - 1
            ? scene with { RevisionId = revisionId, Still = review.Panel.ImagePrompt, StillLineage = null, StillAnchor = null }
            : scene).ToArray() };
}
