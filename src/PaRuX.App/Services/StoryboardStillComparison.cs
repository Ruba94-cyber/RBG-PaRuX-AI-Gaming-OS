using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using PaRuX.Contracts;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

internal static class StoryboardStillComparison
{
    internal readonly record struct Selection(int First, int Second, bool WithPinnedReference = false, bool PreviewOnly = false,
        bool PreviewReference = false);
    internal sealed record Source(int Number, string Title, string Revision, string Id, string Name, string Path,
        string? JobId, long Size, string Sha256, bool IsReference = false, string MediaType = "image/png");
    internal sealed record Pair(string ChatId, string Scope, string? Activation, string PinId, int? PinIndex,
        string PinDigest, Source First, Source? Second);

    private static readonly Regex Command = new(
        @"\A(?:compare storyboard stills (?<first>[0-9]{1,2}) and (?<second>[0-9]{1,2})|confronta le immagini delle scene (?<first>[0-9]{1,2}) e (?<second>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PreviewCommand = new(
        @"\A(?:preview storyboard still (?<scene>[0-9]{1,2})|mostra l['’]anteprima dell['’]immagine della scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ReferenceCommand = new(
        @"\A(?:compare the pinned character reference with storyboard scene (?<scene>[0-9]{1,2})|confronta il riferimento fissato del personaggio con la scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ReferencePreviewCommand = new(
        @"\A(?:preview pinned character reference (?<slot>[1-9][0-9]?)|mostra l['’]anteprima del riferimento fissato (?<slot>[1-9][0-9]?) del personaggio)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Null means ordinary talk; a zero selection consumes a malformed explicit
    // visual command without forwarding it to a provider.
    internal static Selection? Parse(string? input)
    {
        string text = input?.Trim() ?? string.Empty;
        if (text.EndsWith('?')) return null;
        if (StartsCommand(text, "preview pinned character reference")
            || StartsCommand(text, "mostra l’anteprima del riferimento fissato")
            || StartsCommand(text, "mostra l'anteprima del riferimento fissato"))
        {
            Match referencePreview = text.Length <= 130 && input?.IndexOfAny(['\r', '\n']) < 0
                ? ReferencePreviewCommand.Match(text) : Match.Empty;
            return new(0, referencePreview.Success && int.TryParse(referencePreview.Groups["slot"].Value, out int slot)
                && slot <= MaximumReferenceSetCount ? slot : 0, PreviewOnly: true, PreviewReference: true);
        }

        if (StartsCommand(text, "preview storyboard still")
            || ((StartsCommand(text, "mostra l’anteprima dell’immagine della scena")
                || StartsCommand(text, "mostra l'anteprima dell'immagine della scena"))
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase)))
        {
            Match preview = text.Length <= 135 ? PreviewCommand.Match(text) : Match.Empty;
            return preview.Success && Number(preview.Groups["scene"].Value, out int scene)
                ? new(0, scene, PreviewOnly: true) : new(0, 0, PreviewOnly: true);
        }
        if (StartsCommand(text, "compare the pinned character reference with storyboard scene")
            || StartsCommand(text, "confronta il riferimento fissato del personaggio con la scena"))
        {
            Match reference = text.Length <= 130 ? ReferenceCommand.Match(text) : Match.Empty;
            return reference.Success && Number(reference.Groups["scene"].Value, out int scene)
                ? new(0, scene, WithPinnedReference: true) : new(0, 0, WithPinnedReference: true);
        }
        if (!(StartsCommand(text, "compare storyboard stills")
            || (StartsCommand(text, "confronta le immagini delle scene")
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase)))) return null;
        if (text.Length > 100) return default(Selection);
        Match match = Command.Match(text);
        if (!match.Success || !Number(match.Groups["first"].Value, out int first)
            || !Number(match.Groups["second"].Value, out int second) || first == second) return default(Selection);
        return new(first, second);

