using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatSavedShotJoin
{
    internal const int MaximumInputBytes = 16 * 1024 * 1024;
    internal const int MaximumOutputBytes = 16 * 1024 * 1024;
    private const int MaximumVisibleChoices = 12;
    internal const int MaximumInputFrames = 17;
    internal const int FramesPerSecond = JoinedMp4VideoSamples.ShortSilentClock.Fps;
    private const long FrameTicks = TimeSpan.TicksPerSecond / FramesPerSecond;

    internal sealed record Shot(string Owner, int Row, string? Message, string Job, string Attachment,
        string Path, string Display, long Size);
    internal sealed record OrderedPair(Shot First, Shot Second);
    internal sealed record Shape(int Width, int Height, int Frames)
    {
        internal TimeSpan Duration => TimeSpan.FromTicks(Frames * FrameTicks);
    }

    internal static bool IsExplicitCommand(string value) =>
        value.Length <= 80 && !value.Any(char.IsControl) &&
        (string.Equals(value.Trim(), "Join two saved clips", StringComparison.OrdinalIgnoreCase)
         || string.Equals(value.Trim(), "Unisci due clip salvate", StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<Shot> Choices(Conversation chat, string managedFolder)
    {
        if (chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id) || chat.Messages is null or { Count: > 4_096 }
            || chat.Messages.Any(message => message is null)
            || !Path.IsPathFullyQualified(managedFolder) || Path.GetFullPath(managedFolder) != managedFolder)
            return [];

        // One bounded linear inventory, even when a long history contains
        // thousands of retained videos. IDs and aliases are counted globally
        // before selecting the most recent display subset.
        var messageIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var jobs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in chat.Messages)
        {
            Count(messageIds, row.MessageId);
            Count(jobs, row.MediaJobId);
            if (row.Role == "assistant" && row.Attachments is { } entries)
                foreach (var asset in entries)
                    if (asset is not null)
                    {
                        Count(ids, asset.Id);
                        Count(paths, asset.LocalPath);
                    }
        }
        var rows = new List<Shot>();
        for (int i = 0; i < chat.Messages.Count; i++)
        {
            var msg = chat.Messages[i];
            if (msg is not { Role: "assistant", IsStreaming: false, IsError: false, TextInterruption: null,
                    CharacterReferenceAction: null, CharacterStoryScopeId: null, CharacterStorySceneId: null,
                    SwitchedToUncensored: false, MediaChainVideoPending: false, MediaJobKind: "video",
                    MediaJobState: ChatMediaJobReconciler.Completed, Attachments: [var asset] }
                || asset is not { MediaType: "video/mp4", SizeBytes: > 0 and <= MaximumInputBytes }
                || msg.CharacterReferenceOwnerId is { } recorded && recorded != chat.Id
                || !MediaJobReceiptPolicy.IsJobId(msg.MediaJobId) || msg.MediaJobId != asset.MediaJobId
                || !LocalStoryboardRenderArchive.IsCanonicalId(asset.Id) || !IsExactStoredPath(asset.LocalPath, managedFolder)
                || msg.MessageId is { } id && !LocalStoryboardRenderArchive.IsCanonicalId(id)) continue;
            if (msg.MessageId is { } present && messageIds.GetValueOrDefault(present) != 1
                || jobs.GetValueOrDefault(msg.MediaJobId!) != 1 || ids.GetValueOrDefault(asset.Id) != 1
                || paths.GetValueOrDefault(asset.LocalPath) != 1) continue;
            string display = asset.FileName is { Length: > 0 and <= 80 } safe
                && safe.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.') ? safe : "MP4";
            rows.Add(new(chat.Id, i, msg.MessageId, msg.MediaJobId!, asset.Id, asset.LocalPath, display, asset.SizeBytes));
        }
        // Recent retained records only, in their original transcript order.
        return rows.Skip(Math.Max(0, rows.Count - MaximumVisibleChoices)).ToArray();

        static void Count(Dictionary<string, int> values, string? key)
        {
            if (!string.IsNullOrEmpty(key)) values[key] = values.GetValueOrDefault(key) + 1;
        }
    }

    internal static OrderedPair? Capture(Conversation chat, string managedFolder, Shot first, Shot second)
    {
        if (first.Owner != second.Owner || first.Row == second.Row || first.Job == second.Job
            || string.Equals(first.Attachment, second.Attachment, StringComparison.OrdinalIgnoreCase)
            || string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase)) return null;
        var current = Choices(chat, managedFolder);
        return current.Contains(first) && current.Contains(second) ? new(first, second) : null;
    }

    private static bool IsExactStoredPath(string path, string folder)
    {
        try
        {
            return Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path
                && string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(path) == ".mp4"
                && LocalStoryboardRenderArchive.IsCanonicalId(Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static Shape? Measure(int width, int height, uint numerator, uint denominator,
        TimeSpan duration, int? audioTracks, int maxFrames)
    {
        var clock = new JoinedMp4VideoSamples.ShortSilentClock(width, height);
        if (!clock.IsSupported || denominator == 0 || numerator != (long)FramesPerSecond * denominator || audioTracks != 0
            || maxFrames is < 1 or > JoinedMp4VideoSamples.ShortSilentClock.MaximumFrames
            || duration.Ticks <= 0 || duration.Ticks > maxFrames * FrameTicks + TimeSpan.TicksPerMillisecond) return null;
        int closest = (int)((duration.Ticks + FrameTicks / 2) / FrameTicks);
        if (closest is < 1 || closest > maxFrames) return null;
        var shape = new Shape(width, height, closest);
        return MatchesReportedDuration(duration, shape.Duration) ? shape : null;
    }

    // WinRT can report the MP4 movie-clock quantization (e.g. 1063 ms
    // for 17/16 seconds). This never changes the independently verified
    // integer AVC sample count or its exact media/presentation clock.
    internal static bool MatchesReportedDuration(TimeSpan observed, TimeSpan exact, int reportCount = 1) =>
        reportCount is 1 or 2 && observed > TimeSpan.Zero && exact > TimeSpan.Zero
        && (observed >= exact ? observed - exact : exact - observed).Ticks <= reportCount * TimeSpan.TicksPerMillisecond;

    internal static Shape? Combined(Shape first, Shape second) =>
        first.Width == second.Width && first.Height == second.Height
        && first.Frames is > 0 and <= MaximumInputFrames && second.Frames is > 0 and <= MaximumInputFrames
        && new JoinedMp4VideoSamples.ShortSilentClock(first.Width, first.Height).IsSupported
            ? new(first.Width, first.Height, first.Frames + second.Frames) : null;

    /// <summary>One reviewed pair with no replay, seek, or source rebind.
    /// Callbacks are serialized on the UI dispatcher, and the gate is never
    /// reused. An old end event cannot advance a different clip or review.</summary>
    internal sealed class PlaybackReview(Func<bool> owns)
    {
        private bool _open = true, _failed, _openedA, _openedB, _endedA, _endedB;
        private int _playing;
        private bool _observedPlaying;
        internal bool Current => _open && !_failed && owns();
        internal bool CanConfirm => Current && _endedA && _endedB && _playing == 0;
        internal bool CanPlay(int index) => Current && _playing == 0 && (index switch
        {
            1 => _openedA && !_endedA,
            2 => _openedB && _endedA && !_endedB,
            _ => false
        });

        internal void Opened(int index, bool exact)
        {
            if (!Current || index is not (1 or 2)) return;
            if (!exact) { Fail(); return; }
            if (index == 1) _openedA = true;
            else _openedB = true;
        }

        internal bool TryPlay(int index, bool exact)
        {
            if (!CanPlay(index)) return false;
            if (!exact) { Fail(); return false; }
            _playing = index;
            _observedPlaying = false;
            return true;
        }

        internal void ObservedPlaying(int index)
        {
            if (Current && index is 1 or 2 && _playing == index) _observedPlaying = true;
        }

        internal void Ended(int index, bool exact)
        {
            if (!Current || index is not (1 or 2) || _playing != index) return;
            if (!exact || !_observedPlaying) { Fail(); return; }
            if (index == 1) _endedA = true;
            else _endedB = true;
            _playing = 0;
        }

        internal void Fail() => _failed = true;
        internal void Retire() => _open = false;
    }

    internal sealed record CheckedShot(Shape Shape, string Sha256);

    internal static async Task<CheckedShot?> InspectAsync(Stream held, long bytes, Func<bool> owns, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!owns() || !held.CanRead || !held.CanSeek || held.Length != bytes || bytes is < 1 or > MaximumOutputBytes)
            return null;
        var inspected = await CompleteMp4Envelope.InspectShortSilentAsync(held, ct);
        if (!owns() || held.Length != bytes) return null;
        held.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(held, ct));
        return owns() && held.Length == bytes
            ? new(new(inspected.Width, inspected.Height, inspected.Frames), digest) : null;
    }
}
