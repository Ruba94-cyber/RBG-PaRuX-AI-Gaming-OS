using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoPlayRangeWiringTests
{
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
        int recheck = click.IndexOf("!CanSeekReviewedTimeline() || ReadRange() != range", StringComparison.Ordinal);
        int play = click.IndexOf("player.Play();", StringComparison.Ordinal);
        Assert.True(seek >= 0 && recheck > seek && play > recheck);
        Assert.Contains("RetireBoundedPlayback()", click);
        Assert.Contains("if (!boundedPlaybackMayBeActive || closed || release) return;", click);
        Assert.DoesNotContain("SetRangeMarks", click);
        Assert.DoesNotContain("IsPrimaryButtonEnabled", click);
        string getter = view.Split("bool CanSeekDecoder(bool requireReviewedDuration)", StringSplitOptions.None)[1]
            .Split("bool CanSeekReviewedTimeline()", StringSplitOptions.None)[0];
        Assert.Contains("playback.NaturalDuration == duration", getter);
        Assert.Contains("catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)", getter);
        Assert.Contains("bool canSeek = CanSeekDecoder(requireReviewedDuration: false);", view);
        Assert.Contains("play.IsEnabled = CanSeekReviewedTimeline() && ReadRange().HasValue;", view);
    }
}
