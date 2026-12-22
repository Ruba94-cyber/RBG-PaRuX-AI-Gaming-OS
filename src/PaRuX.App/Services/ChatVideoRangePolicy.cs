using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal readonly record struct ChatVideoRange(TimeSpan Start, TimeSpan End)
{
    internal TimeSpan Length => End - Start;
    internal bool HasEnded(TimeSpan current) => current >= End;
    internal ChatVideoRangePlaybackDecision ObservePlayback(TimeSpan current, bool ownsRange, ref bool enteredRange)
    {
        if (!ownsRange) return ChatVideoRangePlaybackDecision.Pause;
        if (HasEnded(current))
            return enteredRange ? ChatVideoRangePlaybackDecision.ClampEnd : ChatVideoRangePlaybackDecision.Pause;
        // WinRT may report the old playhead while the original seek is still
        // pending. A lower-bound exit is conclusive only after an in-range sample.
        if (current < Start)
            return enteredRange ? ChatVideoRangePlaybackDecision.Pause : ChatVideoRangePlaybackDecision.Continue;
        enteredRange = true;
        return ChatVideoRangePlaybackDecision.Continue;
    }
}

internal enum ChatVideoRangePlaybackDecision { Continue, Pause, ClampEnd }

/// <summary>The cut context window is only a playback review, never a new range selection.</summary>
internal readonly record struct ChatVideoCutContext
{
    private ChatVideoCutContext(TimeSpan duration, ChatVideoRange marks, TimeSpan cut, ChatVideoRange window) =>
        (Duration, Marks, Cut, Window) = (duration, marks, cut, window);

    internal TimeSpan Duration { get; }
    internal ChatVideoRange Marks { get; }
    internal TimeSpan Cut { get; }
    internal ChatVideoRange Window { get; }

    internal static ChatVideoCutContext? Capture(TimeSpan duration, string start, string end, bool atStart)
    {
        if (ChatVideoRangePolicy.ResolveEdits(duration, start, end) is not { } marks) return null;
        TimeSpan cut = atStart ? marks.Start : marks.End;
        var context = TimeSpan.FromSeconds(1);
        // Report only at the precision shown in the review, without crossing a
        // decoder end that may include a fractional millisecond.
        var visibleEnd = TimeSpan.FromTicks(duration.Ticks - duration.Ticks % TimeSpan.TicksPerMillisecond);
        TimeSpan first = cut > context ? cut - context : TimeSpan.Zero;
        TimeSpan last = cut + context < visibleEnd ? cut + context : visibleEnd;
        return ChatVideoRangePolicy.Resolve(duration, first, last) is { } window
            ? new(duration, marks, cut, window) : null;
    }

    // Each decoder action can retire the current clip even if the replacement
    // reports the same duration. Authorize every action against actual ownership.
    internal bool TryStart(Func<bool> ownsReview, Func<TimeSpan> readDuration,
        Action pause, Action<TimeSpan> seek, Action play)
    {
        if (!ChatVideoRangePolicy.SupportsDuration(Duration)) return false;
        TimeSpan reviewed = Duration;
        bool Current() => ownsReview() && readDuration() == reviewed && ownsReview();
        try
        {
            if (!Current()) return false;
            pause();
            if (!Current()) return false;
            seek(Window.Start);
            if (!Current()) return false;
            play();
            return Current();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    internal bool ContainsPlaybackPosition(TimeSpan position) => position >= Window.Start && position < Window.End;
}

internal readonly record struct ChatVideoClipRequest(ChatVideoRange Range, bool RemoveAudio, TimeSpan ReviewedDuration);

internal readonly record struct ChatVideoFrameRequest(TimeSpan Position, TimeSpan Duration, int Width, int Height);

/// <summary>One temporary mark pair, not a second selection or a save request.</summary>
internal readonly record struct ChatVideoKeptMarks
{
    private ChatVideoKeptMarks(TimeSpan duration, ChatVideoRange range) => (Duration, Range) = (duration, range);

    internal TimeSpan Duration { get; }
    internal ChatVideoRange Range { get; }

    internal static ChatVideoKeptMarks? Keep(TimeSpan duration, ChatVideoRange? range) =>
        range is { } pair && pair.Start.Ticks % TimeSpan.TicksPerMillisecond == 0 &&
        pair.End.Ticks % TimeSpan.TicksPerMillisecond == 0 &&
        ChatVideoRangePolicy.Resolve(duration, pair.Start, pair.End) == pair ? new(duration, pair) : null;

    internal ChatVideoRange? Restore(TimeSpan duration, ChatVideoRange? current) =>
        duration == Duration && current != Range && Keep(duration, Range) == this ? Range : null;

    internal ChatVideoMarkComparison? Compare(TimeSpan duration, ChatVideoRange? current) =>
        duration == Duration && Keep(duration, Range) == this && Keep(duration, current) is { } active
            && active.Range != Range ? new(this, active) : null;
}

/// <summary>Identity captured from an already verified, recorded MP4; no file or conversation object is retained.</summary>
internal readonly record struct ChatStoryClipMarksKey(string Scope, string? Activation, string? PreviousEdit,
    int Order, string Scene, string Revision, string Job, string Attachment, long SizeBytes, string Sha256,
    string StartImageSha256);

/// <summary>At most four explicitly kept pairs for the current workspace visit. No source access or automatic selection.</summary>
internal sealed class ChatStoryClipKeptMarks
{
    private const int Capacity = 4;
    private readonly List<(ChatStoryClipMarksKey Key, ChatVideoKeptMarks Marks)> _saved = new(Capacity);
    private object _visit = new();

    internal object Visit
    {
        get { lock (_saved) return _visit; }
    }

    internal void Retire()
    {
        lock (_saved)
        {
            _visit = new();
            _saved.Clear();
        }
    }

    internal ChatVideoKeptMarks? Read(object visit, ChatStoryClipMarksKey key, TimeSpan duration)
    {
        lock (_saved)
        {
            if (!ReferenceEquals(_visit, visit)) return null;
            int index = _saved.FindIndex(entry => entry.Key == key);
            if (index < 0) return null;
            var marks = _saved[index].Marks;
            return marks.Duration == duration && ChatVideoKeptMarks.Keep(duration, marks.Range) == marks ? marks : null;
        }
    }

    internal bool Keep(object visit, ChatStoryClipMarksKey key, ChatVideoKeptMarks marks)
    {
        if (ChatVideoKeptMarks.Keep(marks.Duration, marks.Range) != marks) return false;
        lock (_saved)
        {
            if (!ReferenceEquals(_visit, visit)) return false;
            int index = _saved.FindIndex(entry => entry.Key == key);
            if (index >= 0) _saved.RemoveAt(index);
            else if (_saved.Count == Capacity) _saved.RemoveAt(0);
            _saved.Add((key, marks));
            return true;
        }
    }
}

/// <summary>Two valid mark pairs from the same timeline; deltas are current minus kept.</summary>
internal readonly record struct ChatVideoMarkComparison(ChatVideoKeptMarks Kept, ChatVideoKeptMarks Current)
{
    internal TimeSpan StartDelta => Current.Range.Start - Kept.Range.Start;
    internal TimeSpan EndDelta => Current.Range.End - Kept.Range.End;
    internal TimeSpan LengthDelta => Current.Range.Length - Kept.Range.Length;
}

/// <summary>One reversible calculation over a valid pair's actual text in a single video preview.</summary>
internal readonly record struct ChatVideoCalculatedMarksUndo
{
    private ChatVideoCalculatedMarksUndo(TimeSpan duration, string previousStart, string previousEnd,
        string replacementStart, string replacementEnd) =>
        (Duration, PreviousStart, PreviousEnd, ReplacementStart, ReplacementEnd) =
        (duration, previousStart, previousEnd, replacementStart, replacementEnd);

    private TimeSpan Duration { get; }
    private string PreviousStart { get; }
    private string PreviousEnd { get; }
    private string ReplacementStart { get; }
    private string ReplacementEnd { get; }

    internal static ChatVideoCalculatedMarksUndo? Capture(TimeSpan duration, string previousStart, string previousEnd,
        string replacementStart, string replacementEnd) =>
        ChatVideoRangePolicy.ResolveEdits(duration, previousStart, previousEnd) is { } previous
        && ChatVideoRangePolicy.ResolveEdits(duration, replacementStart, replacementEnd) is { } replacement
        && previous != replacement ? new(duration, previousStart, previousEnd, replacementStart, replacementEnd) : null;

    internal (string Start, string End)? Restore(TimeSpan duration, string start, string end) =>
        duration == Duration && start == ReplacementStart && end == ReplacementEnd
        && Capture(duration, PreviousStart, PreviousEnd, start, end) == this ? (PreviousStart, PreviousEnd) : null;

    internal (string Start, string End)? Reapply(TimeSpan duration, string start, string end) =>
        duration == Duration && start == PreviousStart && end == PreviousEnd
        && Capture(duration, start, end, ReplacementStart, ReplacementEnd) == this ? (ReplacementStart, ReplacementEnd) : null;
}

/// <summary>One initiating visual visit. A retired picker or preview cannot be revived.</summary>
internal sealed class ChatVideoReviewLifetime(Func<bool> ownsView) : IDisposable
{
    private int _retired;
    private Action? _onRetired;
    private Action? _detach;
    internal Action? Detach { set => _detach = value; }
    internal bool IsCurrent => Volatile.Read(ref _retired) == 0 && ownsView();

    internal async Task<T?> ReadIfCurrentAsync<T>(Func<Task<T?>> read) where T : class
    {
        if (!IsCurrent) return null;
        T? result = await read();
        return IsCurrent ? result : null;
    }

    internal void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0)
            Interlocked.Exchange(ref _onRetired, null)?.Invoke();
    }

    // One preview registers release. Retire can happen while its decoder is being prepared.
    internal void ReleaseOnRetire(Action release)
    {
        Volatile.Write(ref _onRetired, release);
        if (Volatile.Read(ref _retired) != 0)
            Interlocked.Exchange(ref _onRetired, null)?.Invoke();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _retired, 1);
        Interlocked.Exchange(ref _onRetired, null);
        Interlocked.Exchange(ref _detach, null)?.Invoke();
    }
}

