using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoReviewedPlayheadTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true, "", 2.1239, "2.123")]
    [InlineData(false, "", 2.1239, "2.123")]
    [InlineData(true, "", 4.95, null)]
    [InlineData(false, "", 0.0999, null)]
    [InlineData(false, "1,25", 5, "5.000")]
    [InlineData(true, "4", 3.9, "3.900")]
    [InlineData(true, "4", 3.901, null)]
    [InlineData(true, "4", 4.01, null)]
    [InlineData(false, "2", 2.0999, null)]
    [InlineData(false, "2", 1.9, null)]
    [InlineData(false, "2", 5.001, null)]
    [InlineData(true, "invalid", 0.2, null)]
    [InlineData(true, "4", -0.001, null)]
    public void Manual_playhead_boundary_never_overwrites_the_valid_other_mark_with_an_invalid_range(
        bool start, string opposite, double seconds, string? expected) =>
        Assert.Equal(expected, ChatVideoRangePolicy.ClipMarkAtPlayhead(Duration, TimeSpan.FromSeconds(seconds), start, opposite));

    [Fact]
    public void Current_duration_and_owner_bracket_one_position_read()
    {
        var calls = new List<string>();
        TimeSpan position = TimeSpan.FromSeconds(1.2345);
        var observed = ChatVideoRangePolicy.CaptureReviewedPlayhead(Duration,
            () => { calls.Add("owner"); return true; },
            () => { calls.Add("duration"); return Duration; },
            () => { calls.Add("position"); return position; });
        Assert.Equal(position, observed);
        Assert.Equal(new[] { "owner", "duration", "owner", "position", "owner", "duration", "owner" }, calls);
    }

    [Theory]
    [InlineData("no-owner")]
    [InlineData("early-duration")]
    [InlineData("late-duration")]
    [InlineData("late-owner")]
    [InlineData("position-throws")]
    [InlineData("duration-throws")]
    [InlineData("past-end")]
    public void Unconfirmed_decoder_never_returns_a_playhead(string scenario)
    {
        int durationCalls = 0, positionCalls = 0;
        bool owns = scenario != "no-owner";
        var observed = ChatVideoRangePolicy.CaptureReviewedPlayhead(Duration, () => owns,
            () =>
            {
                durationCalls++;
                if (scenario == "duration-throws") throw new System.Runtime.InteropServices.COMException();
                return scenario == "early-duration" || (scenario == "late-duration" && durationCalls == 2)
                    ? Duration.Add(TimeSpan.FromTicks(1)) : Duration;
            },
            () =>
            {
                positionCalls++;
                if (scenario == "late-owner") owns = false;
                if (scenario == "position-throws") throw new InvalidOperationException();
                return scenario == "past-end" ? Duration.Add(TimeSpan.FromTicks(1)) : TimeSpan.FromSeconds(2);
            });
        Assert.Null(observed);
        Assert.Equal(scenario is "no-owner" or "early-duration" or "duration-throws" ? 0 : 1, positionCalls);
    }

    [Fact]
    public void Existing_Contextual_Playhead_Mark_Routes_Share_Snapshot_And_Manual_Range_Undo()
    {
        const string path = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, path));
        int a = source.IndexOf("void Mark(bool start)", StringComparison.Ordinal);
        int b = source.IndexOf("bool CanSetLength()", a, StringComparison.Ordinal);
        string mark = source[a..b];
        Assert.Contains("ReadReviewedPlayhead(reviewedDuration, Current)", mark);
        Assert.Contains("startField.Text == previousStart && endField.Text == previousEnd", mark);
        Assert.Contains("ClipMarkAtPlayhead(reviewedDuration, playhead, start,", mark);
        Assert.Contains("ChatVideoCalculatedMarksUndo.Capture(reviewedDuration,", mark);
        Assert.Contains("SetRangeFields(nextStart, nextEnd);", mark);
        Assert.DoesNotContain("Export", mark);
        int align = source.IndexOf("void AlignSelectionToPlayhead", StringComparison.Ordinal);
        Assert.Contains("ReadReviewedPlayhead(reviewedDuration, Current)",
            source[align..source.IndexOf("shiftSeconds.TextChanged", align, StringComparison.Ordinal)]);
    }
    [Fact]
    public void A_confirmed_typed_frame_never_reads_or_falls_back_to_the_playhead()
    {
        ChatVideoFrameRequest? frame = ChatVideoRangePolicy.CaptureReviewedFrameRequest(Duration, "1,234", () => true,
            () => Duration, () => throw new Exception("Unrelated playhead read."), () => (640, 480));
        Assert.NotNull(frame);
        Assert.Equal(TimeSpan.FromMilliseconds(1234), frame!.Value.Position);
        Assert.Equal(640, frame.Value.Width);
        Assert.Equal(0, frame.Value.Height);

        Assert.Null(ChatVideoRangePolicy.CaptureReviewedFrameRequest(Duration, "5.000", () => true,
            () => throw new Exception("Out-of-range mark has no frame."),
            () => throw new Exception("Invalid mark must not fall back."),
            () => throw new Exception("Invalid mark must not inspect dimensions.")));
    }

    [Fact]
    public void A_confirmed_blank_frame_mark_uses_a_single_current_playhead_observation()
    {
        int positionReads = 0;
        var frame = ChatVideoRangePolicy.CaptureReviewedFrameRequest(Duration, "", () => true,
            () => Duration, () => { positionReads++; return TimeSpan.FromSeconds(2); }, () => (640u, 480u));
        Assert.Equal(TimeSpan.FromSeconds(2), frame?.Position);
        Assert.Equal(1, positionReads);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void A_changed_mark_owner_or_duration_cannot_publish_frame_evidence(bool changeMark, bool changeDuration)
    {
        string mark = changeMark ? "1.25" : "";
        string clicked = mark;
        bool owns = true;
        TimeSpan decoded = Duration;
        var frame = ChatVideoRangePolicy.CaptureReviewedFrameRequest(Duration, clicked, () => owns && mark == clicked,
            () => decoded,
            () => TimeSpan.FromSeconds(2),
            () =>
            {
                if (changeMark) mark = "3";
                else if (changeDuration) decoded += TimeSpan.FromTicks(1);
                else owns = false;
                return (640u, 480u);
            });
        Assert.Null(frame);
    }

}
