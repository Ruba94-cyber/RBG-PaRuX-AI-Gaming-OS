using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoKeptMarksTests
{
    private static TimeSpan Duration => TimeSpan.FromSeconds(15);
    private static ChatVideoRange Pair => new(TimeSpan.FromMilliseconds(2150), TimeSpan.FromMilliseconds(5400));

    [Fact]
    public void Restores_only_the_exact_previously_kept_pair_after_an_exploratory_edit()
    {
        var kept = Assert.IsType<ChatVideoKeptMarks>(ChatVideoKeptMarks.Keep(Duration, Pair));
        var exploratory = ChatVideoRangePolicy.ResolveWholeTimeline(Duration);
        Assert.Equal(Pair, kept.Restore(Duration, exploratory));
        Assert.Equal(Pair, kept.Restore(Duration, null)); // No stale parsed values from invalid text.
        Assert.Null(kept.Restore(Duration, Pair)); // Already active, no-op.
    }

    [Fact]
    public void Different_decoded_duration_refuses_even_a_range_that_still_fits()
    {
        var kept = Assert.IsType<ChatVideoKeptMarks>(ChatVideoKeptMarks.Keep(Duration, Pair));
        Assert.Null(kept.Restore(Duration.Add(TimeSpan.FromTicks(1)), null));
        Assert.Null(kept.Restore(Duration.Subtract(TimeSpan.FromMilliseconds(1)), null));
        Assert.Null(default(ChatVideoKeptMarks).Restore(TimeSpan.Zero, null));
    }

    [Theory]
    [InlineData(-1, 200)]
    [InlineData(0, 99)]
    [InlineData(500, 300)]
    [InlineData(1000, 15001)]
    public void Never_keeps_an_invalid_pair(int start, int end)
    {
        Assert.Null(ChatVideoKeptMarks.Keep(Duration, new(TimeSpan.FromMilliseconds(start), TimeSpan.FromMilliseconds(end))));
        Assert.Null(ChatVideoKeptMarks.Keep(Duration, null));
    }

    [Fact]
    public void Requires_exact_millisecond_marks_and_accepts_preview_only_duration()
    {
        var changed = Pair with { Start = Pair.Start.Add(TimeSpan.FromTicks(1)) };
        Assert.Null(ChatVideoKeptMarks.Keep(Duration, changed));
        var longRange = new ChatVideoRange(TimeSpan.Zero, TimeSpan.FromMinutes(5));
        Assert.False(ChatVideoRangePolicy.CanExport(longRange));
        var kept = Assert.IsType<ChatVideoKeptMarks>(ChatVideoKeptMarks.Keep(TimeSpan.FromMinutes(5), longRange));
        Assert.Equal(longRange, kept.Restore(TimeSpan.FromMinutes(5), Pair));
    }

    [Fact]
    public void Dialog_restore_only_replaces_the_current_pair_through_existing_mark_review()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("private static (StackPanel Panel, Action Refresh, Action Clear) CreateKeptVideoMarks", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string helper = view[begin..view.IndexOf("private static bool IsChatVideoRangeSource", begin, StringComparison.Ordinal)];
        Assert.Contains("!restore.IsEnabled || !ownsTimeline()", helper);
        Assert.Contains("kept?.Restore(duration(), readRange())", helper);
        Assert.Contains("setMarks(pair);", helper);
        Assert.Contains("() => duration, ReadRange, SetRangeMarks", view);
        Assert.Contains("player.PlaybackSession.NaturalDuration == duration", view);
        Assert.Contains("() => !closed && !release && StillInChat()", view);
        Assert.Contains("bool StillInChat() => visit.IsCurrent && ReferenceEquals(owner, session.Conversation)", view);
        Assert.Contains("session.ConversationChanged += scope.Retire;", view);
        Assert.Contains("session.ConversationChanged -= scope.Retire;", view);
        Assert.Contains("visit.ReleaseOnRetire(RetirePreview);", view);
        Assert.Contains("keptMarks.Clear();", view[view.IndexOf("void Release()", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("player.", helper);
        Assert.DoesNotContain("clipToSave", helper);
        Assert.DoesNotContain("Export", helper);
    }
}
