using System;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatStoryboardExcerpt
{
    internal const int MaximumOutputBytes = 32 * 1024 * 1024;
    private const int MaximumSide = 3840;
    private const long MaximumPixels = 3840L * 2160;

    // Historical/older unbound receipts may still be previewed, not exported here.
    internal static bool Eligible(Conversation owner, ChatCharacterReferencePolicy.StoryClipPreview exact) =>
        !owner.IsIncognito && owner.ParentConversationId is null && owner.ParentMessageId is null
        && LocalStoryboardRenderArchive.IsCanonicalId(owner.Id) && exact.OwnerId == owner.Id
        && exact.PreviousEdit is null && LocalStoryboardRenderArchive.IsCanonicalId(exact.RenderRowId)
        && LocalStoryboardRenderArchive.IsCanonicalId(exact.Scope)
        && (exact.Activation is null || LocalStoryboardRenderArchive.IsCanonicalId(exact.Activation))
        && exact.Receipt is { MediaType: "video/mp4", SizeBytes: >= 24 and <= ChatVideoHeldInput.MaximumBytes, Order: >= 1 }
        && LocalStoryboardRenderArchive.IsCanonicalId(exact.Receipt.SceneId)
        && LocalStoryboardRenderArchive.IsCanonicalId(exact.Receipt.RevisionId)
        && LocalStoryboardRenderArchive.IsCanonicalId(exact.Receipt.JobId)
        && LocalStoryboardRenderArchive.IsCanonicalId(exact.AttachmentId)
        && ValidDigest(exact.Receipt.Sha256) && ValidDigest(exact.Receipt.StartImageSha256);

    internal static bool MatchesSource(ChatVideoClipRequest request, TimeSpan duration, uint width, uint height, int? tracks) =>
        !request.RemoveAudio && width is > 0 and <= MaximumSide && height is > 0 and <= MaximumSide
        && (long)width * height <= MaximumPixels && tracks is 0 or 1
        && ChatVideoRangePolicy.MatchesClipTimeline(request, duration);

    internal static bool MatchesOutput(ChatVideoClipRequest request, TimeSpan duration, int bytes,
        uint width, uint height, uint sourceWidth, uint sourceHeight, int? outputTracks, int sourceTracks) =>
        sourceTracks is 0 or 1 && outputTracks == sourceTracks && bytes <= MaximumOutputBytes
        && width == sourceWidth && height == sourceHeight
        && ChatVideoRangePolicy.MatchesClipOutput(request, duration, bytes, sourceTracks == 1, outputTracks);

    private static bool ValidDigest(string? digest)
    {
        if (digest is not { Length: 64 }) return false;
        foreach (char ch in digest)
            if (!char.IsAsciiHexDigit(ch)) return false;
        return true;
    }
}