internal static class ChatVideoRangePolicy
{
    internal const int MaximumFrameDimension = 1920;
    internal const long MaximumFrameBytes = 16L * 1024 * 1024;
    internal const long MaximumClipBytes = 256L * 1024 * 1024;

    internal static ChatVideoFrameRequest? ResolveFrame(TimeSpan duration, TimeSpan position, uint width, uint height)
    {
        if (!SupportsDuration(duration) || position < TimeSpan.Zero || position >= duration || width == 0 || height == 0)
            return null;
        // Set only the longest side: the local extractor preserves the aspect ratio.
        return width >= height
            ? new(position, duration, (int)Math.Min(width, (uint)MaximumFrameDimension), 0)
            : new(position, duration, 0, (int)Math.Min(height, (uint)MaximumFrameDimension));
    }

    internal static ChatVideoFrameRequest? ResolveFrameAtMark(TimeSpan duration, TimeSpan playhead, string? mark,
        uint width, uint height)
    {
        if (string.IsNullOrEmpty(mark)) return ResolveFrame(duration, playhead, width, height);
        // The frame field is independent of the clip bounds. Invalid explicit input
        // is not a request to save the different frame currently at the playhead.
        return ResolveFramePreviewPosition(duration, mark) is { } position
            ? ResolveFrame(duration, position, width, height) : null;
    }

