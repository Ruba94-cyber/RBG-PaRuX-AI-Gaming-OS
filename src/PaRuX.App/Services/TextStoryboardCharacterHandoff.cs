using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>Local storyboard authoring only; never copies assets or starts an engine.</summary>
internal static class TextStoryboardCharacterHandoff
{
    internal enum Intent { None, Invalid, Create, ReadDraft, ReadDraftScene }

    private static readonly Regex ExplicitDraftScene = new(
        @"\A(?:show scene (?<scene>[1-9][0-9]?) from the saved text storyboard|mostra la scena (?<scene>[1-9][0-9]?) dello storyboard testuale salvato)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static int? ReadDraftSceneNumber(string input)
    {
        if (input.Length > 145 || input.Any(char.IsControl)) return null;
        var match = ExplicitDraftScene.Match(input.Trim());
        return match.Success && int.TryParse(match.Groups["scene"].Value, out int scene)
            && scene is >= 1 and <= MaximumScenes ? scene : null;
    }

    internal static Intent Parse(string? input)
    {
        if (input is null) return Intent.None;
        string text = input.Trim();
        if (text.EndsWith('?')) return Intent.None;
        if ((text.StartsWith("show scene ", StringComparison.OrdinalIgnoreCase)
                && text.Contains(" from the saved text storyboard", StringComparison.OrdinalIgnoreCase))
            || (text.StartsWith("mostra la scena ", StringComparison.OrdinalIgnoreCase)
                && text.Contains(" dello storyboard testuale salvato", StringComparison.OrdinalIgnoreCase)))
            return ReadDraftSceneNumber(input) is not null ? Intent.ReadDraftScene : Intent.Invalid;
        if (text.EndsWith('.') || text.EndsWith('!')) text = text[..^1];
        return Match("create a character storyboard from this text storyboard", "crea uno storyboard del personaggio da questo storyboard testuale",
            Intent.Create) is { } create ? create
            : Match("show the saved text storyboard", "mostra lo storyboard testuale salvato", Intent.ReadDraft) ?? Intent.None;

        Intent? Match(string english, string italian, Intent intent)
        {
            foreach (string stem in new[] { english, italian })
            {
                if (text.Equals(stem, StringComparison.OrdinalIgnoreCase))
                    return input.Length <= 145 && !input.Any(char.IsControl) ? intent : Intent.Invalid;
                if (text.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                    && text.Length > stem.Length && (char.IsWhiteSpace(text[stem.Length]) || char.IsPunctuation(text[stem.Length])))
                    return Intent.Invalid;
            }
            return null;
        }
    }

    internal sealed record Review(string ChatId, Storyboard Draft, StoryTextHandoffReceipt Receipt);
    internal sealed record DraftFrame(string Title, string Still, string Motion);

    internal static Review? Capture(Conversation owner, long imageLimit)
    {
        if (!Ordinary(owner) || HasActiveStoryJobs(owner) || ReadStoryboard(owner) is not null
            || PrepareStoryboardReopen(owner) is not null
            || owner.Messages.Any(row => row.CharacterReferenceAction == StoryStart && IsOwnedBy(owner, row))
            || ReadTextStoryboard(owner).Active is not { Scenes.Count: >= 1 and <= MaximumScenes } source
            || !LocalStoryboardRenderArchive.IsCanonicalId(source.ScopeId)
            || source.Scenes.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != source.Scenes.Count
            || source.Scenes.Any(row => !LocalStoryboardRenderArchive.IsCanonicalId(row.Id)
                || !LocalStoryboardRenderArchive.IsCanonicalId(row.RevisionId)
                || ExactStoryboardSceneFields(row.Id, row.Title, row.Still, row.Motion) is null)
            || !IsStoryboardRenameTitle(source.Title)
            || PinAndImage(owner, imageLimit) is not { } exact)
            return null;

        var receipt = new StoryTextHandoffReceipt(source.ScopeId!, source.ReopenedById ?? source.ScopeId!, exact.PinId,
            exact.ImageSha256, DraftIdentity(source));
        return new(owner.Id, source with { Scenes = Array.AsReadOnly(source.Scenes.ToArray()) }, receipt);
    }

    internal static void MarkReadOnlyOutlineNotice(Conversation owner, long visit, Storyboard board, ChatMessage notice)
    {
        if (Ordinary(owner) && board.ScopeId is { } scope && notice.Role == "assistant"
            && notice.CharacterReferenceAction == StorySummary && notice.CharacterReferenceOwnerId == owner.Id)
            notice.TextStoryboardReviewOrigin = new(owner.Id, visit, scope, board.ReopenedById ?? scope, DraftIdentity(board), notice.Content);
    }

    internal static bool OnlyExactOutlineNotices(Conversation owner, long visit, int savedCount, Review review)
    {
        if (savedCount < 0 || savedCount > owner.Messages.Count) return false;
        return owner.Messages.Skip(savedCount).All(row => row.TextStoryboardReviewOrigin is { } origin
            && origin.OwnerId == owner.Id && origin.Visit == visit && origin.ScopeId == review.Receipt.TextScopeId
            && origin.ActivationId == review.Receipt.TextActivationId && origin.DraftSha256 == review.Receipt.DraftSha256
            && origin.Content == row.Content);
    }

    internal static bool MatchesPredecessor(Conversation owner, Review expected, long imageLimit) =>
        Capture(owner, imageLimit) is { } now && expected.ChatId == now.ChatId && expected.Receipt == now.Receipt
        && ComicStoryboardBridge.MatchesBoard(expected.Draft, now.Draft);

    internal static ChatMessage[]? CreateRows(Conversation owner, Review review, string scope, IReadOnlyList<string> sceneIds, string notice)
    {
        if (owner.Id != review.ChatId || sceneIds.Count != review.Draft.Scenes.Count
            || !PaRuX.Contracts.ComicStoryDraft.ValidLine(notice, 512)) return null;
        var ids = sceneIds.Append(scope).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count != sceneIds.Count + 1 || ids.Any(id => !LocalStoryboardRenderArchive.IsCanonicalId(id))
            || owner.Messages.Any(row => row.MessageId is { } id && ids.Contains(id))) return null;

        var result = new List<ChatMessage>(sceneIds.Count + 2)
        {
            Row(StoryStart, review.Draft.Title, scope, null, review.Receipt)
        };
        for (int i = 0; i < sceneIds.Count; i++)
        {
            Scene scene = review.Draft.Scenes[i];
            if (ExactStoryboardSceneFields(sceneIds[i], scene.Title, scene.Still, scene.Motion) is not { } fields) return null;
            result.Add(Row(StoryScene, fields, sceneIds[i], scope));
        }
        result.Add(new ChatMessage { Role = "assistant", Content = notice, CharacterReferenceAction = StorySummary,
            CharacterReferenceOwnerId = owner.Id });
        return result.ToArray();

        ChatMessage Row(string action, string content, string id, string? board, StoryTextHandoffReceipt? receipt = null) =>
            new() { Role = "user", Content = content, MessageId = id, CharacterReferenceAction = action,
                CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = board, CharacterStoryTextHandoff = receipt };
    }

