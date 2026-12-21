using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatVideoStartHandoff
{
    internal sealed record Selection(string OwnerId, int Row, string? MessageId, string AttachmentId, string Path,
        string FileName, string MediaType, long Size, string? JobId)
    {
        internal ChatAttachment Copy() => new()
        {
            Id = AttachmentId, LocalPath = Path, FileName = FileName, MediaType = MediaType, SizeBytes = Size, MediaJobId = JobId
        };
    }

    internal sealed class Reviewed(Selection selection, VideoStartImageHeader.ImageInfo header, byte[] bytes)
    {
        internal Selection Selection { get; } = selection;
        internal VideoStartImageHeader.ImageInfo Header { get; } = header;
        internal VideoStartImageUpload.ReviewedBytes Fingerprint { get; } = new(bytes);
        internal MemoryStream OpenPreview() => new(bytes, writable: false);
    }

    internal static Selection? Capture(Conversation owner, ChatAttachment image)
    {
        if (!IsOrdinary(owner) || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id)
            || string.IsNullOrEmpty(image.LocalPath) || !Path.IsPathFullyQualified(image.LocalPath) || !VideoStartImageUpload.IsSupportedGeneratedFileName(image.LocalPath)
            || image.MediaType is not ("image/png" or "image/jpeg" or "image/webp")
            || !VideoStartImageUpload.IsAllowedSize(image.SizeBytes))
            return null;

        var found = new ChatImageViewerPolicy.FileSelection(owner, image);
        if (!found.IsOwnedBy(owner)) return null;
        return ExactRow(owner, image.Id, image.LocalPath, image);
    }

    internal static bool Matches(Conversation owner, Selection selection) =>
        IsOrdinary(owner) && ExactRow(owner, selection.AttachmentId, selection.Path, image: null) == selection;

    private static Selection? ExactRow(Conversation owner, string id, string path, ChatAttachment? image)
    {
        Selection? found = null;
        for (int i = 0; i < owner.Messages.Count; i++)
        {
            ChatMessage row = owner.Messages[i];
            foreach (ChatAttachment asset in row.Attachments ?? [])
            {
                if (!string.Equals(asset.Id, id, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(asset.LocalPath, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (found is not null || asset.Id != id || asset.LocalPath != path
                    || (image is not null && !ReferenceEquals(image, asset))
                    || row.Role is not ("assistant" or "user") || row.IsError || row.IsStreaming
                    || row.SwitchedToUncensored || row.TextInterruption is not null
                    || (row.CharacterReferenceOwnerId is { } recorded && recorded != owner.Id)) return null;
                found = new(owner.Id, i, row.MessageId, asset.Id, asset.LocalPath, asset.FileName, asset.MediaType,
                    asset.SizeBytes, asset.MediaJobId);
            }
        }
        return found;
    }

    internal static async Task<Reviewed?> ReadAsync(Selection selection, Stream file, Func<bool> ownsView, CancellationToken ct)
    {
        if (await ReadBytesAsync(selection, file, ownsView, ct) is not { } exact) return null;
        return new(selection, exact.Header, exact.Bytes);
    }

    internal static async Task<(byte[] Bytes, VideoStartImageHeader.ImageInfo Header)?> ReadBytesAsync(
        Selection selection, Stream file, Func<bool> ownsView, CancellationToken ct)
    {
        if (!ownsView() || ct.IsCancellationRequested || !file.CanRead || !file.CanSeek || file.Position != 0
            || !VideoStartImageUpload.IsAllowedSize(selection.Size) || file.Length != selection.Size) return null;
        var bytes = new byte[(int)selection.Size];
        await file.ReadExactlyAsync(bytes, ct);
        if (await file.ReadAsync(new byte[1], ct) != 0
            || !ownsView() || file.Length != selection.Size
            || VideoStartImageHeader.TryReadInfo(bytes) is not { } header
            || header.Width is < VideoStartImageHeader.MinimumSide or > VideoStartImageHeader.MaximumSide
            || header.Height is < VideoStartImageHeader.MinimumSide or > VideoStartImageHeader.MaximumSide
            || selection.MediaType != "image/" + header.Format
            || header.Format == "png" && !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(
                bytes, VideoStartImageUpload.MaximumBytes, ct)) return null;
        ct.ThrowIfCancellationRequested();
        return (bytes, header);
    }

    internal static bool CanStage(bool allowed, bool busy, bool gaming, string? existing, Func<bool> ownsSource) =>
        allowed && !busy && !gaming && existing is null && ownsSource();

    private static bool IsOrdinary(Conversation owner) =>
        !owner.IsIncognito && owner.ParentConversationId is null && owner.ParentMessageId is null
        && LocalStoryboardRenderArchive.IsCanonicalId(owner.Id) && owner.Messages.Count <= 10_000;
}