    // A frame request is about the mark on the clicked control, or one
    // observed playhead when that exact mark was blank. Revalidate it around
    // the same decoder's reads; a newly typed mark cannot replace it.
    internal static ChatVideoFrameRequest? CaptureReviewedFrameRequest(TimeSpan duration, string? mark,
        Func<bool> ownsExactMark, Func<TimeSpan> readDuration, Func<TimeSpan> readPosition,
        Func<(uint Width, uint Height)> readSize)
    {
        if (!SupportsDuration(duration)) return null;
        bool followsPlayhead = string.IsNullOrEmpty(mark);
        TimeSpan? typed = followsPlayhead ? null : ResolveFramePreviewPosition(duration, mark);
        if (!followsPlayhead && typed is null) return null;
        try
        {
            if (!ownsExactMark() || readDuration() != duration || !ownsExactMark()) return null;
            TimeSpan position = typed ?? readPosition();
            if (position < TimeSpan.Zero || position >= duration || !ownsExactMark()) return null;
            var (width, height) = readSize();
            return ownsExactMark() && readDuration() == duration && ownsExactMark()
                ? ResolveFrame(duration, position, width, height) : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // A blank mark follows the playhead for export, but has no explicit seek target.
    // Unlike the clip's end mark, a frame cannot be requested at the exact end.
    internal static TimeSpan? ResolveFramePreviewPosition(TimeSpan duration, string? mark) =>
        SupportsDuration(duration) && ParseTimelineMark(mark) is { } position && position < duration ? position : null;

    internal static string? FrameMarkAtPlayhead(TimeSpan duration, TimeSpan playhead) =>
        SupportsDuration(duration) && playhead >= TimeSpan.Zero && playhead < duration
            ? FormatMark(playhead) : null;

    // The result is a single position observed inside the current decoder's
    // exact duration and ownership bracket, not inferred from old UI fields.
    internal static TimeSpan? CaptureReviewedPlayhead(TimeSpan duration, Func<bool> isCurrent,
        Func<TimeSpan> readDuration, Func<TimeSpan> readPosition)
    {
        try
        {
            if (!SupportsDuration(duration) || !isCurrent() || readDuration() != duration || !isCurrent())
                return null;
            TimeSpan position = readPosition();
            return position >= TimeSpan.Zero && position <= duration && isCurrent()
                && readDuration() == duration && isCurrent() ? position : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // Clip boundaries use the visible millisecond precision. A single
    // initial mark is allowed only where a minimum-length range can fit.
    internal static string? ClipMarkAtPlayhead(TimeSpan duration, TimeSpan playhead, bool start, string? opposite)
    {
        if (!SupportsDuration(duration) || playhead < TimeSpan.Zero || playhead > duration) return null;
        string mark = FormatMark(playhead);
        TimeSpan? position = ParseMark(mark);
        if (position is null) return null;
        if (string.IsNullOrWhiteSpace(opposite))
        {
            var possible = start ? Resolve(duration, position, ResolveWholeTimeline(duration)?.End)
                : Resolve(duration, TimeSpan.Zero, position);
            return possible is null ? null : mark;
        }
        return (start ? ResolveEdits(duration, mark, opposite) : ResolveEdits(duration, opposite, mark)) is not null
            ? mark : null;
    }

    internal static (string Start, string End)? ResolveFrameAsClipBoundary(TimeSpan duration,
        string? frame, string? currentStart, string? currentEnd, bool start)
    {
        if (ResolveFramePreviewPosition(duration, frame) is not { } exact) return null;
        string? opposite = start ? currentEnd : currentStart;
        if (opposite is null || ClipMarkAtPlayhead(duration, exact, start, opposite) is not { } mark) return null;
        string nextStart = start ? mark : opposite, nextEnd = start ? opposite : mark;
        var proposed = ResolveEdits(duration, nextStart, nextEnd);
        return proposed is not null && proposed != ResolveEdits(duration, currentStart, currentEnd)
            ? (nextStart, nextEnd) : null;
    }

    private static bool ReviewedTimelineMatches(TimeSpan reviewed, TimeSpan actual) =>
        SupportsDuration(reviewed) && SupportsDuration(actual)
        && Math.Abs((actual - reviewed).Ticks) <= TimeSpan.TicksPerMillisecond * 150;

    internal static bool MatchesFrameTimeline(ChatVideoFrameRequest request, TimeSpan actualDuration) =>
        ReviewedTimelineMatches(request.Duration, actualDuration)
        && request.Position >= TimeSpan.Zero && request.Position < request.Duration && request.Position < actualDuration
        && ((request.Width is > 0 and <= MaximumFrameDimension && request.Height == 0)
            || (request.Height is > 0 and <= MaximumFrameDimension && request.Width == 0));

    internal static bool SupportsFrameOutput(uint width, uint height) =>
        width is > 0 and <= MaximumFrameDimension && height is > 0 and <= MaximumFrameDimension;
    internal static bool IsOrdinaryWindowsMp4Path(string path) => path.Length >= 8
        && (path[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z') && path[1] == ':'
        && (path[2] is '\\' or '/') && path.IndexOf(':', 2) < 0
        && path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    // Metadata only: fail before opening an observed redirect or deferred file.
    // This does not certify local residency or lock path identity.
    internal static bool HasOrdinarySourceMetadata(string fullPath, Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        string? parent = Path.GetDirectoryName(fullPath);
        return parent is not null
            && CorporatePackagePathObservation.InspectDirectoryChain(parent, readAttributes) == DirectoryObservation.Ordinary
            && (readAttributes(fullPath) & (CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory)) == 0;
    }

    internal const int Mp4InspectionBytes = 16;

    // This verifies the first ISO base-media file-type box envelope, not the codec or tracks.
    internal static bool HasPlausibleMp4TypeBox(ReadOnlySpan<byte> prefix, long fileLength)
    {
        if (prefix.Length < Mp4InspectionBytes || fileLength < 24 || !prefix.Slice(4, 4).SequenceEqual("ftyp"u8))
            return false;
        uint encodedSize = BinaryPrimitives.ReadUInt32BigEndian(prefix);
        int header = encodedSize == 1 ? 16 : 8;
        ulong size = encodedSize == 1 ? BinaryPrimitives.ReadUInt64BigEndian(prefix[8..]) : encodedSize;
        // Major brand and minor version occupy eight payload bytes. Other brand
        // fields are four bytes each. Real media needs at least another box header.
        return size >= (ulong)header + 8 && size <= (ulong)(fileLength - 8)
            && ((size - (ulong)header) & 3) == 0;
    }

    internal static bool SupportsDuration(TimeSpan duration) =>
        duration >= TimeSpan.FromMilliseconds(100) && duration <= TimeSpan.FromHours(2);

    internal static bool CanExport(ChatVideoRange range) => range.Start >= TimeSpan.Zero
        && range.End > range.Start && range.End <= TimeSpan.FromHours(2)
        && range.Length >= TimeSpan.FromMilliseconds(300) && range.Length <= TimeSpan.FromMinutes(2);

    internal static ChatVideoClipRequest? ResolveClipRequest(TimeSpan duration, ChatVideoRange? range, bool removeAudio) =>
        range is { } selected && CanExport(selected) && Resolve(duration, selected.Start, selected.End) == selected
            ? new(selected, removeAudio, duration) : null;

    // The same preview decoder must still describe the exact timeline from
    // which the visible marks were reviewed. The separate export decoder may
    // still use its existing bounded cross-decoder tolerance.
    internal static ChatVideoClipRequest? CaptureReviewedClipRequest(TimeSpan reviewedDuration,
        string startMark, string endMark, bool removeAudio, Func<bool> ownsExactSelection,
        Func<TimeSpan> readPreviewDuration)
    {
        if (ResolveClipRequest(reviewedDuration, ResolveEdits(reviewedDuration, startMark, endMark), removeAudio)
            is not { } selected) return null;
        try
        {
            return ownsExactSelection() && readPreviewDuration() == reviewedDuration && ownsExactSelection()
                && readPreviewDuration() == reviewedDuration && ownsExactSelection() ? selected : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    internal static bool MatchesClipTimeline(ChatVideoClipRequest request, TimeSpan actualDuration) =>
        ReviewedTimelineMatches(request.ReviewedDuration, actualDuration)
        && CanExport(request.Range)
        && Resolve(request.ReviewedDuration, request.Range.Start, request.Range.End) == request.Range
        && Resolve(actualDuration, request.Range.Start, request.Range.End) == request.Range;

    // Track presence is decoder metadata, not proof of audio samples, synchronization,
    // or preservation of individual channels when the composition mixes tracks.
    internal static bool? ExpectedClipAudio(ChatVideoClipRequest request, int? sourceTracks) =>
        request.RemoveAudio ? false : sourceTracks is >= 0 ? sourceTracks > 0 : null;

    internal static bool MatchesClipOutput(ChatVideoClipRequest request, TimeSpan actualDuration, long bytes,
        bool? expectAudio, int? outputTracks) =>
        bytes is > 0 and <= MaximumClipBytes && DurationMatches(request.Range, actualDuration)
        && (!request.RemoveAudio || expectAudio == false)
        && (expectAudio switch { true => outputTracks is > 0, false => outputTracks == 0, null => false });

    internal static bool DurationMatches(ChatVideoRange range, TimeSpan outputDuration)
    {
        if (!CanExport(range) || outputDuration <= TimeSpan.Zero) return false;
        long requestedTicks = range.Length.Ticks;
        // The fixed tolerance could accept half of a very short reviewed trim.
        // Keep the existing ceiling, but limit shorter requests to 20% drift.
        long toleranceTicks = Math.Min(150L * TimeSpan.TicksPerMillisecond, requestedTicks / 5);
        return Math.Abs(outputDuration.Ticks - requestedTicks) <= toleranceTicks;
    }

    internal static string FormatMark(TimeSpan mark) =>
        (mark.Ticks / TimeSpan.TicksPerMillisecond / 1000m).ToString("0.000", CultureInfo.InvariantCulture);

    // One decimal separator (dot or comma), no grouping, signs, or exponent.
    // The limit and integer arithmetic make the conversion exact and bounded.
    internal static TimeSpan? ParseMark(string? text)
    {
        if (text is null || text.Length is < 1 or > 8) return null;
        int whole = 0, milliseconds = 0, wholeDigits = 0, fractionalDigits = 0;
        bool fractional = false;
        foreach (char ch in text)
        {
            if (ch is '.' or ',')
            {
                if (fractional || wholeDigits == 0) return null;
                fractional = true;
            }
            else if (ch is >= '0' and <= '9')
            {
                if (fractional)
                {
                    if (++fractionalDigits > 3) return null;
                    milliseconds = milliseconds * 10 + ch - '0';
                }
                else
                {
                    if (++wholeDigits > 4) return null;
                    whole = whole * 10 + ch - '0';
                }
            }
            else return null;
        }
        if (wholeDigits == 0 || (fractional && fractionalDigits == 0)) return null;
        for (; fractionalDigits < 3; fractionalDigits++) milliseconds *= 10;
        int total = whole * 1000 + milliseconds;
        return total <= 7_200_000 ? TimeSpan.FromTicks(total * TimeSpan.TicksPerMillisecond) : null;
    }

    // Absolute positions additionally accept minutes:seconds (with optional milliseconds).
    // Durations and signed shifts continue to use seconds only.
    internal static TimeSpan? ParseTimelineMark(string? text)
    {
        if (text is null) return null;
        int colon = text.IndexOf(':');
        if (colon < 0) return ParseMark(text);
        if (colon is < 1 or > 3 || text.Length - colon is < 3 or > 7) return null;
        ReadOnlySpan<char> seconds = text.AsSpan(colon + 1);
        if (seconds[0] is not (>= '0' and <= '5') || seconds[1] is not (>= '0' and <= '9')
            || (seconds.Length > 2 && seconds[2] is not ('.' or ','))) return null;
        int minutes = 0;
        foreach (char digit in text.AsSpan(0, colon))
        {
            if (digit is not (>= '0' and <= '9')) return null;
            minutes = minutes * 10 + digit - '0';
        }
        if (minutes > 120 || ParseMark(text[(colon + 1)..]) is not { } remainder) return null;
        TimeSpan position = TimeSpan.FromMinutes(minutes) + remainder;
        return position <= TimeSpan.FromHours(2) ? position : null;
    }

    internal static TimeSpan? ResolvePreviewPosition(TimeSpan duration, string? editedMark)
    {
        if (!SupportsDuration(duration) || ParseTimelineMark(editedMark) is not { } target || target > duration)
            return null;
        // The end boundary is valid for a clip, but not a playable frame.
        // Keep the reviewed bound; seek just inside it for preview only.
        return target == duration ? target - TimeSpan.FromTicks(1) : target;
    }

    internal static TimeSpan? ResolvePlayheadNudge(TimeSpan duration, TimeSpan playhead, bool forward)
    {
        if (!SupportsDuration(duration) || playhead < TimeSpan.Zero || playhead > duration || (forward && playhead == duration))
            return null;

        long target = Math.Clamp(playhead.Ticks + (forward ? TimeSpan.TicksPerSecond : -TimeSpan.TicksPerSecond),
            0, duration.Ticks - 1);
        return target == playhead.Ticks ? null : TimeSpan.FromTicks(target);
    }

    internal static TimeSpan? ResolveSelectionMidpoint(TimeSpan duration, ChatVideoRange? selected)
    {
        if (selected is not { } range || Resolve(duration, range.Start, range.End) is null)
            return null;

        // Work from the bounded distance, not the sum of absolute positions.
        // This is a preview position, never a saved selection mark.
        return range.Start + TimeSpan.FromTicks(range.Length.Ticks / 2);
    }

    internal static ChatVideoRange? ResolveFromStartAndLength(TimeSpan duration, string? start, string? length)
    {
        if (ParseTimelineMark(start) is not { } from || ParseMark(length) is not { } span) return null;
        // ParseMark bounds both operands to two hours. An exact length that would
        // exceed the source is refused, not silently shortened.
        return Resolve(duration, from, from + span);
    }

    internal static ChatVideoRange? ResolveFromEndAndLength(TimeSpan duration, string? end, string? length)
    {
        if (ParseTimelineMark(end) is not { } to || ParseMark(length) is not { } span) return null;
        // A clip that starts before zero is refused without shifting the reviewed end.
        return Resolve(duration, to - span, to);
    }

    internal static ChatVideoRange? ResizeSelectionAroundMidpoint(TimeSpan duration, ChatVideoRange? selected, string? length)
    {
        if (selected is not { } range || ResolveSelectionMidpoint(duration, range) is not { } midpoint
            || range.Start.Ticks % TimeSpan.TicksPerMillisecond != 0
            || range.End.Ticks % TimeSpan.TicksPerMillisecond != 0
            || ParseMark(length) is not { } span || span == range.Length) return null;

        const long precision = TimeSpan.TicksPerMillisecond;
        long exactStart = midpoint.Ticks - span.Ticks / 2;
        long submillisecond = (exactStart % precision + precision) % precision;
        var earlier = TimeSpan.FromTicks(exactStart - submillisecond);
        // Marks are displayed to a millisecond. If parity differs, either pair
        // is exactly half a millisecond from the old midpoint; prefer earlier
        // unless only the later pair fits. Always preserve the requested length.
        return Resolve(duration, earlier, earlier + span)
            ?? (submillisecond == 0 ? null
                : Resolve(duration, earlier + TimeSpan.FromTicks(precision),
                    earlier + span + TimeSpan.FromTicks(precision)));
    }

    internal static ChatVideoRange? MoveSelectionToPlayhead(TimeSpan duration, ChatVideoRange? selected,
        TimeSpan playhead)
    {
        if (selected is not { } range || Resolve(duration, range.Start, range.End) is null
            || playhead < TimeSpan.Zero || playhead >= duration
            || range.Start.Ticks % TimeSpan.TicksPerMillisecond != 0
            || range.End.Ticks % TimeSpan.TicksPerMillisecond != 0)
            return null;

        // Match the existing Set start button's displayed millisecond precision.
        var start = TimeSpan.FromTicks(playhead.Ticks - playhead.Ticks % TimeSpan.TicksPerMillisecond);
        // Keep the entire selection, or leave both marks unchanged.
        return Resolve(duration, start, start + range.Length);
    }

    internal static ChatVideoRange? MoveSelectionEndToPlayhead(TimeSpan duration, ChatVideoRange? selected,
        TimeSpan playhead)
    {
        if (selected is not { } range || Resolve(duration, range.Start, range.End) is null
            || playhead <= TimeSpan.Zero || playhead > duration
            || range.Start.Ticks % TimeSpan.TicksPerMillisecond != 0
            || range.End.Ticks % TimeSpan.TicksPerMillisecond != 0)
            return null;

        // The end may be at the timeline boundary. Keep its display precision,
        // refuse underflow and never shorten the original reviewed selection.
        var end = TimeSpan.FromTicks(playhead.Ticks - playhead.Ticks % TimeSpan.TicksPerMillisecond);
        return Resolve(duration, end - range.Length, end);
    }

    internal static ChatVideoRange? ShiftSelection(TimeSpan duration, ChatVideoRange? selected, string? seconds)
    {
        if (selected is not { } range || Resolve(duration, range.Start, range.End) is null
            || range.Start.Ticks % TimeSpan.TicksPerMillisecond != 0
            || range.End.Ticks % TimeSpan.TicksPerMillisecond != 0
            || seconds is null || seconds.Length is < 1 or > 9) return null;
        bool negative = seconds[0] == '-';
        string magnitude = seconds[0] is '-' or '+' ? seconds[1..] : seconds;
        if (ParseMark(magnitude) is not { } shift || shift == TimeSpan.Zero) return null;
        if (negative) shift = -shift;
        // ParseMark bounds shifts to two hours. Both marks move by the exact
        // same interval; never clip or silently clamp a move at either edge.
        return Resolve(duration, range.Start + shift, range.End + shift);
    }

    internal static ChatVideoRange? CenterSelectionOnFrameMark(TimeSpan duration, ChatVideoRange? selected,
        string? mark) => ResolveFramePreviewPosition(duration, mark) is { } frame
        ? CenterSelectionAtMillisecond(duration, selected, frame) : null;

    internal static ChatVideoRange? CenterSelectionOnPlayhead(TimeSpan duration, ChatVideoRange? selected,
        TimeSpan playhead)
    {
        if (playhead < TimeSpan.Zero || playhead >= duration) return null;
        // Match Set start and the typed frame marker's displayed millisecond.
        var position = TimeSpan.FromTicks(playhead.Ticks - playhead.Ticks % TimeSpan.TicksPerMillisecond);
        return CenterSelectionAtMillisecond(duration, selected, position);
    }

    private static ChatVideoRange? CenterSelectionAtMillisecond(TimeSpan duration, ChatVideoRange? selected,
        TimeSpan frame)
    {
        if (selected is not { } range || Resolve(duration, range.Start, range.End) is null
            || range.Start.Ticks % TimeSpan.TicksPerMillisecond != 0
            || range.End.Ticks % TimeSpan.TicksPerMillisecond != 0)
            return null;

        long lengthMs = range.Length.Ticks / TimeSpan.TicksPerMillisecond;
        var earlierStart = frame - TimeSpan.FromTicks((lengthMs + 1) / 2 * TimeSpan.TicksPerMillisecond);
        // Odd lengths put the midpoint half a millisecond from the typed mark.
        // Prefer earlier marks, unless only the equally close later pair fits.
        return Resolve(duration, earlierStart, earlierStart + range.Length)
            ?? (lengthMs % 2 == 0 ? null
                : Resolve(duration, earlierStart + TimeSpan.FromMilliseconds(1),
                    earlierStart + range.Length + TimeSpan.FromMilliseconds(1)));
    }

    internal static ChatVideoRange? ResolveWholeTimeline(TimeSpan duration)
    {
        if (!SupportsDuration(duration)) return null;
        // Match the visible mark precision without rounding past the decoded end.
        var end = TimeSpan.FromTicks(duration.Ticks - duration.Ticks % TimeSpan.TicksPerMillisecond);
        return Resolve(duration, TimeSpan.Zero, end);
    }

    internal static ChatVideoRange? ResolveEdits(TimeSpan duration, string? from, string? to) =>
        Resolve(duration, ParseTimelineMark(from), ParseTimelineMark(to));

    internal static ChatVideoRange? Resolve(TimeSpan duration, TimeSpan? start, TimeSpan? end)
    {
        if (!SupportsDuration(duration) || start is not { } from || end is not { } to
            || from < TimeSpan.Zero || to > duration || to <= from || to - from < TimeSpan.FromMilliseconds(100))
            return null;
        return new(from, to);
    }
}
