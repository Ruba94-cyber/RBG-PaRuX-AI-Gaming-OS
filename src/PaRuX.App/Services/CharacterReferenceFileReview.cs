using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using PaRuX.Contracts;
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

    internal static int? CheckReferenceNumber(string? command)
    {
        if (command is null || command.Length > 90) return null;
        string text = command.Trim().TrimEnd('.', '!').Trim();
        const string english = "check character reference ";
        const string italian = "controlla il riferimento ", suffix = " del personaggio";
        ReadOnlySpan<char> number;
        if (text.StartsWith(english, StringComparison.OrdinalIgnoreCase))
            number = text.AsSpan(english.Length);
        else if (text.StartsWith(italian, StringComparison.OrdinalIgnoreCase)
            && text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && text.Length >= italian.Length + suffix.Length)
            number = text.AsSpan(italian.Length, text.Length - italian.Length - suffix.Length);
        else return null;
        if (number.Length is < 1 or > 2) return null;
        int result = 0;
        foreach (char digit in number)
        {
            if (!char.IsAsciiDigit(digit)) return null;
            result = result * 10 + digit - '0';
        }
        return result;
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
        Func<bool> ownsView, CancellationToken ct, int? number = null)
    {
        bool Current() => !ct.IsCancellationRequested && ownsView() && StillMatches();
        if (!Current()) return null;
        if (number.HasValue && !_sources.Any(slot => slot.Slot.Number == number.Value))
            return Array.Empty<Result>();

        var result = new List<Result>(number.HasValue ? 1 : _sources.Length);
        foreach (Source slot in _sources)
        {
            if (number.HasValue && number.Value != slot.Slot.Number) continue;
            if (!Current()) return null;
            bool matched = false;
            ChatAttachment frozen = slot.Copy();
            try
            {
                if (IsOrdinaryManagedReference(frozen, attachments, generatedImages) && Current())
                {
                    string digest = await CaptureDigestAsync(frozen, _limit, ct);
                    if (!Current()) return null;
                    matched = IsOrdinaryManagedReference(frozen, attachments, generatedImages)
                        && string.Equals(digest, slot.Digest, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Missing/unreadable/invalid and changed are all non-matches.
                // Underlying paths and exceptions never enter the review output.
            }
            if (!Current()) return null;
            result.Add(new(slot.Slot, matched));
        }
        return Current() ? result : null;
    }
    internal enum VideoHeaderStatus { SavedPinUnavailable, FileUnconfirmed, SizeUnsupported, HeaderUnsupported, Observed }

    internal sealed record VideoHeaderResult(VideoHeaderStatus Status, VideoStartImageHeader.ImageInfo? Header = null);

    internal sealed class VideoHeaderReview(VideoHeaderResult result, Func<bool> ownsReview, FileStream? held = null) : IDisposable
    {
        private bool _disposed;
        internal VideoHeaderResult Result { get; } = result;
        internal bool IsCurrent() => !_disposed && ownsReview();
        public void Dispose()
        {
            _disposed = true;
            held?.Dispose();
        }
    }

    private Source? ActiveVideoSource()
    {
        if (_owner.IsIncognito || _owner.ParentConversationId is not null || _owner.ParentMessageId is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(_pinId)
            || _owner.Messages.Count(message => string.Equals(message.MessageId, _pinId, StringComparison.OrdinalIgnoreCase)) != 1
            || _pin.IsError || _pin.IsStreaming || _pin.CharacterStorySceneId is not null || _pin.CharacterStoryScopeId is not null
            || _pin.CharacterStoryLifecycleParentId is not null || _pin.ComicStory is not null
            || !StillMatches())
            return null;
        return _sources.SingleOrDefault(source => source.Slot.Active);
    }

    internal bool CanReviewActiveVideoInput() => ActiveVideoSource() is not null;

    internal async Task<VideoHeaderReview?> CheckActiveVideoInputAsync(string attachments, string generatedImages,
        Func<bool> ownsView, Func<string, Conversation?> readSaved, CancellationToken ct,
        Func<string, FileStream>? open = null)
    {
        if (!ownsView() || ct.IsCancellationRequested || ActiveVideoSource() is not { } exact) return null;
        bool Live() => !ct.IsCancellationRequested && ownsView() && exact == ActiveVideoSource();
        bool Saved()
        {
            if (!Live() || readSaved(_ownerId) is not { } saved || saved.Id != _ownerId
                || CurrentComicPin(saved) is not { } savedPin
                || Capture(saved, savedPin, _limit) is not { } snapshot || snapshot._pinId != _pinId
                || snapshot.ActiveVideoSource() is not { } copy) return false;
            // Do not match object references across serialization. The exact
            // latest marker, active slot, and immutable admitted fields agree by value.
            return exact.Slot == copy.Slot && exact.Id == copy.Id && exact.Name == copy.Name
                && exact.Path == copy.Path && exact.MediaType == copy.MediaType && exact.Size == copy.Size
                && exact.JobId == copy.JobId
                && string.Equals(exact.Digest, copy.Digest, StringComparison.OrdinalIgnoreCase) && Live();
        }
        if (!Saved()) return Live() ? new(new(VideoHeaderStatus.SavedPinUnavailable), Live) : null;

        var frozen = exact.Copy();
        FileStream? held = null;
        try
        {
            if (!VideoStartImageUpload.IsAllowedSize(exact.Size))
                return new(new(VideoHeaderStatus.SizeUnsupported), Saved);
            if (!IsOrdinaryManagedReference(frozen, attachments, generatedImages) || !Live())
                return Live() ? new(new(VideoHeaderStatus.FileUnconfirmed), Saved) : null;
            held = (open ?? StoryNarrationWav.OpenOrdinaryWindowsStageRead)(exact.Path);
            if (held.Length != exact.Size)
                return new(new(VideoHeaderStatus.FileUnconfirmed), Saved);
            var bytes = new byte[(int)exact.Size];
            await held.ReadExactlyAsync(bytes, ct);
            if (!Live()) return null;
            if (await held.ReadAsync(new byte[1], ct) != 0
                || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(exact.Digest)))
                return Live() ? new(new(VideoHeaderStatus.FileUnconfirmed), Saved) : null;
            if (!Saved() || !IsOrdinaryManagedReference(frozen, attachments, generatedImages)) return null;

            VideoStartImageHeader.ImageInfo? observed = VideoStartImageHeader.TryReadInfo(bytes);
            if (observed is not { } header
                || header.Width is < VideoStartImageHeader.MinimumSide or > VideoStartImageHeader.MaximumSide
                || header.Height is < VideoStartImageHeader.MinimumSide or > VideoStartImageHeader.MaximumSide
                || !string.Equals(exact.MediaType, "image/" + header.Format, StringComparison.OrdinalIgnoreCase)
                || header.Format == "png" && !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(
                    bytes, VideoStartImageUpload.MaximumBytes, ct))
                return Live() ? new(new(VideoHeaderStatus.HeaderUnsupported), Saved) : null;
            if (!Live()) return null;
            var review = new VideoHeaderReview(new(VideoHeaderStatus.Observed, header), Saved, held);
            held = null; // The view holds the same ordinary handle through the result dialog.
            return review;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Live() ? new(new(VideoHeaderStatus.FileUnconfirmed), Saved) : null;
        }
        finally { held?.Dispose(); }
    }

    internal static bool IsOrdinaryManagedReference(ChatAttachment image, string attachments, string generatedImages)
    {
        if (!Path.IsPathFullyQualified(image.LocalPath) || image.LocalPath.StartsWith(@"\", StringComparison.Ordinal)
            || image.LocalPath.StartsWith("//", StringComparison.Ordinal)) return false;
        string path = Path.GetFullPath(image.LocalPath);
        string? parent = Path.GetDirectoryName(path);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (parent is null || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)
            || !(string.Equals(parent, Path.GetFullPath(attachments), comparison)
                || string.Equals(parent, Path.GetFullPath(generatedImages), comparison))
            || (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType
                is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            return false;
        return CorporatePackagePathObservation.InspectDirectoryChain(parent) == DirectoryObservation.Ordinary
            && (File.GetAttributes(path) & (CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory)) == 0;
    }

}
