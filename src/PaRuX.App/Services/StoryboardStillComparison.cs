using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

internal static class StoryboardStillComparison
{
    internal readonly record struct Selection(int First, int Second);
    internal sealed record Source(int Number, string Title, string Revision, string Id, string Name, string Path,
        string JobId, long Size, string Sha256);
    internal sealed record Pair(string ChatId, string Scope, string? Activation, string PinId, int? PinIndex,
        string PinDigest, Source First, Source Second);

    private static readonly Regex Command = new(
        @"\A(?:compare storyboard stills (?<first>[0-9]{1,2}) and (?<second>[0-9]{1,2})|confronta le immagini delle scene (?<first>[0-9]{1,2}) e (?<second>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Null means ordinary talk; a zero selection consumes a malformed explicit
    // visual command without forwarding it to a provider.
    internal static Selection? Parse(string? input)
    {
        string text = input?.Trim() ?? string.Empty;
        if (text.EndsWith('?') || !(text.StartsWith("compare storyboard stills ", StringComparison.OrdinalIgnoreCase)
            || (text.StartsWith("confronta le immagini delle scene ", StringComparison.OrdinalIgnoreCase)
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase)))) return null;
        if (text.Length > 100) return default(Selection);
        Match match = Command.Match(text);
        if (!match.Success || !Number(match.Groups["first"].Value, out int first)
            || !Number(match.Groups["second"].Value, out int second) || first == second) return default(Selection);
        return new(first, second);

        static bool Number(string digits, out int value) => int.TryParse(digits, out value)
            && digits[0] != '0' && value is >= 1 and <= MaximumScenes;
    }

    internal static Pair? Capture(Conversation owner, Selection selection, long limit)
    {
        if (owner.IsIncognito || selection.First == selection.Second
            || ReadStoryboard(owner) is not { ScopeId: { } scope } board
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(pinDigest)
            || Read(selection.First) is not { } first || Read(selection.Second) is not { } second) return null;
        return new(owner.Id, scope, board.ReopenedById, pinId, pin.CharacterReferenceIndex, pinDigest, first, second);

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

    internal static async Task<byte[]?> ReadVerifiedAsync(Source selected, string attachmentsRoot, string generatedImagesRoot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = selected.Path;
        if (selected.Size is <= 0 or > MaximumBytes || !IsDigest(selected.Sha256)
            || !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase)
            || !CharacterReferenceFileReview.IsOrdinaryManagedReference(new ChatAttachment { LocalPath = path },
                attachmentsRoot, generatedImagesRoot)) return null;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != selected.Size) return null;
        var bytes = new byte[(int)selected.Size];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || file.Length != selected.Size
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(selected.Sha256))
            || !IsPinnedImageEditOutput(bytes, "image/png")) return null;
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
}
