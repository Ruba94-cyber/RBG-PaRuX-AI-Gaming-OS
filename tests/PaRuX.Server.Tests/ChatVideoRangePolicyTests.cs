using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoRangePolicyTests
{
    [Fact]
    public void Absolute_clock_marks_drive_the_same_trim_and_preview_paths_as_seconds()
    {
        var duration = TimeSpan.FromSeconds(125);
        var edit = ChatVideoRangePolicy.ResolveEdits(duration, "1:03.250", "02:05,000");
        Assert.Equal(new ChatVideoRange(TimeSpan.FromMilliseconds(63250), duration), edit);
        Assert.Equal(duration - TimeSpan.FromTicks(1), ChatVideoRangePolicy.ResolvePreviewPosition(duration, "2:05"));
        Assert.Null(ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, "2:05"));
        Assert.Equal(TimeSpan.FromMilliseconds(124999),
            ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, "2:04.999"));
        Assert.Equal(edit, ChatVideoRangePolicy.ResolveFromStartAndLength(duration, "1:03.25", "61.75"));
        Assert.Equal(edit, ChatVideoRangePolicy.ResolveFromEndAndLength(duration, "2:05", "61.75"));
        Assert.Null(ChatVideoRangePolicy.ResolveFromStartAndLength(duration, "1:03.25", "1:01.750"));
        Assert.Null(ChatVideoRangePolicy.ShiftSelection(duration, edit, "-0:01"));
    }

    [Theory]
    [InlineData("1:2")]
    [InlineData("1:60")]
    [InlineData("1:02.")]
    [InlineData("1:02.0001")]
    [InlineData("1:02,2.1")]
    [InlineData("1:00:00")]
    [InlineData("١:02")]
    [InlineData(" 1:02")]
    [InlineData("120:00.001")]
    public void Invalid_clock_marks_do_not_resolve_on_the_timeline(string input) =>
        Assert.Null(ChatVideoRangePolicy.ResolvePreviewPosition(TimeSpan.FromHours(2), input));

    [Fact]
    public void Exact_two_hour_clock_mark_is_a_trim_end_but_not_a_frame()
    {
        var duration = TimeSpan.FromHours(2);
        Assert.Equal(duration, ChatVideoRangePolicy.ResolveEdits(duration, "119:59.899", "120:00")!.Value.End);
        Assert.Null(ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, "120:00"));
    }

    [Theory]
    [InlineData(0, true, 10_000_000L)]
    [InlineData(0, false, null)]
    [InlineData(2_500_000, false, 0L)]
    [InlineData(15_000_001, false, 5_000_001L)]
    [InlineData(45_000_000, true, 49_999_999L)]
    [InlineData(49_999_999, true, null)]
    [InlineData(50_000_000, false, 40_000_000L)]
    [InlineData(50_000_000, true, null)]
    [InlineData(50_000_001, false, null)]
    [InlineData(-1, true, null)]
    public void Playhead_nudge_is_bounded_and_stays_strictly_inside_the_timeline(int playhead, bool forward, long? expected)
    {
        Assert.Equal(expected, ChatVideoRangePolicy.ResolvePlayheadNudge(TimeSpan.FromSeconds(5),
            TimeSpan.FromTicks(playhead), forward)?.Ticks);
        Assert.Null(ChatVideoRangePolicy.ResolvePlayheadNudge(TimeSpan.Zero, TimeSpan.Zero, forward));
    }

    [Theory]
    [InlineData(@"D:\fixtures\scene.mp4", true)]
    [InlineData("D:/fixtures/scene.MP4", true)]
    [InlineData("scene.mp4", false)]
    [InlineData("/fixtures/scene.mp4", false)]
    [InlineData(@"D:scene.mp4", false)]
    [InlineData(@"D:\fixtures\scene.webm", false)]
    [InlineData(@"\\fileserver\media\scene.mp4", false)]
    public void Direct_preview_requires_an_ordinary_local_mp4_path(string path, bool admitted) =>
        Assert.Equal(admitted, ChatVideoRangePolicy.IsOrdinaryWindowsMp4Path(path));

    [Theory]
    [InlineData(16, 0L, 32L, true)]
    [InlineData(20, 0L, 32L, true)]
    [InlineData(1, 24L, 32L, true)]
    [InlineData(1, 24L, 31L, false)]
    [InlineData(1, 20L, 64L, false)]
    [InlineData(0, 0L, 64L, false)]
    [InlineData(12, 0L, 64L, false)]
    [InlineData(18, 0L, 64L, false)]
    [InlineData(64, 0L, 64L, false)]
    public void File_type_box_needs_a_bounded_regular_or_extended_envelope(
        int encodedSize, long extendedSize, long fileBytes, bool expected)
    {
        Span<byte> header = stackalloc byte[ChatVideoRangePolicy.Mp4InspectionBytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, (uint)encodedSize);
        "ftyp"u8.CopyTo(header[4..]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(header[8..], (ulong)extendedSize);

        Assert.Equal(expected, ChatVideoRangePolicy.HasPlausibleMp4TypeBox(header, fileBytes));
        Assert.False(ChatVideoRangePolicy.HasPlausibleMp4TypeBox(header[..8], fileBytes));
        "free"u8.CopyTo(header[4..]);
        Assert.False(ChatVideoRangePolicy.HasPlausibleMp4TypeBox(header, fileBytes));
    }

    [Theory]
    [InlineData(3840, 2160, 1920, 0)]
    [InlineData(1080, 1920, 0, 1920)]
    [InlineData(720, 480, 720, 0)]
    [InlineData(720, 720, 720, 0)]
    public void Frame_capture_bounds_one_side_without_stretching_or_upscaling(
        int width, int height, int requestedWidth, int requestedHeight)
    {
        var request = ChatVideoRangePolicy.ResolveFrame(TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(1253),
            (uint)width, (uint)height);
        Assert.Equal(new ChatVideoFrameRequest(TimeSpan.FromMilliseconds(1253), TimeSpan.FromSeconds(4),
            requestedWidth, requestedHeight), request);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1,253", 1253)]
    [InlineData("3.999", 3999)]
    [InlineData("4", null)]
    [InlineData("4.001", null)]
    [InlineData("1.2345", null)]
    [InlineData(" ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Marked_frame_preview_uses_only_an_explicit_time_strictly_inside_the_video(
        string? text, int? expectedMilliseconds)
    {
        TimeSpan duration = TimeSpan.FromSeconds(4);
        TimeSpan? expected = expectedMilliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : null;
        Assert.Equal(expected, ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, text));
        if (!string.IsNullOrEmpty(text))
            Assert.Equal(expected, ChatVideoRangePolicy.ResolveFrameAtMark(duration, TimeSpan.FromSeconds(2),
                text, 1920, 1080)?.Position);
        Assert.Null(ChatVideoRangePolicy.ResolveFramePreviewPosition(TimeSpan.Zero, text));
    }

    [Fact]
    public void Frame_capture_refuses_an_invalid_position_or_changed_timeline_and_bounds_output()
    {
        TimeSpan duration = TimeSpan.FromSeconds(4);
        Assert.Null(ChatVideoRangePolicy.ResolveFrame(duration, duration, 1920, 1080));
        Assert.Null(ChatVideoRangePolicy.ResolveFrame(duration, TimeSpan.FromTicks(-1), 1920, 1080));
        Assert.Null(ChatVideoRangePolicy.ResolveFrame(duration, TimeSpan.Zero, 0, 1080));
        Assert.Null(ChatVideoRangePolicy.ResolveFrame(TimeSpan.FromHours(3), TimeSpan.Zero, 1920, 1080));

        var mark = new ChatVideoFrameRequest(TimeSpan.FromMilliseconds(3950), duration, 1920, 0);
        Assert.True(ChatVideoRangePolicy.MatchesFrameTimeline(mark, duration));
        Assert.True(ChatVideoRangePolicy.MatchesFrameTimeline(mark, TimeSpan.FromMilliseconds(4100)));
        Assert.False(ChatVideoRangePolicy.MatchesFrameTimeline(mark, TimeSpan.FromMilliseconds(3900)));
        Assert.False(ChatVideoRangePolicy.MatchesFrameTimeline(mark, TimeSpan.FromMilliseconds(4200)));
        Assert.False(ChatVideoRangePolicy.MatchesFrameTimeline(mark with { Height = 1080 }, duration));
        Assert.True(ChatVideoRangePolicy.SupportsFrameOutput(1920, 1080));
        Assert.False(ChatVideoRangePolicy.SupportsFrameOutput(1921, 1080));
        Assert.False(ChatVideoRangePolicy.SupportsFrameOutput(0, 1080));
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("1,125", 11250000L)]
    [InlineData("3.000", 29999999L)]
    [InlineData("3.001", null)]
    [InlineData("not a time", null)]
    public void A_typed_preview_mark_is_bounded_without_editing_the_range(string text, long? expectedTicks)
    {
        var duration = TimeSpan.FromSeconds(3);
        Assert.Equal(expectedTicks, ChatVideoRangePolicy.ResolvePreviewPosition(duration, text)?.Ticks);
        Assert.Equal(duration, ChatVideoRangePolicy.ResolveEdits(duration, "0", "3")?.End);
    }

    [Fact]
    public void The_selection_ends_at_the_mark_and_uses_actual_duration()
    {
        var selection = ChatVideoRangePolicy.Resolve(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(3.75));
        Assert.NotNull(selection);
        Assert.Equal(TimeSpan.FromSeconds(2.5), selection.Value.Length);
        Assert.False(selection.Value.HasEnded(TimeSpan.FromSeconds(3.749)));
        Assert.True(selection.Value.HasEnded(TimeSpan.FromSeconds(3.75)));
    }

    [Theory]
    [InlineData(true, null, 0, false, true)]
    [InlineData(true, 1, 1, false, false)]
    [InlineData(true, 1, null, false, false)]
    [InlineData(false, null, 1, null, false)]
    [InlineData(false, -1, 1, null, false)]
    [InlineData(false, 1, null, true, false)]
    [InlineData(false, 1, 0, true, false)]
    [InlineData(false, 1, 1, true, true)]
    [InlineData(false, 2, 1, true, true)]
    [InlineData(false, 0, 0, false, true)]
    [InlineData(false, 0, 1, false, false)]
    [InlineData(false, 0, null, false, false)]
    public void Clip_export_requires_verified_audio_presence_or_explicitly_requested_absence(
        bool removeAudio, int? sourceTracks, int? outputTracks, bool? expectedAudio, bool publish)
    {
        var range = new ChatVideoRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4));
        var request = Assert.IsType<ChatVideoClipRequest>(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromSeconds(4), range, removeAudio));
        Assert.Equal(range, request.Range);
        Assert.Equal(removeAudio, request.RemoveAudio);
        Assert.Equal(expectedAudio, ChatVideoRangePolicy.ExpectedClipAudio(request, sourceTracks));
        Assert.Equal(publish, ChatVideoRangePolicy.MatchesClipOutput(request, range.Length, 1_024, expectedAudio, outputTracks));
        Assert.False(ChatVideoRangePolicy.MatchesClipOutput(request, TimeSpan.FromSeconds(2), 1_024, expectedAudio, outputTracks));
        Assert.False(ChatVideoRangePolicy.MatchesClipOutput(request, range.Length, 0, expectedAudio, outputTracks));
        Assert.False(ChatVideoRangePolicy.MatchesClipOutput(request, range.Length, ChatVideoRangePolicy.MaximumClipBytes + 1, expectedAudio, outputTracks));
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromSeconds(4), null, removeAudio));
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromSeconds(121), new ChatVideoRange(TimeSpan.Zero, TimeSpan.FromSeconds(121)), removeAudio));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1500000, true)]
    [InlineData(-1500000, true)]
    [InlineData(1500001, false)]
    [InlineData(-1500001, false)]
    [InlineData(60000000, false)]
    public void Clip_reopen_requires_the_reviewed_timeline_not_just_fitting_marks(int driftTicks, bool matches)
    {
        TimeSpan duration = TimeSpan.FromSeconds(10);
        var range = new ChatVideoRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        var request = Assert.IsType<ChatVideoClipRequest>(ChatVideoRangePolicy.ResolveClipRequest(duration, range, removeAudio: true));
        Assert.Equal(range, request.Range);
        Assert.True(request.RemoveAudio);
        Assert.Equal(duration, request.ReviewedDuration);
        Assert.Equal(matches, ChatVideoRangePolicy.MatchesClipTimeline(request, duration.Add(TimeSpan.FromTicks(driftTicks))));
    }

    [Fact]
    public void Timeline_tolerance_never_allows_the_reviewed_end_mark_to_fall_outside_the_reopened_source()
    {
        TimeSpan duration = TimeSpan.FromSeconds(4);
        var range = new ChatVideoRange(TimeSpan.FromSeconds(2), duration);
        var request = Assert.IsType<ChatVideoClipRequest>(ChatVideoRangePolicy.ResolveClipRequest(duration, range, removeAudio: false));
        Assert.False(ChatVideoRangePolicy.MatchesClipTimeline(request, duration - TimeSpan.FromTicks(1)));
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(duration - TimeSpan.FromTicks(1), range, removeAudio: false));
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromHours(2).Add(TimeSpan.FromTicks(1)), range, removeAudio: false));
        Assert.False(ChatVideoRangePolicy.MatchesClipTimeline(default, duration));
    }

    [Fact]
    public void Export_has_a_separate_budget_and_checks_the_actual_rendered_duration()
    {
        var shortRange = new ChatVideoRange(TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(3.75));
        Assert.True(ChatVideoRangePolicy.CanExport(shortRange));
        Assert.True(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.FromSeconds(2.5)));
        Assert.True(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.FromSeconds(2.6)));
        Assert.False(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.FromSeconds(2.8)));
        Assert.False(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.Zero));
        Assert.False(ChatVideoRangePolicy.CanExport(new(TimeSpan.Zero, TimeSpan.FromSeconds(121))));
        Assert.False(ChatVideoRangePolicy.CanExport(new(TimeSpan.Zero, TimeSpan.FromMilliseconds(200))));
    }

    [Theory]
    [InlineData(300, 1500000, false)] // 450 ms
    [InlineData(300, -1500000, false)] // 150 ms
    [InlineData(300, 600000, true)]
    [InlineData(300, -600000, true)]
    [InlineData(300, 600001, false)]
    [InlineData(300, -600001, false)]
    [InlineData(750, 1500000, true)]
    [InlineData(750, -1500001, false)]
    [InlineData(2500, 1000000, true)]
    [InlineData(2500, -1000000, true)]
    [InlineData(2500, 1500000, true)]
    [InlineData(2500, 1500001, false)]
    public void Clip_output_drift_is_bounded_by_the_reviewed_length_and_absolute_ceiling(
        int requestMilliseconds, long driftTicks, bool accepted)
    {
        TimeSpan length = TimeSpan.FromMilliseconds(requestMilliseconds);
        var range = new ChatVideoRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1) + length);
        var request = Assert.IsType<ChatVideoClipRequest>(
            ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromSeconds(10), range, removeAudio: false));
        TimeSpan output = length + TimeSpan.FromTicks(driftTicks);
        Assert.Equal(accepted, ChatVideoRangePolicy.DurationMatches(range, output));
        Assert.Equal(accepted, ChatVideoRangePolicy.MatchesClipOutput(request, output, 1_024, true, 1));
    }

    [Fact]
    public void A_perfect_rendered_duration_does_not_admit_a_shorter_than_minimum_request()
    {
        TimeSpan length = TimeSpan.FromMilliseconds(300) - TimeSpan.FromTicks(1);
        var range = new ChatVideoRange(TimeSpan.Zero, length);
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromSeconds(1), range, removeAudio: false));
        Assert.False(ChatVideoRangePolicy.DurationMatches(range, length));
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(8, -1, 2)]
    [InlineData(8, 2, 1)]
    [InlineData(8, 1, 9)]
    [InlineData(8, 1, 1.01)]
    public void Unavailable_reversed_or_outside_ranges_are_never_played(double duration, double from, double to) =>
        Assert.Null(ChatVideoRangePolicy.Resolve(TimeSpan.FromSeconds(duration), TimeSpan.FromSeconds(from), TimeSpan.FromSeconds(to)));
    [Theory]
    [InlineData("0", 0)]
    [InlineData("1.253", 1253)]
    [InlineData("1,253", 1253)]
    [InlineData("10.2", 10200)]
    [InlineData("7200,000", 7200000)]
    public void Typed_and_captured_marks_preserve_exact_milliseconds(string value, int milliseconds)
    {
        TimeSpan expected = TimeSpan.FromMilliseconds(milliseconds);
        Assert.Equal(expected, ChatVideoRangePolicy.ParseMark(value));
        Assert.Equal(expected, ChatVideoRangePolicy.ParseMark(ChatVideoRangePolicy.FormatMark(expected)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,")]
    [InlineData(".2")]
    [InlineData("1.2345")]
    [InlineData("1,2.3")]
    [InlineData("1e2")]
    [InlineData("+1")]
    [InlineData("-0")]
    [InlineData(" 1")]
    [InlineData("7200.001")]
    [InlineData("123456789")]
    public void Invalid_or_oversized_typed_marks_are_refused_instead_of_truncated(string value) =>
        Assert.Null(ChatVideoRangePolicy.ParseMark(value));

    [Fact]
    public void An_invalid_replacement_does_not_keep_the_previous_valid_selection()
    {
        var duration = TimeSpan.FromSeconds(4);
        var range = ChatVideoRangePolicy.ResolveEdits(duration, "1,325", "2.123");
        Assert.NotNull(range);
        Assert.Equal(TimeSpan.FromMilliseconds(798), range.Value.Length);
        Assert.True(ChatVideoRangePolicy.CanExport(range.Value));
        Assert.Null(ChatVideoRangePolicy.ResolveEdits(duration, "1,325", "2."));
        Assert.Null(ChatVideoRangePolicy.ResolveEdits(duration, "1,325", "4.001"));
    }

    [Theory]
    [InlineData(8000, 1000, 4000, "1,5", 1750, 3250)]
    [InlineData(8000, 1000, 4000, "4", 500, 4500)]
    [InlineData(8000, 1000, 4000, "1.501", 1749, 3250)]
    [InlineData(1000, 0, 100, "0.101", 0, 101)]
    [InlineData(1000, 900, 1000, "0.101", 899, 1000)]
    public void Resizing_around_midpoint_keeps_exact_requested_duration_and_nearest_marks(
        int duration, int start, int end, string requested, int expectedStart, int expectedEnd)
    {
        var original = new ChatVideoRange(TimeSpan.FromMilliseconds(start), TimeSpan.FromMilliseconds(end));
        var resized = Assert.IsType<ChatVideoRange>(ChatVideoRangePolicy.ResizeSelectionAroundMidpoint(
            TimeSpan.FromMilliseconds(duration), original, requested));
        Assert.Equal(TimeSpan.FromMilliseconds(expectedStart), resized.Start);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedEnd), resized.End);
        Assert.Equal(ChatVideoRangePolicy.ParseMark(requested), resized.Length);
        Assert.InRange(Math.Abs(((resized.Start + resized.End - original.Start - original.End) / 2).TotalMilliseconds), 0, 0.5);
    }

    [Theory]
    [InlineData("0.099")]
    [InlineData("0.100")]
    [InlineData("0.203")]
    [InlineData("0.1011")]
    [InlineData("1e-1")]
    [InlineData("-0.111")]
    public void A_centered_resize_refuses_outside_invalid_or_unchanged_marks(string requested)
    {
        var duration = TimeSpan.FromMilliseconds(200);
        var original = new ChatVideoRange(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150));
        Assert.Null(ChatVideoRangePolicy.ResizeSelectionAroundMidpoint(duration, original, requested));
    }

    [Fact]
    public void Centered_resize_rejects_an_unavailable_or_unreviewable_source_range()
    {
        var duration = TimeSpan.FromSeconds(4);
        var submillisecond = new ChatVideoRange(TimeSpan.FromTicks(1), TimeSpan.FromSeconds(4));
        Assert.Null(ChatVideoRangePolicy.ResizeSelectionAroundMidpoint(duration, null, "1"));
        Assert.Null(ChatVideoRangePolicy.ResizeSelectionAroundMidpoint(duration, submillisecond, "1"));
    }
}
