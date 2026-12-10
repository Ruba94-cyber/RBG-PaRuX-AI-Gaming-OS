using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatComposerContentWidthTests
{
    [Theory]
    [InlineData(720, 1.0)]
    [InlineData(900, 1.25)]
    [InlineData(1080, 1.5)]
    public void Same_measured_chat_width_uses_normal_controls_at_each_scale(int physicalWidth, double scale)
    {
        var layout = WindowResponsivenessPolicy.EvaluateComposer(physicalWidth / scale, 700);
        Assert.False(layout.FooterShouldCompact);
        Assert.Equal(240.0, layout.CodeFolderButtonMaxWidth);
        Assert.Equal(205.0, layout.ModelSelectorMinWidth);
        Assert.Equal(150.0, layout.SkillSelectorMinWidth);
        Assert.Equal(180.0, layout.MaxInputHeight);
    }

    [Theory]
    [InlineData(1.0, false)]
    [InlineData(1.25, false)]
    [InlineData(1.5, true)]
    public void Same_physical_width_uses_the_logical_content_threshold(double scale, bool compact)
    {
        var layout = WindowResponsivenessPolicy.EvaluateComposer(900.0 / scale, 700);
        Assert.Equal(compact, layout.FooterShouldCompact);
        Assert.Equal(compact ? 130.0 : 205.0, layout.ModelSelectorMinWidth);
    }

    [Fact]
    public void Narrow_and_short_chat_retains_compact_controls()
    {
        var layout = WindowResponsivenessPolicy.EvaluateComposer(639.5, 550);
        Assert.True(layout.FooterShouldCompact);
        Assert.Equal(130.0, layout.CodeFolderButtonMaxWidth);
        Assert.Equal(130.0, layout.ModelSelectorMinWidth);
        Assert.Equal(110.0, layout.SkillSelectorMinWidth);
        Assert.Equal(96.0, layout.MaxInputHeight);
    }

    [Fact]
    public void Whole_window_still_deducts_its_pane_exactly_once()
    {
        var layout = WindowResponsivenessPolicy.Evaluate(1008, 700, isPaneExplicitlyOpen: true);
        Assert.Equal(288.0, layout.EffectivePaneWidth);
        Assert.Equal(720.0, layout.UsableContentWidth);
        Assert.False(layout.ComposerFooterShouldCompact);
        Assert.Equal(205.0, layout.ModelSelectorMinWidth);
    }
}