        // A bare stem or a malformed separator still belongs to the local
        // guidance branch. A longer word (scenes, stillsheets) does not.
        static bool StartsCommand(string value, string stem) =>
            value.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            && (value.Length == stem.Length || char.IsWhiteSpace(value[stem.Length])
                || char.IsPunctuation(value[stem.Length]));

        static bool Number(string digits, out int value) => int.TryParse(digits, out value)
            && digits[0] != '0' && value is >= 1 and <= MaximumScenes;
    }

    internal static Pair? Capture(Conversation owner, Selection selection, long limit)
    {
        if (selection.PreviewReference)
            return CaptureReferencePreview(owner, selection, limit);
        if (owner.IsIncognito || selection.First == selection.Second
            || (selection.PreviewOnly && (selection.WithPinnedReference || selection.First != 0))
            || ReadStoryboard(owner) is not { ScopeId: { } scope } board
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(pinDigest)
            || (selection.WithPinnedReference && (selection.First != 0
                || owner.Messages.Count(message => message.MessageId == pinId) != 1))
            || Read(selection.Second) is not { } selected) return null;
        if (selection.PreviewOnly)
            return new(owner.Id, scope, board.ReopenedById, pinId, pin.CharacterReferenceIndex, pinDigest, selected, null);
        if ((selection.WithPinnedReference ? Reference() : Read(selection.First)) is not { } first) return null;
        return new(owner.Id, scope, board.ReopenedById, pinId, pin.CharacterReferenceIndex, pinDigest, first, selected);

        Source? Reference()
        {
            var slot = ReadReferenceReview(owner, limit).Rows.SingleOrDefault(row => row.Active);
            if (slot is null || SingleVideoStill([pin.Attachments[slot.Number - 1]], limit) is not { } image
                || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id)) return null;
            return new(slot.Number, string.Empty, pinId, image.Id, image.FileName, image.LocalPath,
                image.MediaJobId, image.SizeBytes, pinDigest, IsReference: true, MediaType: image.MediaType);
        }

        Source? Read(int number)
        {
            if (NumberedScene(board, number) is not { } scene) return null;
            var (still, digest) = ReadScopedStoryboardStillForPreview(owner, board, scene, limit);
            return still is { MediaType: "image/png", MediaJobId: { } job }
                && LocalStoryboardRenderArchive.IsCanonicalId(still.Id) && LocalStoryboardRenderArchive.IsCanonicalId(job)
                && still.SizeBytes is > 0 and <= MaximumBytes && still.SizeBytes <= limit && IsDigest(digest)
                ? new(number, scene.Title, scene.RevisionId, still.Id, still.FileName, still.LocalPath,
                    job, still.SizeBytes, digest!) : null;
        }
    }

    private static Pair? CaptureReferencePreview(Conversation owner, Selection selection, long limit)
    {
        if (owner.IsIncognito || !selection.PreviewOnly || selection.WithPinnedReference || selection.First != 0
            || selection.Second is < 1 or > MaximumReferenceSetCount || owner.Messages.Count > 10_000
            || !LocalStoryboardRenderArchive.IsCanonicalId(owner.Id)
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } primary } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(primary)
            || !ReferenceEquals(pin, owner.Messages.LastOrDefault(message => message.CharacterReferenceAction is Pin or Clear))
            || owner.Messages.Count(message => string.Equals(message.MessageId, pinId, StringComparison.OrdinalIgnoreCase)) != 1
            || !ReadReferenceReview(owner, limit).Rows.Any(row => row.Number == selection.Second))
            return null;

        var image = pin.Attachments[selection.Second - 1];
        string? digest = pin.CharacterReferenceDigests is { } digests ? digests[selection.Second - 1] : primary;
        if (!IsDigest(digest) || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id)
            || SingleVideoStill([image], limit) is null || image.SizeBytes is <= 0 or > MaximumBytes)
            return null;
        var source = new Source(selection.Second, string.Empty, pinId, image.Id, image.FileName, image.LocalPath,
            image.MediaJobId, image.SizeBytes, digest!, IsReference: true, MediaType: image.MediaType);
        return new(owner.Id, string.Empty, null, pinId, pin.CharacterReferenceIndex, primary, source, null);
    }

    internal static bool MatchesSavedReferencePreview(Conversation owner, Conversation? saved,
        Selection selection, long limit, Pair expected) =>
        selection.PreviewReference && saved is not null && saved.Id == owner.Id
        && expected == Capture(owner, selection, limit) && expected == Capture(saved, selection, limit);

    // A copy must select a current scene, not either half of a comparison or
    // a pinned reference. The exact scoped still remains the official input.
    internal static ChatAttachment? MatchEditableStill(Conversation owner, Selection selection, long limit, Pair expected)
    {
        if (owner.IsIncognito || !selection.PreviewOnly || selection.PreviewReference || selection.WithPinnedReference
            || expected.Second is not null || expected.First.IsReference || expected != Capture(owner, selection, limit)
            || owner.Messages.Count(message => string.Equals(message.MessageId, expected.PinId, StringComparison.OrdinalIgnoreCase)) != 1
            || !ReferenceEquals(CurrentComicPin(owner), owner.Messages.LastOrDefault(message => message.CharacterReferenceAction is Pin or Clear))
            || ReadStoryboard(owner) is not { } board || NumberedScene(board, selection.Second) is not { } scene)
            return null;
        var (declared, _) = ReadScopedStoryboardStillForPreview(owner, board, scene, limit);
        if (declared is null) return null;
        // The resolver supplies an immutable metadata copy, not the owning
        // attachment object. Bind back to its one exact recorded render row.
        ChatMessage[] records = owner.Messages.Where(message => message.Role == "assistant"
            && message.MediaJobId == expected.First.JobId).Take(2).ToArray();
        if (records is not [var record] || record.CharacterReferenceAction != Render
            || !IsOwnedBy(owner, record) || record.CharacterStoryScopeId != expected.Scope
            || !string.Equals(record.CharacterReferenceDigest, expected.First.Sha256, StringComparison.OrdinalIgnoreCase)
            || record.Attachments is not [var attachment]) return null;
        return attachment.Id == declared.Id && attachment.LocalPath == declared.LocalPath
            && attachment.FileName == declared.FileName && attachment.MediaType == declared.MediaType
            && attachment.SizeBytes == declared.SizeBytes && attachment.MediaJobId == declared.MediaJobId
            ? attachment : null;
    }

    internal static async Task<byte[]?> ReadVerifiedAsync(Source selected, string attachmentsRoot, string generatedImagesRoot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = selected.Path;
        if (selected.Size is <= 0 or > MaximumBytes || !IsDigest(selected.Sha256)
            || !AllowsExtension(selected, Path.GetExtension(path))
            || !CharacterReferenceFileReview.IsOrdinaryManagedReference(new ChatAttachment { LocalPath = path },
                attachmentsRoot, generatedImagesRoot)) return null;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != selected.Size) return null;
        var bytes = new byte[(int)selected.Size];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || file.Length != selected.Size
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(selected.Sha256))
            || ReadDimensions(selected, bytes) is null) return null;
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
    private static bool AllowsExtension(Source selected, string extension) => selected.MediaType.ToLowerInvariant() switch
    {
        "image/png" => extension.Equals(".png", StringComparison.OrdinalIgnoreCase),
        "image/jpeg" when selected.IsReference => extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase),
        "image/webp" when selected.IsReference => extension.Equals(".webp", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    internal static (int Width, int Height)? ReadDimensions(Source selected, byte[] bytes)
    {
        string mime = selected.MediaType.ToLowerInvariant();
        if (mime == "image/png" && !IsPinnedImageEditOutput(bytes, mime)) return null;
        if (mime != "image/png" && !selected.IsReference) return null;
        if (VideoStartImageHeader.TryReadInfo(bytes) is not { } image || mime != "image/" + image.Format
            || !ChatImageCropGeometry.IsSupportedSize(image.Width, image.Height)) return null;
        return (image.Width, image.Height);
    }
}
