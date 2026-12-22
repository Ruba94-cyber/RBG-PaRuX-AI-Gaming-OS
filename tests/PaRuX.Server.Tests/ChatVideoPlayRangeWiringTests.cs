using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoPlayRangeWiringTests
{
    [Fact]
    public void Nudging_playhead_seeks_the_current_decoder_without_touching_selection_or_outputs()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("seekEarlier.Click += (_, _) => NudgePlayhead(seekEarlier, forward: false);", view);
        Assert.Contains("seekLater.Click += (_, _) => NudgePlayhead(seekLater, forward: true);", view);
        Assert.Contains("seekEarlier.IsEnabled = seekLater.IsEnabled = canSeek;", view);
        Assert.Equal(2, view.Split("seekEarlier.IsEnabled = seekLater.IsEnabled = false;", StringSplitOptions.None).Length - 1);
        string nudge = view.Split("void NudgePlayhead(", StringSplitOptions.None)[1]
            .Split("markFrame.Click", StringSplitOptions.None)[0];
        Assert.Contains("duration == reviewedDuration && OwnsSeekControls()", nudge);
        Assert.Contains("ReadReviewedPlayhead(reviewedDuration, Current)", nudge);
        Assert.Contains("if (Current())", nudge);
        Assert.Contains("SeekToPosition(ChatVideoRangePolicy.ResolvePlayheadNudge(reviewedDuration, playhead, forward))", nudge);
        Assert.DoesNotContain("SetRangeMarks", nudge);
        Assert.DoesNotContain("frameField", nudge);
        Assert.DoesNotContain("removeAudio", nudge);
        Assert.DoesNotContain("Save", nudge);
    }

    [Fact]
    public void Play_selection_rechecks_the_reviewed_decoder_and_marks_before_playback()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string click = view.Split("play.Click +=", StringSplitOptions.None)[1]
            .Split("player.MediaOpened +=", StringSplitOptions.None)[0];
        Assert.Contains("!play.IsEnabled || !CanSeekReviewedTimeline()", click);
        int seek = click.IndexOf("Position = range.Start;", StringComparison.Ordinal);
        int recheck = click.IndexOf("!CanSeekReviewedTimeline() || duration != reviewedDuration || ReadRange() != range || !OwnsCutPlayer()", StringComparison.Ordinal);
        int play = click.IndexOf("player.Play();", StringComparison.Ordinal);
        Assert.True(seek >= 0 && recheck > seek && play > recheck);
        Assert.Contains("|| !OwnsCutPlayer()) return;", click);
        Assert.Contains("if (HasExactPreviewPlayer()) player.Pause();", click);
        Assert.Contains("RetireBoundedPlayback()", click);
        Assert.Contains("if (!boundedPlaybackMayBeActive || closed || release) return;", click);
        Assert.DoesNotContain("SetRangeMarks", click);
        Assert.DoesNotContain("IsPrimaryButtonEnabled", click);
        string getter = view.Split("bool CanSeekReviewedTimeline()", StringSplitOptions.None)[1]
            .Split("void RefreshSeekButtons()", StringSplitOptions.None)[0];
        Assert.Contains("playback.NaturalDuration == duration", getter);
        Assert.Contains("catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)", getter);
        Assert.Contains("bool canSeek = CanSeekReviewedTimeline();", view);
        Assert.Contains("play.IsEnabled = CanSeekReviewedTimeline() && ReadRange().HasValue;", view);
    }
    [Fact]
    public void Mark_navigation_rechecks_decoder_and_visit_after_pause_without_touching_marks_or_exports()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string seek = view.Split("void SeekToPosition(", StringSplitOptions.None)[1]
            .Split("void ReviewMarks()", StringSplitOptions.None)[0];
        int pause = seek.IndexOf("player.Pause();", StringComparison.Ordinal);
        int check = seek.LastIndexOf("!CanSeekReviewedTimeline()", StringComparison.Ordinal);
        int write = seek.IndexOf("Position = position;", StringComparison.Ordinal);
        Assert.True(pause >= 0 && check > pause && write > check);
        Assert.DoesNotContain("PlaybackSession.CanSeek", seek);
        Assert.DoesNotContain("SetRangeMarks", seek);
        Assert.DoesNotContain("IsPrimaryButtonEnabled", seek);
        Assert.DoesNotContain("IsSecondaryButtonEnabled", seek);
    }

    [Fact]
    public void Ending_a_bounded_range_pauses_and_rechecks_before_seeking_without_changing_review()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        const string hook = "ObserveBoundedPlayback();";
        Assert.Contains(hook, view);
        string handler = view.Split("void ObserveBoundedPlayback()", StringSplitOptions.None)[1]
            .Split("void RetirePreview()", StringSplitOptions.None)[0];
        Assert.Contains("OriginallySelected() && CanSeekReviewedTimeline()", handler);
        Assert.Contains("duration == reviewedDuration && ReadRange() == range && OwnsCutPlayer()", handler);
        Assert.Contains("if (!HasExactPreviewPlayer()) { playing = null; return; }", handler);
        Assert.Contains("if (HasExactPreviewPlayer()) player.Pause();", handler);
        Assert.Contains("bool sameDuration = playback.NaturalDuration == reviewedDuration;", handler);
        Assert.Contains("TimeSpan reviewedDuration = playingDuration;", handler);
        Assert.Contains("range.ObservePlayback(playback.Position, ownsRange, ref playingEnteredRange)", handler);
        Assert.Contains("if (decision == ChatVideoRangePlaybackDecision.Continue) return;", handler);
        Assert.Contains("bool ownsRange = sameDuration && OwnsRange();", handler);
        int pause = handler.IndexOf("player.Pause();", StringComparison.Ordinal);
        int recheck = handler.IndexOf("decision == ChatVideoRangePlaybackDecision.ClampEnd && OwnsRange()", StringComparison.Ordinal);
        int seek = handler.IndexOf("playback.Position = range.End;", StringComparison.Ordinal);
        Assert.True(pause >= 0 && recheck > pause && seek > recheck);
        Assert.Contains("&& playing is null && range.HasEnded(playback.Position)", handler);
        Assert.Contains("catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)", handler);
        Assert.DoesNotContain("SetRangeMarks", handler);
        Assert.DoesNotContain("IsPrimaryButtonEnabled", handler);
        Assert.DoesNotContain("IsSecondaryButtonEnabled", handler);
    }

    [Fact]
    public void Deferred_first_lower_position_is_not_a_backwards_scrub_but_exit_after_entry_pauses()
    {
        var range = new ChatVideoRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        bool entered = false;
        Assert.Equal(ChatVideoRangePlaybackDecision.Continue,
            range.ObservePlayback(TimeSpan.FromSeconds(1), true, ref entered));
        Assert.False(entered);
        Assert.Equal(ChatVideoRangePlaybackDecision.Continue,
            range.ObservePlayback(range.Start, true, ref entered));
        Assert.True(entered);
        Assert.Equal(ChatVideoRangePlaybackDecision.Pause,
            range.ObservePlayback(range.Start.Add(TimeSpan.FromTicks(-1)), true, ref entered));
        Assert.Equal(ChatVideoRangePlaybackDecision.ClampEnd,
            range.ObservePlayback(range.End, true, ref entered));
    }

    [Fact]
    public void An_upper_position_before_entry_keeps_the_existing_pause_without_certifying_an_end()
    {
        var range = new ChatVideoRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        bool entered = false;
        Assert.Equal(ChatVideoRangePlaybackDecision.Pause,
            range.ObservePlayback(range.End, true, ref entered));
        Assert.False(entered);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(5, true)]
    public void Retired_selection_never_continues_or_clamps(int seconds, bool entered)
    {
        var range = new ChatVideoRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        Assert.Equal(ChatVideoRangePlaybackDecision.Pause,
            range.ObservePlayback(TimeSpan.FromSeconds(seconds), false, ref entered));
    }

    [Fact]
    public void Resize_around_midpoint_rechecks_timeline_updates_only_marks_and_uses_existing_undo()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string click = view.Split("applyLengthAroundMiddle.Click += (_, _) =>", StringSplitOptions.None)[1]
            .Split("wholeVideo.Click", StringSplitOptions.None)[0];
        Assert.Contains("!applyLengthAroundMiddle.IsEnabled", click);
        Assert.Contains("ReadCenteredLengthProposal()", click);
        Assert.Contains("!PrepareCalculatedRange(proposed)", click);
        Assert.Contains("SetRangeMarks(proposed);", click);
        Assert.DoesNotContain("Save", click);
        Assert.DoesNotContain("player.", click);
        string proposal = view.Split("ChatVideoRange? ReadCenteredLengthProposal()", StringSplitOptions.None)[1]
            .Split("void RefreshLengthButton()", StringSplitOptions.None)[0];
        Assert.Contains("player.PlaybackSession.NaturalDuration != duration || !CanSetLength()", proposal);
        Assert.Contains("ResizeSelectionAroundMidpoint(duration, ReadRange(), clipLength.Text)", proposal);
        Assert.Contains("catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)", proposal);
        Assert.Equal(2, view.Split("clipLength.IsEnabled = applyLength.IsEnabled = applyLengthToStart.IsEnabled = applyLengthAroundMiddle.IsEnabled",
            StringSplitOptions.None).Length - 1);
    }
}
