using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>A text-only transfer between the two currently reviewed drafts. Never a media receipt.</summary>
internal static class ComicStoryboardBridge
{
    internal sealed record Review(int PanelNumber, int SceneNumber, ComicStoryPanel Panel, Scene Scene, string BoardTitle);

    internal sealed record AppendReview(ComicStoryPanel Panel, string BoardTitle, string Title, string Still, string Motion, string Fields, int Position);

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

    // Existing interval or distinct ordinals in the explicitly authored order.
    internal readonly record struct PanelRange(int First, int Last)
    {
        private string? Ordered { get; init; }

        internal static PanelRange CaptureOrder(string csv)
        {
            string[] parts = csv.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 2 or > ComicStoryDraft.MaximumPanels) return default;
            var numbers = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length is < 1 or > 2 || part[0] == '0' || part.Any(ch => ch is < '0' or > '9')
                    || !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])
                    || numbers[i] > ComicStoryDraft.MaximumPanels) return default;
            }
            if (numbers.Distinct().Count() != numbers.Length) return default;
            return new(numbers[0], numbers[^1]) { Ordered = new(numbers.Select(n => (char)n).ToArray()) };
        }

        internal int[] Ordinals() => Ordered is { } sequence
            ? sequence[0] == First && sequence[^1] == Last ? sequence.Select(n => (int)n).ToArray() : []
            : First >= 1 && Last > First && Last <= ComicStoryDraft.MaximumPanels
                ? Enumerable.Range(First, Last - First + 1).ToArray() : [];

        internal string Describe(bool italian) => Ordered is not null
            ? string.Join(", ", Ordinals()) : italian ? $"{First}–{Last}" : $"{First} to {Last}";

        internal bool Fits(ComicStoryDraft draft, Storyboard board)
        {
            int[] numbers = Ordinals();
            return numbers.Length >= 2 && draft.Panels is { } panels
                && numbers.All(number => number <= panels.Length)
                && board.Scenes.Count + numbers.Length <= MaximumScenes;
        }
    }

    internal sealed record BatchAppendReview(PanelRange Range, IReadOnlyList<AppendReview> Entries, string? Continuity);

    private static readonly Regex BatchAppendCommand = new(
        @"\A(?:add comic panels (?<first>[1-9][0-9]?) to (?<last>[1-9][0-9]?) as storyboard scenes|aggiungi le vignette dalla (?<first>[1-9][0-9]?) alla (?<last>[1-9][0-9]?) come scene dello storyboard)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static PanelRange? AppendPanelsFromComposer(string? text)
    {
        if (text is null) return null;
        string request = text.Trim();
        if (request.EndsWith('.')) request = request[..^1];
        if (request.EndsWith('?')) return null;

        // Explicit composer commands fail locally even when the ordinal list is
        // malformed. A genuine question stays in ordinary Chat.
        const string enPrefix = "add comic panels ", enSuffix = " as storyboard scenes";
        const string itPrefix = "aggiungi le vignette ", itSuffix = " come scene dello storyboard";
        PanelRange? ListOrRange(string prefix, string suffix)
        {
            if (!request.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            bool hasComma = request.Contains(',');
            bool complete = request.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
            if (!hasComma && !complete) return null;
            if (!complete || text.Length > 150 || text.Any(char.IsControl)
                || request.Length <= prefix.Length + suffix.Length) return default(PanelRange);
            if (hasComma) return PanelRange.CaptureOrder(request[prefix.Length..^suffix.Length]);
            return ParseRange();
        }
        return ListOrRange(enPrefix, enSuffix) ?? ListOrRange(itPrefix, itSuffix);

        PanelRange ParseRange()
        {
            Match match = BatchAppendCommand.Match(request);
            return match.Success && int.TryParse(match.Groups["first"].Value, out int first)
                && int.TryParse(match.Groups["last"].Value, out int last) && first < last && last <= ComicStoryDraft.MaximumPanels
                ? new PanelRange(first, last) : default(PanelRange);
        }
    }

    internal static BatchAppendReview? SelectBatchAppend(ComicStoryDraft draft, Storyboard board, PanelRange range,
        IReadOnlyList<(string Title, string Motion)> inputs) =>
        SelectBatchAppendWithOptions(draft, board, range, inputs, includeContinuity: false);

    internal static BatchAppendReview? SelectBatchAppendWithOptions(ComicStoryDraft draft, Storyboard board, PanelRange range,
        IReadOnlyList<(string Title, string Motion)> inputs, bool includeContinuity)
    {
        int[] numbers = range.Ordinals();
        if (!range.Fits(draft, board) || inputs.Count != numbers.Length) return null;
        var reviewed = new List<AppendReview>(inputs.Count);
        for (int i = 0; i < inputs.Count; i++)
        {
            int number = numbers[i];
            if (BatchStillText(draft, number, includeContinuity) is not { } still
                || SelectAppendCore(draft, board, number, inputs[i].Title, still, inputs[i].Motion) is not { } entry)
                return null;
            reviewed.Add(entry with { Position = board.Scenes.Count + i + 1 });
        }
        return new(range, reviewed.AsReadOnly(), includeContinuity ? draft.Continuity : null);
    }

    internal static bool MatchesBatchReview(ComicStoryDraft draft, Storyboard board, BatchAppendReview review) =>
        SelectBatchAppendWithOptions(draft, board, review.Range,
            review.Entries.Select(entry => (entry.Title, entry.Motion)).ToArray(),
            includeContinuity: review.Continuity is not null) is { } current
        && current.Continuity == review.Continuity && current.Entries.SequenceEqual(review.Entries);

    internal static string? BatchStillText(ComicStoryDraft draft, int number, bool includeContinuity)
    {
        if (draft.Panels is not { } panels || number < 1 || number > panels.Length
            || panels[number - 1] is not { } panel || panel.Number != number
            || !ComicStoryDraft.ValidLine(panel.ImagePrompt, ComicStoryDraft.PanelFieldLimit(ComicPanelField.ImagePrompt)))
            return null;
        if (!includeContinuity) return panel.ImagePrompt;
        if (!ComicStoryDraft.ValidReplacementContinuity(draft.Continuity)
            || draft.Continuity.Contains('|')) return null;
        string still = panel.ImagePrompt + " [Comic continuity: " + draft.Continuity + "]";
        return ExactStoryboardSceneFields("pending", "Review", still, "Review") is not null ? still : null;
    }

    internal static Storyboard ExpectedAfterBatchAppend(Storyboard original, BatchAppendReview review, IReadOnlyList<string> ids) =>
        original with { Scenes = original.Scenes.Concat(review.Entries.Select((entry, index) =>
            new Scene(ids[index], ids[index], entry.Title, entry.Still, entry.Motion))).ToArray() };

    internal static bool MatchesBatchSuffix(Conversation candidate, Conversation durable, Storyboard board,
        BatchAppendReview review, IReadOnlyList<string> ids)
    {
        int count = review.Entries.Count;
        int start = candidate.Messages.Count - count - 1;
        // SaveCore separately validates the durable prefix and any trailing in-memory notices.
        if (count is < 2 or > MaximumScenes || ids.Count != count || ids.Distinct(StringComparer.Ordinal).Count() != count
            || start < durable.Messages.Count || !MatchesBoard(board, ReadStoryboard(durable)))
            return false;
        for (int i = 0; i < count; i++)
        {
            ChatMessage row = candidate.Messages[start + i];
            if (!LocalStoryboardRenderArchive.IsCanonicalId(ids[i]) || row.MessageId != ids[i]
                || row.Role != "user" || row.CharacterReferenceAction != StoryScene
                || row.CharacterReferenceOwnerId != candidate.Id || row.CharacterStoryScopeId != board.ScopeId
                || row.Content != review.Entries[i].Fields || row.Attachments is not { Count: 0 })
                return false;
        }
        return candidate.Messages[^1] is { Role: "assistant", CharacterReferenceAction: StorySummary } notice
            && notice.CharacterReferenceOwnerId == candidate.Id && notice.Attachments is { Count: 0 }
            && MatchesBoard(ExpectedAfterBatchAppend(board, review, ids), ReadStoryboard(candidate));
    }

    internal static AppendReview? SelectAppend(ComicStoryDraft draft, Storyboard board, int panelNumber, string? title, string? motion) =>
        SelectAppendCore(draft, board, panelNumber, title, BatchStillText(draft, panelNumber, includeContinuity: false), motion);

    private static AppendReview? SelectAppendCore(ComicStoryDraft draft, Storyboard board, int panelNumber,
        string? title, string? still, string? motion)
    {
        if (draft.Panels is not { } panels || panelNumber < 1 || panelNumber > panels.Length
            || board.Scenes.Count >= MaximumScenes || panels[panelNumber - 1] is not { } panel || panel.Number != panelNumber
            || title is null || still is null || motion is null
            || ExactStoryboardSceneFields("pending", title, still, motion) is not { } fields) return null;
        return new(panel, board.Title, title, still, motion, fields, board.Scenes.Count + 1);
    }

    internal static Storyboard ExpectedAfterAppend(Storyboard original, AppendReview review, string id) =>
        original with { Scenes = original.Scenes.Append(new Scene(id, id, review.Title, review.Still, review.Motion)).ToArray() };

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
