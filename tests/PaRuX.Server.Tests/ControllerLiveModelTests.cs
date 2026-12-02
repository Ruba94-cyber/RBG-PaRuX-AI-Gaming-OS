using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ControllerLiveModelTests
{
    [Theory]
    [InlineData(0, "0 (A)", "0 (A)")]
    [InlineData(6, "6 (Select)", "6 (Select)")]
    [InlineData(8, "8 (Stadia)", "8 (Stadia)")]
    [InlineData(11, "11 (Assistant)", "11 (Assistente)")]
    [InlineData(12, "12 (Capture)", "12 (Cattura)")]
    [InlineData(13, "13", "13")]
    [InlineData(15, "15", "15")]
    public void The_measured_stadia_layout_labels_known_buttons_but_preserves_the_raw_index(
        int index, string english, string italian)
    {
        Assert.Equal(english, ControllerLiveModel.ButtonIndexLabel(index,
            ControllerLiveModel.MeasuredButtonLabels(0x18D1, 0x9400, 15, 6, 1, italian: false)));
        Assert.Equal(italian, ControllerLiveModel.ButtonIndexLabel(index,
            ControllerLiveModel.MeasuredButtonLabels(0x18D1, 0x9400, 15, 6, 1, italian: true)));
    }

    [Theory]
    [InlineData(0x18D1, 0x9401, 15, 6, 1)]
    [InlineData(0x9999, 0x9400, 15, 6, 1)]
    [InlineData(0x18D1, 0x9400, 14, 6, 1)]
    [InlineData(0x18D1, 0x9400, 15, 4, 1)]
    [InlineData(0x18D1, 0x9400, 15, 6, 0)]
    [InlineData(0x054C, 0x0CE6, 15, 6, 1)]
    [InlineData(0x2DC8, 0x2101, 15, 6, 1)]
    public void Generic_mismatched_and_unmeasured_layouts_remain_numeric(
        int vendorId, int productId, int buttonCount, int axisCount, int switchCount)
    {
        var labels = ControllerLiveModel.MeasuredButtonLabels(
            (ushort)vendorId, (ushort)productId, buttonCount, axisCount, switchCount, italian: false);
        Assert.Null(labels);
        Assert.Equal("1", ControllerLiveModel.ButtonIndexLabel(1, labels));
    }

    [Fact]
    public void Last_control_remains_the_raw_index_with_optional_label_and_localized_control_type()
    {
        var labels = ControllerLiveModel.MeasuredButtonLabels(0x18D1, 0x9400, 15, 6, 1, italian: true);
        var buttons = new bool[15];
        buttons[11] = true;
        Assert.Equal("pulsante 11 (Assistente)", ControllerLiveModel.DescribeChange(
            null, null, buttons, null, buttonLabels: labels, italian: true));
        Assert.Equal("pulsante 11", ControllerLiveModel.DescribeChange(null, null, buttons, null, italian: true));
        Assert.Equal("asse 0", ControllerLiveModel.DescribeChange(
            buttons, new[] { 0.0 }, buttons, new[] { 0.5 }, buttonLabels: labels, italian: true));
        Assert.Equal(11, ControllerLiveModel.DetectIndex(null, null, buttons, null, wantButton: true));
    }

    [Fact]
    public void A_newly_pressed_button_is_named_and_a_held_button_is_not()
    {
        Assert.Equal("button 2", ControllerLiveModel.DescribeChange(new[] { false, false, false }, new double[2], new[] { false, false, true }, new double[2]));
        Assert.Null(ControllerLiveModel.DescribeChange(new[] { false, false, true }, new double[2], new[] { false, false, true }, new double[2]));
    }

    [Fact]
    public void Axis_noise_is_ignored_but_a_real_move_is_named()
    {
        Assert.Null(ControllerLiveModel.DescribeChange(new bool[1], new[] { 0.0, 0.0 }, new bool[1], new[] { 0.1, -0.1 }));
        Assert.Equal("axis 1", ControllerLiveModel.DescribeChange(new bool[1], new[] { 0.0, 0.0 }, new bool[1], new[] { 0.1, 0.9 }));
    }

    [Fact]
    public void The_first_reading_names_only_pressed_buttons_never_axes()
    {
        Assert.Null(ControllerLiveModel.DescribeChange(null, null, new[] { false }, new[] { 0.9 }));
        Assert.Equal("button 0", ControllerLiveModel.DescribeChange(null, null, new[] { true }, new[] { 0.9 }));
    }

    [Fact]
    public void Guided_mapping_picks_the_newly_pressed_button_and_ignores_one_already_held()
    {
        bool[] baseline = { true, false, false };
        Assert.Null(ControllerLiveModel.DetectIndex(baseline, new double[2], new[] { true, false, false }, new double[2], wantButton: true));
        Assert.Equal(2, ControllerLiveModel.DetectIndex(baseline, new double[2], new[] { true, false, true }, new double[2], wantButton: true));
    }

    [Fact]
    public void Guided_mapping_picks_the_axis_that_moved_furthest_from_where_it_rested()
    {
        double[] rest = { 0.0, 0.8, 0.0 };   // axis 1 rests off-centre
        Assert.Null(ControllerLiveModel.DetectIndex(null, rest, null, new[] { 0.1, 0.85, 0.0 }, wantButton: false));
        Assert.Equal(2, ControllerLiveModel.DetectIndex(null, rest, null, new[] { 0.6, 0.85, -1.0 }, wantButton: false));
        Assert.Equal(0, ControllerLiveModel.DetectIndex(null, rest, null, new[] { -0.9, 0.8, 0.0 }, wantButton: false));
    }

    [Fact]
    public void Stick_points_are_clamped_and_missing_axes_sit_in_the_centre()
    {
        Assert.Equal((1.0, -1.0), ControllerLiveModel.StickPoint(new[] { 3.0, -5.0 }, 0));
        Assert.Equal((0.0, 0.0), ControllerLiveModel.StickPoint(new[] { 0.5 }, 0));
        Assert.Equal((0.0, 0.0), ControllerLiveModel.StickPoint(null, 2));
        Assert.Equal((0.0, 0.0), ControllerLiveModel.StickPoint(new[] { double.NaN, double.PositiveInfinity }, 0));
    }
}
