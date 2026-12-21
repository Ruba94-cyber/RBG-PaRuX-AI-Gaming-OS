using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>One exact retained ordinary WAV row and one independently reviewed empty scene.</summary>
internal static class ChatWavNarrationHandoff
{
    internal sealed record Source(string OwnerId, int Row, string? MessageId, string Role, string Id, string Path,
        string Name, string MediaType, long Size, string? JobId);

    internal sealed record Target(NarrationTarget Scene, int Number, string Title, string? Activation,
        string PinId, string PinDigest, int? PinIndex);

    internal sealed record Wave(string Sha256, int Size, int Frames, int Rate, int Channels)
    {
        internal double DurationSeconds => (double)Frames / Rate;
        internal bool Matches(StoryNarrationReceipt receipt) => receipt.Sha256 == Sha256 && receipt.SizeBytes == Size
            && receipt.Frames == Frames && receipt.SampleRate == Rate && receipt.Channels == Channels;
    }

    internal static Source? CaptureSource(Conversation chat, ChatMessage row, ChatAttachment asset) =>
        IsOrdinary(chat) && LocalStoryboardRenderArchive.IsCanonicalId(asset.Id)
            && !string.IsNullOrEmpty(asset.LocalPath) && Path.IsPathFullyQualified(asset.LocalPath)
            && string.Equals(Path.GetExtension(asset.LocalPath), ".wav", StringComparison.OrdinalIgnoreCase)
            && asset.MediaType is ("audio/wav" or "audio/x-wav")
            && asset.SizeBytes is >= PaRuX.Contracts.StoryCanonicalPcm.MinimumBytes and <= StoryNarrationWav.MaximumBytes
            ? ExactSource(chat, asset.Id, asset.LocalPath, row, asset) : null;

    internal static bool MatchesSource(Conversation chat, Source source) =>
        IsOrdinary(chat) && ExactSource(chat, source.Id, source.Path) == source;

    private static Source? ExactSource(Conversation chat, string id, string path,
        ChatMessage? expectedRow = null, ChatAttachment? expectedAsset = null)
    {
        Source? match = null;
        for (int i = 0; i < chat.Messages.Count; i++)
        {
            var row = chat.Messages[i];
            foreach (var asset in row.Attachments ?? [])
            {
                if (!string.Equals(asset.Id, id, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(asset.LocalPath, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (match is not null || asset.Id != id || asset.LocalPath != path
                    || expectedRow is not null && !ReferenceEquals(row, expectedRow)
                    || expectedAsset is not null && !ReferenceEquals(asset, expectedAsset)
                    || row.Role is not ("user" or "assistant") || row.IsError || row.IsStreaming
                    || row.TextInterruption is not null || row.SwitchedToUncensored
                    || row.CharacterReferenceAction is not null
                    || row.CharacterReferenceOwnerId is { } recorded && recorded != chat.Id
                    || row.MessageId is { } messageId && (!LocalStoryboardRenderArchive.IsCanonicalId(messageId)
                        || chat.Messages.Count(item => item.MessageId == messageId) != 1)
                    || asset.MediaJobId is not null && (asset.MediaJobId != row.MediaJobId
                        || row.MediaJobState != ChatMediaJobReconciler.Completed)
                    || row.MediaJobId is not null && (row.MediaJobId != asset.MediaJobId
                        || row.MediaJobState != ChatMediaJobReconciler.Completed)) return null;
                match = new(chat.Id, i, row.MessageId, row.Role, asset.Id, asset.LocalPath, asset.FileName,
                    asset.MediaType, asset.SizeBytes, asset.MediaJobId);
            }
        }
        return match;
    }

    internal static Target? CaptureTarget(Conversation chat, int number)
    {
        if (!IsOrdinary(chat) || HasActiveStoryJobs(chat)
            || ReadStoryboard(chat) is not { ScopeId: { } scope } board
            || NumberedScene(board, number) is not { } scene
            || CaptureVacantNarrationTarget(chat, number) is not { } target || target.ScopeId != scope
            || CurrentComicPin(chat) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinHash } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(pinHash)
            || chat.Messages.Count(row => row.MessageId == pinId) != 1) return null;
        return new(target, number, scene.Title, board.ReopenedById, pinId, pinHash, pin.CharacterReferenceIndex);
    }

    internal static async Task<(Wave Review, StoryNarrationWav.Audio Audio)?> VerifyAsync(Source source, Stream held,
        Func<bool> ownsView, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ownsView() || !held.CanRead || !held.CanSeek || held.Position != 0
            || source.Size is < PaRuX.Contracts.StoryCanonicalPcm.MinimumBytes or > StoryNarrationWav.MaximumBytes
            || held.Length != source.Size) return null;
        var bytes = new byte[(int)source.Size];
        if (await held.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct) != bytes.Length
            || await held.ReadAsync(new byte[1], ct) != 0 || !ownsView() || held.Length != source.Size) return null;
        var audio = StoryNarrationWav.Parse(bytes);
        // Keep the exact existing canonical PCM bytes. This is not a transform
        // or a metadata-stripping conversion for a different WAV.
        if (!audio.Bytes.AsSpan().SequenceEqual(bytes)) return null;
        ct.ThrowIfCancellationRequested();
        return (new(Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, audio.Frames, audio.Rate, audio.Channels), audio);
    }

    private static bool IsOrdinary(Conversation chat) => !chat.IsIncognito && chat.ParentConversationId is null
        && chat.ParentMessageId is null && LocalStoryboardRenderArchive.IsCanonicalId(chat.Id) && chat.Messages.Count <= 10_000;
}
