using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

internal sealed record ChainedVideoImage(ChatAttachment Source, string Path, ChainedVideoImageReceipt Receipt)
{
    internal static ChainedVideoImageReceipt? Issue(Conversation owner, ChatMessage reply, ChatAttachment saved,
        string imageJobId, long visit, ReadOnlySpan<byte> originalBytes) =>
        Issue(owner, reply, saved, imageJobId, visit, Convert.ToHexString(SHA256.HashData(originalBytes)), originalBytes.Length);

    internal static ChainedVideoImageReceipt? Issue(Conversation owner, ChatMessage reply, ChatAttachment saved,
        string imageJobId, long visit, string originalSha256, long originalByteCount)
    {
        if (owner.IsIncognito || !reply.MediaChainVideoPending || reply.MediaJobKind != "image"
            || reply.MediaJobState != ChatMediaJobReconciler.Completed || reply.MediaJobId != imageJobId
            || !MediaJobReceiptPolicy.IsJobId(imageJobId)
            || originalSha256 is not { Length: 64 } || !originalSha256.All(char.IsAsciiHexDigit)
            || originalByteCount <= 0 || originalByteCount > ChatMediaRetryPlanner.MaximumRetainedVideoSourceBytes
            || saved.SizeBytes != originalByteCount || Select(owner, reply, imageJobId) != saved)
            return null;
        var request = ChatMediaRetryPlanner.FindOriginalRequest(owner.Messages, reply);
        if (request?.MessageId is not { Length: > 0 } requestId || reply.MessageId is not { Length: > 0 } replyId)
            return null;
        return new(visit, owner.Id, requestId, replyId, saved.Id, imageJobId, saved.MediaType, Hash(saved.LocalPath),
            originalSha256, Hash(request.Content), saved.SizeBytes);
    }

    internal static ChainedVideoImage? Capture(Conversation owner, ChatMessage reply, long visit)
    {
        if (owner.IsIncognito || reply.Role != "assistant" || !reply.MediaChainVideoPending
            || reply.ChainedVideoImage is not { } receipt || receipt.Visit != visit
            || owner.Id != receipt.ChatId || reply.MessageId != receipt.ReplyId
            || !MediaJobReceiptPolicy.IsJobId(receipt.ImageJobId)
            || receipt.SizeBytes <= 0 || receipt.SizeBytes > ChatMediaRetryPlanner.MaximumRetainedVideoSourceBytes
            || receipt.ImageSha256 is not { Length: 64 } || !receipt.ImageSha256.All(char.IsAsciiHexDigit))
            return null;
        var request = ChatMediaRetryPlanner.FindOriginalRequest(owner.Messages, reply);
        if (request?.MessageId is null || request.MessageId != receipt.RequestId || Hash(request.Content) != receipt.PromptSha256)
            return null;
        var attachment = Select(owner, reply, receipt.ImageJobId);
        return attachment is not null && attachment.Id == receipt.AttachmentId
            && attachment.SizeBytes == receipt.SizeBytes && attachment.MediaType == receipt.MediaType && Hash(attachment.LocalPath) == receipt.PathSha256
            ? new(attachment, attachment.LocalPath, receipt) : null;
    }

    internal static ChainedVideoImage? CaptureRetry(Conversation owner, ChatMessage reply, long visit, ChainedVideoPeerEvidence? peer = null)
    {
        if (Capture(owner, reply, visit) is not { } exact) return null;
        return (reply.MediaJobKind, reply.MediaJobState) switch
        {
            ("image", ChatMediaJobReconciler.Completed) when reply.MediaJobId == exact.Receipt.ImageJobId => exact,
            ("video", ChatMediaJobReconciler.Failed) when exact.Receipt.PriorConfirmedFailureJobId is not null
                && reply.MediaJobId == exact.Receipt.PriorConfirmedFailureJobId
                && peer is not null && peer == exact.Receipt.PriorFailurePeer => exact,
            _ => null
        };
    }

    internal static void RecordInitialNegative(Conversation owner, ChatMessage reply, long visit, string jobId, string status,
        ChainedVideoPeerEvidence peer)
    {
        if (reply.MediaJobKind != "video" || reply.MediaJobState != ChatMediaJobReconciler.Running
            || reply.MediaJobId != jobId || !MediaJobReceiptPolicy.IsJobId(jobId)
            || Capture(owner, reply, visit) is not { } exact)
            return;
        if (status == "failed")
            reply.ChainedVideoImage = exact.Receipt with { PriorConfirmedFailureJobId = jobId, PriorFailurePeer = peer };
        else if (status == "cancelled") reply.ChainedVideoImage = null;
    }

    private static ChatAttachment? Select(Conversation owner, ChatMessage reply, string imageJobId)
    {
        if (!owner.Messages.Any(m => ReferenceEquals(m, reply))) return null;
        var images = reply.Attachments.Where(a => a.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            .Take(2).ToArray();
        return images is [var image] && image.MediaType is ("image/png" or "image/jpeg")
            && image.MediaJobId == imageJobId && !string.IsNullOrWhiteSpace(image.Id)
            && !string.IsNullOrWhiteSpace(image.LocalPath) && System.IO.Path.IsPathFullyQualified(image.LocalPath)
            ? image : null;
    }

    internal async Task<string> ReadAsync(Action verifyScope, CancellationToken ct,
        Func<string, FileStream>? open = null)
    {
        ct.ThrowIfCancellationRequested();
        verifyScope();
        await using var opened = (open ?? StoryNarrationWav.OpenOrdinaryWindowsStageRead)(Path);
        if (opened.Length != Receipt.SizeBytes)
            throw Invalid();
        var bytes = new byte[(int)Receipt.SizeBytes];
        await opened.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await opened.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0
            || Convert.ToHexString(SHA256.HashData(bytes)) != Receipt.ImageSha256)
            throw Invalid();
        ct.ThrowIfCancellationRequested();
        verifyScope();
        return Convert.ToBase64String(bytes);
    }

    private static InvalidDataException Invalid() => new("The original generated image did not match its saved receipt.");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