    internal static bool IsReviewedSuccessor(Conversation candidate, Review review, string scope,
        IReadOnlyList<string> sceneIds, long limit)
    {
        if (!ReadsExactConversion(candidate, limit, out var board, out var source)
            || board.ScopeId != scope || board.ReopenedById is not null
            || !ComicStoryboardBridge.MatchesBoard(review.Draft, source)
            || board.Title != review.Draft.Title || !board.Scenes.Select(row => row.RevisionId).SequenceEqual(sceneIds)
            || !board.Scenes.Select(Text).SequenceEqual(review.Draft.Scenes.Select(Text)))
            return false;
        return board.Scenes.All(row => row.Id == row.RevisionId && row.StillLineage is null && row.StillAnchor is null);

        static DraftFrame Text(Scene row) => new(row.Title, row.Still, row.Motion);
    }

    internal static bool IsHandoffBoard(Conversation owner) =>
        ReadStoryboard(owner)?.ScopeId is { } scope && owner.Messages.Any(row => row.MessageId == scope
            && row.CharacterReferenceAction == StoryStart && row.CharacterStoryTextHandoff is not null);

    internal static bool MatchesActiveConversion(Conversation owner, Conversation persisted, long limit) =>
        owner.Id == persisted.Id && ReadsExactConversion(owner, limit, out var live, out var source)
        && ReadsExactConversion(persisted, limit, out var saved, out var savedSource)
        && ComicStoryboardBridge.MatchesBoard(live, saved) && ComicStoryboardBridge.MatchesBoard(source, savedSource)
        && owner.Messages.Single(row => row.MessageId == live.ScopeId).CharacterStoryTextHandoff
            == persisted.Messages.Single(row => row.MessageId == saved.ScopeId).CharacterStoryTextHandoff;

