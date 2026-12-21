using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using PaRuX.Contracts;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>Visual review of the exact recorded submitted PNG, not evidence about the model or any decoded video frame.</summary>
internal static class StoryClipStartComparison
{
    internal sealed record Choice(CompletedStoryboardCopy Evidence, SceneClipReceipt Clip,
        StoryboardStillComparison.Source Source);

    internal static Choice? Capture(Conversation owner, StoryClipPreview preview, long limit)
    {
        if (owner.IsIncognito || owner.ParentConversationId is not null || owner.ParentMessageId is not null
            || owner.Id != preview.OwnerId || preview.PreviousEdit is not null
            || ReadStoryboard(owner) is not { } board || board.ScopeId != preview.Scope || board.ReopenedById != preview.Activation
            || CaptureCompletedStoryboardCopy(owner, board, preview.Receipt.Order, limit) is not { } recorded)
            return null;
        var clip = preview.Receipt;
        var still = recorded.Start;
        if (recorded.Scope != preview.Scope || recorded.Activation != preview.Activation
            || recorded.ReplyId != preview.RenderRowId || recorded.SceneId != clip.SceneId
            || recorded.Revision != clip.RevisionId || recorded.JobId != clip.JobId
            || recorded.AssetId != preview.AttachmentId || recorded.Path != preview.AttachmentPath
            || recorded.FileName != preview.AttachmentName || clip.MediaType != "video/mp4"
            || recorded.MediaType != clip.MediaType || recorded.Size != clip.SizeBytes
            || !string.Equals(recorded.Digest, clip.Sha256, StringComparison.OrdinalIgnoreCase)
            || still.MediaType != "image/png" || still.Bytes <= 0 || still.Bytes > limit
            || !string.Equals(still.Digest, clip.StartImageSha256, StringComparison.OrdinalIgnoreCase))
            return null;
        return new(recorded, clip, new(clip.Order, string.Empty, clip.RevisionId, still.Id, still.Name, still.Path,
            still.JobId, still.Bytes, still.Digest, MediaType: still.MediaType,
            RenderRowId: recorded.ReplyId, RequestRowId: recorded.RequestId));
    }

    internal sealed class HeldImage(FileStream file, IDisposable? directory, byte[] png) : IDisposable
    {
        internal byte[] Bytes { get; } = png;

        public void Dispose()
        {
            try { file.Dispose(); }
            finally { directory?.Dispose(); }
        }
    }

    internal static async Task<HeldImage?> ReadAsync(Choice reviewed, string generatedImagesRoot,
        Func<bool> ownsView, CancellationToken ct, Func<string, FileStream>? fixtureRead = null)
    {
        var source = reviewed.Source;
        var still = reviewed.Evidence.Start;
        bool Current() => !ct.IsCancellationRequested && ownsView();
        if (!Current() || source.Path != still.Path || source.Id != still.Id || source.Size != still.Bytes
            || source.MediaType != "image/png" || !string.Equals(source.Sha256, still.Digest, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(source.Sha256, reviewed.Clip.StartImageSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(source.Path), ".png", StringComparison.OrdinalIgnoreCase)
            || !CharacterReferenceFileReview.IsOrdinaryManagedReference(still.CopyStill(), generatedImagesRoot, generatedImagesRoot))
            return null;

        LocalDepthPackStorage.HeldLocalReadDirectory? directory = null;
        FileStream? file = null;
        try
        {
            if (!Current()) return null;
            if (fixtureRead is not null) file = fixtureRead(source.Path);
            else
            {
                directory = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(generatedImagesRoot, ct);
                if (directory is null || !Current()) return null;
                file = directory.TryOpenLeaf(Path.GetFileName(source.Path), ct);
            }
            if (file is null || !Current() || await StoryboardStillComparison.ReadVerifiedStreamAsync(source, file, ct) is not { } png
                || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(png, MaximumBytes, ct)
                || !Current())
                return null;
            var held = new HeldImage(file, directory, png);
            file = null;
            directory = null;
            return held;
        }
        finally
        {
            try { file?.Dispose(); }
            finally { directory?.Dispose(); }
        }
    }
}
