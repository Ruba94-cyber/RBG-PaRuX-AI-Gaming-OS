using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

/// <summary>Explicit, read-only verification of the currently saved reference files, not media admission.</summary>
internal sealed class CharacterReferenceFileReview
{
    internal sealed record Result(ReferenceReviewRow Slot, bool Matched);
    private sealed record Source(ReferenceReviewRow Slot, ChatAttachment Attachment,
        string Id, string Name, string Path, string MediaType, long Size, string? JobId, string Digest)
    {
        internal ChatAttachment Copy() => new()
        {
            Id = Id, FileName = Name, LocalPath = Path, MediaType = MediaType, SizeBytes = Size, MediaJobId = JobId
        };
    }

    private readonly Conversation _owner;
    private readonly string _ownerId;
    private readonly ChatMessage _pin;
    private readonly string? _pinId;
    private readonly long _limit;
    private readonly Source[] _sources;

    private CharacterReferenceFileReview(Conversation owner, ChatMessage pin, long limit, Source[] sources)
    {
        _owner = owner;
        _ownerId = owner.Id;
        _pin = pin;
        _pinId = pin.MessageId;
        _limit = limit;
        _sources = sources;
    }

    internal static CharacterReferenceFileReview? Capture(Conversation owner, ChatMessage pin, long limit)
    {
        if (owner.IsIncognito || !ReferenceEquals(CurrentComicPin(owner), pin)) return null;
        int position = owner.Messages.FindIndex(message => ReferenceEquals(message, pin));
        if (position < 0 || position != owner.Messages.FindLastIndex(message => ReferenceEquals(message, pin))) return null;
        var review = ReadReferenceReview(owner, limit);
        if (!review.HasPin || review.Rows.Count == 0) return null;

        var sources = new Source[review.Rows.Count];
        for (int i = 0; i < sources.Length; i++)
        {
            ChatAttachment original = pin.Attachments[i];
            sources[i] = new(review.Rows[i], original, original.Id, original.FileName, original.LocalPath,
                original.MediaType, original.SizeBytes, original.MediaJobId,
                pin.CharacterReferenceDigests?[i] ?? pin.CharacterReferenceDigest!);
        }
        return new(owner, pin, limit, sources);
    }

    internal bool StillMatches()
    {
        var current = Capture(_owner, _pin, _limit);
        return current is not null && _ownerId == current._ownerId && _pinId == current._pinId
            && _sources.SequenceEqual(current._sources);
    }

    internal async Task<IReadOnlyList<Result>?> CheckAsync(string attachments, string generatedImages,
        Func<bool> ownsView, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && ownsView() && StillMatches();
        if (!Current()) return null;

        var result = new List<Result>(_sources.Length);
        foreach (Source slot in _sources)
        {
            if (!Current()) return null;
            bool matched = false;
            ChatAttachment frozen = slot.Copy();
            try
            {
                if (IsManagedSource(frozen, attachments, generatedImages) && Current())
                {
                    string digest = await CaptureDigestAsync(frozen, _limit, ct);
                    if (!Current()) return null;
                    matched = IsManagedSource(frozen, attachments, generatedImages)
                        && string.Equals(digest, slot.Digest, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                // Missing/unreadable/invalid and changed are all non-matches.
                // Underlying paths and exceptions never enter the review output.
            }
            if (!Current()) return null;
            result.Add(new(slot.Slot, matched));
        }
        return Current() ? result : null;
    }
}
