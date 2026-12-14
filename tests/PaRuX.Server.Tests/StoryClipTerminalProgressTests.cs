using System.Text;
using PaRuX.Server;
using Xunit;
using static PaRuX.Server.StoryClipAssembler;

namespace PaRuX.Server.Tests;

public sealed class StoryClipTerminalProgressTests
{
    [Theory]
    [InlineData("frame=24\nprogress=continue\nprogress=end\n")]
    [InlineData("frame=24\nprogress=continue\nframe=N/A\nprogress=end\n")]
    [InlineData("frame=24\nframe=24\nprogress=end\n")]
    [InlineData("frame=12\nframe=24\nprogress=end\n")]
    [InlineData("frame=24\nprogress=unknown\nframe=24\nprogress=end\n")]
    [InlineData("frame=24\nprogress=end\nframe=48\nprogress=continue\n")]
    [InlineData("frame=24\nprogress=end\nprogress=end\n")]
    [InlineData("frame=24\nprogress=end\nframe=48")]
    [InlineData("frame=24\nprogress=end")]
    [InlineData("frame=24\nprogress=continue\n")]
    public async Task Earlier_or_ambiguous_frames_never_certify_clip_or_montage(string progress)
    {
        Assert.Equal(0L, await Parse(progress, ProgressMetric.ClipFramesAt24Fps));
        Assert.Equal(0L, await Parse(progress, ProgressMetric.StoryFramesAt24Fps));
    }

    [Theory]
    [InlineData("frame= 24\nprogress=end\n")]
    [InlineData("frame= 9\r\nprogress=continue\r\nframe= 24\r\nout_time_us=916666\r\nprogress=end\r\n")]
    [InlineData("frame=invalid\nprogress=continue\nframe=24\nprogress=end\n")]
    public async Task Exact_terminal_frame_count_remains_independent_of_mux_timeline(string progress)
    {
        Assert.Equal(1_000_000L, await Parse(progress, ProgressMetric.ClipFramesAt24Fps));
        Assert.Equal(1_000_000L, await Parse(progress, ProgressMetric.StoryFramesAt24Fps));
    }

    [Fact]
    public async Task Oversized_visual_fields_are_bounded_and_do_not_certify_an_earlier_value()
    {
        string spaces = new(' ', 4_096);
        Assert.Equal(0L, await Parse("frame=24\nframe=" + spaces + "24\nprogress=end\n", ProgressMetric.ClipFramesAt24Fps));
        Assert.Equal(0L, await Parse("frame=24\nprogress=" + spaces + "end\nprogress=end\n", ProgressMetric.ClipFramesAt24Fps));
        Assert.Equal(1_000_000L, await Parse("unrelated=" + spaces + "\nframe=24\nprogress=end\n", ProgressMetric.ClipFramesAt24Fps));
    }

    [Fact]
    public async Task Clip_and_montage_caps_and_narration_clock_remain_independent()
    {
        const string progress = "frame=600\nout_time_us=999999\nprogress=end\n";
        Assert.Equal(0L, await Parse(progress, ProgressMetric.ClipFramesAt24Fps));
        Assert.Equal(25_000_000L, await Parse(progress, ProgressMetric.StoryFramesAt24Fps));
        Assert.Equal(999_999L, await Parse(progress, ProgressMetric.OutTime));
        Assert.Equal(42L, await Parse("out_time_us=42\n", ProgressMetric.OutTime));
    }

    private static async Task<long> Parse(string progress, ProgressMetric metric)
    {
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(progress)));
        return await ReadProgressAsync(reader, metric, CancellationToken.None);
    }
}
