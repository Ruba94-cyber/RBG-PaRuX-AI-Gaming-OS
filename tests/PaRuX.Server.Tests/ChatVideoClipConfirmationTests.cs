using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoClipConfirmationTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Exact_preview_timeline_keeps_confirmed_marks_and_audio_choice(bool mute)
    {
        int reads = 0;
        var request = ChatVideoRangePolicy.CaptureReviewedClipRequest(Duration, "1,25", "3.750", mute,
            () => true, () => { reads++; return Duration; });
        Assert.Equal(new ChatVideoClipRequest(new(TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(3.75)), mute, Duration), request);
        Assert.Equal(2, reads);
        // Different decoder implementations are still allowed the existing bounded tolerance.
        Assert.True(ChatVideoRangePolicy.MatchesClipTimeline(request!.Value, Duration + TimeSpan.FromMilliseconds(80)));
    }

    [Theory]
    [InlineData("late timeline", 2)]
    [InlineData("early timeline", 1)]
    [InlineData("retired", 1)]
    [InlineData("marks changed", 1)]
    [InlineData("audio changed", 2)]
    [InlineData("disposed decoder", 1)]
    [InlineData("native failure", 2)]
    [InlineData("initial owner missing", 0)]
    [InlineData("short trim", 0)]
    public void Unconfirmed_preview_cannot_produce_an_export_request(string scenario, int expectedReads)
    {
        int reads = 0;
        bool owned = scenario != "initial owner missing";
        bool exactMarks = true, exactAudio = true;
        var request = ChatVideoRangePolicy.CaptureReviewedClipRequest(Duration, "1.250",
            scenario == "short trim" ? "1.500" : "3.750", false,
            () => owned && exactMarks && exactAudio,
            () =>
            {
                reads++;
                if (scenario == "disposed decoder") throw new InvalidOperationException();
                if (scenario == "native failure" && reads == 2) throw new System.Runtime.InteropServices.COMException();
                if (scenario == "retired") owned = false;
                if (scenario == "marks changed") exactMarks = false;
                if (scenario == "audio changed" && reads == 2) exactAudio = false;
                return scenario == "early timeline" || (scenario == "late timeline" && reads == 2)
                    ? Duration + TimeSpan.FromMilliseconds(80) : Duration;
            });
        Assert.Null(request);
        Assert.Equal(expectedReads, reads);
    }

    [Fact]
    public void Primary_save_requires_current_decoder_review_and_leaves_marks_alone_on_refusal()
    {
        const string path = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, path));
        int a = source.IndexOf("dialog.PrimaryButtonClick", StringComparison.Ordinal);
        int b = source.IndexOf("dialog.SecondaryButtonClick", a, StringComparison.Ordinal);
        string primary = source[a..b];
        Assert.Contains("clipToSave = null;", primary, StringComparison.Ordinal);
        Assert.Contains("ChatVideoRangePolicy.CaptureReviewedClipRequest", primary, StringComparison.Ordinal);
        Assert.Contains("player.PlaybackSession.NaturalDuration", primary, StringComparison.Ordinal);
        Assert.Contains("startField.Text == reviewedStart", primary, StringComparison.Ordinal);
        Assert.Contains("endField.Text == reviewedEnd", primary, StringComparison.Ordinal);
        Assert.Contains("removeAudio.IsChecked == reviewedAudioChoice", primary, StringComparison.Ordinal);
        Assert.Contains("if (clipToSave is null)", primary, StringComparison.Ordinal);
        Assert.DoesNotContain("startField.Text = ", primary, StringComparison.Ordinal);
        Assert.DoesNotContain("endField.Text = ", primary, StringComparison.Ordinal);
        Assert.Contains("await ExportChatVideoClipAsync(owner, attachment, selectedPath, checkedSource, sourceBytes, reviewed, visit, StillInChat)",
            source[b..], StringComparison.Ordinal);
    }
}