    private static bool ReadsExactConversion(Conversation chat, long limit, out Storyboard board, out Storyboard source)
    {
        board = source = null!;
        if (!Ordinary(chat) || ReadStoryboard(chat) is not { ReopenedById: null, ScopeId: { } scope } pinned
            || !LocalStoryboardRenderArchive.IsCanonicalId(scope)
            || ReadTextStoryboard(chat).Active is not { } text
            || PinAndImage(chat, limit) is not { } exact) return false;

        var candidates = chat.Messages.Where(row => string.Equals(row.MessageId, scope, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (candidates is not [var start] || start.MessageId != scope || start.CharacterReferenceOwnerId != chat.Id
            || start is not { Role: "user", CharacterReferenceAction: StoryStart, Attachments.Count: 0,
                CharacterStoryScopeId: null, IsStreaming: false, IsError: false, SwitchedToUncensored: false,
                CharacterStoryTextHandoff: { } receipt }
            || start.Content != text.Title || receipt.PinMessageId != exact.PinId
            || receipt.PinSha256 != exact.ImageSha256 || receipt.TextScopeId != text.ScopeId
            || receipt.TextActivationId != (text.ReopenedById ?? text.ScopeId)
            || receipt.DraftSha256 != DraftIdentity(text)
            || chat.Messages.IndexOf(start) <= chat.Messages.IndexOf(exact.Marker)) return false;
        board = pinned;
        source = text;
        return true;
    }

    private static (string PinId, ChatMessage Marker, string ImageSha256)? PinAndImage(Conversation owner, long limit)
    {
        var (image, digest) = ChooseEditSource(owner, null, limit);
        if (image is null || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id) || !IsDigest(digest)
            || CurrentComicPin(owner) is not { MessageId: { } id, Role: "user", SwitchedToUncensored: false } pin
            || pin.CharacterReferenceOwnerId != owner.Id
            || !ReferenceEquals(pin, owner.Messages.LastOrDefault(row => row.CharacterReferenceAction is Pin or Clear))
            || !LocalStoryboardRenderArchive.IsCanonicalId(id)
            || owner.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) != 1)
            return null;
        string identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { domain = "parux.text-storyboard.handoff.pin.v1", pin.CharacterReferenceIndex, image.Id,
                image.LocalPath, image.FileName, image.MediaType, image.SizeBytes, image.MediaJobId, digest })));
        return (id, pin, identity);
    }

    private static bool Ordinary(Conversation owner) =>
        !owner.IsIncognito && owner.ParentConversationId is null && owner.ParentMessageId is null
        && owner.Messages.Count <= 10_000 && LocalStoryboardRenderArchive.IsCanonicalId(owner.Id);

    private static string DraftIdentity(Storyboard source) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { domain = "parux.text-storyboard.handoff.v1", source.ScopeId, source.ReopenedById, source.Title,
            scenes = source.Scenes.Select(row => new { row.Id, row.RevisionId, row.Title, row.Still, row.Motion }) })));
}
