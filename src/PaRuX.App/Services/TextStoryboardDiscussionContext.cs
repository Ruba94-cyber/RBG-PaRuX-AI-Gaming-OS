using System;
using System.Buffers;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>Read-only discussion context for a real saved text storyboard. It grants no inference or media authority.</summary>
internal sealed record TextStoryboardDiscussionContext(string ConversationId, string BoardTitle, string ScopeId,
    string? ActivationId, string BoardRevision, int Ordinal, string SceneId, string SceneRevision, string Title, string Still, string Motion, string Question)
{
    internal sealed record Request(int Ordinal, string Question)
    {
        internal bool IsValid => Ordinal is >= 1 and <= MaximumScenes
            && ComicStoryDraft.ValidLine(Question, ComicStoryDraft.MaximumQuestionLength)
            && IsWellFormedQuestion(Question);
    }

    private static bool IsWellFormedQuestion(string question)
    {
        ReadOnlySpan<char> remainder = question;
        while (!remainder.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remainder, out Rune rune, out int consumed) != OperationStatus.Done
                || Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029)
                return false;
            remainder = remainder[consumed..];
        }
        return true;
    }

    // A recognized malformed command is still local. It must not reach a general Chat provider.
    internal static Request? Parse(string? text)
    {
        if (text is null) return null;
        ReadOnlySpan<char> line = text.AsSpan().Trim();
        const string english = "discuss storyboard scene";
        const string italian = "discuti la scena";
        bool en = StartsWithWord(line, english), it = StartsWithWord(line, italian);
        if (!en && !it) return null;
        // Only reserve Italian commands that identify the storyboard, not ordinary "discuti la scena" chat.
        int colon = line.IndexOf(':');
        if (it && (colon < 0 ? line : line[..colon]).IndexOf("dello storyboard", StringComparison.OrdinalIgnoreCase) < 0)
            return null;
        var invalid = new Request(0, string.Empty);
        int prefixLength = en ? english.Length : italian.Length;
        ReadOnlySpan<char> target = (colon < 0 ? line[prefixLength..] : line[prefixLength..colon]).Trim();
        // Phrases about a storyboard scene also belong to ordinary Chat. Reserve the
        // dedicated route only for an empty or ordinal-shaped target. Recognized unsafe
        // or malformed numeric commands still fail locally instead of falling through.
        ReadOnlySpan<char> ordinalShape = target;
        if (it && target.Equals("dello storyboard", StringComparison.OrdinalIgnoreCase))
            ordinalShape = default;
        if (!ordinalShape.IsEmpty && !char.IsDigit(ordinalShape[0])
            && !(ordinalShape.Length > 1 && (ordinalShape[0] is '+' or '-') && char.IsDigit(ordinalShape[1])))
            return null;
        if (line.Length > 700 || colon < 0) return invalid;
        if (it)
        {
            const string suffix = " dello storyboard";
            if (!target.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return invalid;
            target = target[..^suffix.Length];
        }
        if (target.Length is < 1 or > 2 || target[0] is < '1' or > '9'
            || (target.Length == 2 && target[1] is < '0' or > '9')
            || !int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
            return invalid;
        var request = new Request(ordinal, line[(colon + 1)..].Trim().ToString());
        return request.IsValid && !text.Any(char.IsControl) ? request : invalid;

        static bool StartsWithWord(ReadOnlySpan<char> value, string prefix) =>
            value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (value.Length == prefix.Length || char.IsWhiteSpace(value[prefix.Length]) || value[prefix.Length] == ':');
    }

    /// <summary>Prepare against two already acquired snapshots only; no caller, route or dispatch is installed.</summary>
    internal static TextStoryboardDiscussionContext? Prepare(Conversation current, Conversation saved,
        Request request, long selectedVisit, long currentVisit, bool incompatibleInput) =>
        !incompatibleInput && selectedVisit == currentVisit && Capture(saved, request) is { } exact && exact.Matches(current)
            ? exact : null;

    internal static TextStoryboardDiscussionContext? Capture(Conversation saved, Request request)
    {
        if (!request.IsValid || saved.IsIncognito || saved.Messages.Count is 0 or > 20_000
            || HasActiveStoryJobs(saved) || CurrentComicPin(saved) is not null || ReadStoryboard(saved) is not null
            || ReadTextStoryboard(saved).Active is not { } board || NumberedScene(board, request.Ordinal) is not { } scene
            || !UniqueOwnedMarker(saved, board.ScopeId, StoryTextStart)
            || (board.ReopenedById is not null && !UniqueOwnedMarker(saved, board.ReopenedById, StoryReopen))
            || !UniqueOwnedMarker(saved, scene.Id, StoryScene, StoryInsert)
            || (scene.RevisionId != scene.Id && !UniqueOwnedMarker(saved, scene.RevisionId, StoryEdit, StoryTextUndoPromptEdit))
            || ExactStoryboardSceneFields(scene.Id, scene.Title, scene.Still, scene.Motion) is null)
            return null;
        string boardRevision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            board.Scenes.Select(row => new { row.Id, row.RevisionId, row.Title, row.Still, row.Motion }))));
        return new(saved.Id, board.Title, board.ScopeId!, board.ReopenedById, boardRevision, request.Ordinal,
            scene.Id, scene.RevisionId, scene.Title, scene.Still, scene.Motion, request.Question);
    }

    internal bool Matches(Conversation saved) => this == Capture(saved, new(Ordinal, Question));

    private static bool UniqueOwnedMarker(Conversation owner, string? id, string action, string? alternate = null)
    {
        if (!LocalStoryboardRenderArchive.IsCanonicalId(id)) return false;
        ChatMessage? match = null;
        foreach (ChatMessage entry in owner.Messages)
        {
            if (!string.Equals(entry.MessageId, id, StringComparison.OrdinalIgnoreCase)) continue;
            if (match is not null) return false;
            match = entry;
        }
        return match is { Role: "user", IsStreaming: false, IsError: false, Attachments.Count: 0, CharacterReferenceDigest: null }
            && match.MessageId == id
            && match.CharacterReferenceOwnerId == owner.Id
            && (match.CharacterReferenceAction == action || (alternate is not null && match.CharacterReferenceAction == alternate));
    }
}
