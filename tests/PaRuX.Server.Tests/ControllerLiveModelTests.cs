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

    [Theory]
    [InlineData("XboxY", "Y", "Y")]
    [InlineData("LetterB", "B", "B")]
    [InlineData("Cross", "Cross", "Croce")]
    [InlineData("Triangle", "Triangle", "Triangolo")]
    [InlineData("Options", "Options", "Opzioni")]
    [InlineData("Plus", "+", "+")]
    public void Known_reported_labels_follow_the_actual_index_and_language(string reported, string english, string italian)
    {
        foreach (var language in new[] { (false, english), (true, italian) })
        {
            var labels = ControllerLiveModel.LiveButtonLabels(1, 1, 3, 0, 0, language.Item1,
                index => index == 2 ? reported : "None");
            Assert.Equal("0", ControllerLiveModel.ButtonIndexLabel(0, labels));
            Assert.Equal($"2 ({language.Item2})", ControllerLiveModel.ButtonIndexLabel(2, labels));
        }
    }

    [Theory]
    [InlineData("Cross", "× Cross", "× Croce", "Cross", "Croce")]
    [InlineData("Circle", "○ Circle", "○ Cerchio", "Circle", "Cerchio")]
    [InlineData("Square", "□ Square", "□ Quadrato", "Square", "Quadrato")]
    [InlineData("Triangle", "△ Triangle", "△ Triangolo", "Triangle", "Triangolo")]
    [InlineData("XboxUp", "↑ Up", "↑ Su", "Up", "Su")]
    [InlineData("Down", "↓ Down", "↓ Giù", "Down", "Giù")]
    [InlineData("Left", "← Left", "← Sinistra", "Left", "Sinistra")]
    [InlineData("Right", "→ Right", "→ Destra", "Right", "Destra")]
    [InlineData("XboxA", "A", "A", "A", "A")]
    [InlineData("LetterB", "B", "B", "B", "B")]
    [InlineData("Plus", "+", "+", "+", "+")]
    [InlineData("Minus", "−", "−", "−", "−")]
    public void Physical_legend_and_readable_name_stay_bound_to_the_same_reported_button(
        string reported, string visualEn, string visualIt, string nameEn, string nameIt)
    {
        foreach (var (italian, visual, name) in new[] { (false, visualEn, nameEn), (true, visualIt, nameIt) })
        {
            var labels = ControllerLiveModel.LiveButtonLabels(1, 1, 2, 0, 0, italian,
                i => i == 1 ? reported : "Unknown");
            Assert.Equal($"1 ({visual})", ControllerLiveModel.ButtonVisualLabel(1, labels));
            Assert.Equal($"1 ({name})", ControllerLiveModel.ButtonIndexLabel(1, labels));
            Assert.Equal("0", ControllerLiveModel.ButtonVisualLabel(0, labels));
        }
    }

    [Fact]
    public void The_button_legend_never_guesses_an_unreported_shape_from_a_known_manufacturer()
    {
        var labels = ControllerLiveModel.LiveButtonLabels(0x054c, 0x09cc, 1, 0, 0, false, _ => "None");
        Assert.Equal("0", ControllerLiveModel.ButtonVisualLabel(0, labels));
        Assert.Equal("9", ControllerLiveModel.ButtonVisualLabel(9, new[] { "Cross" }));
    }

    [Fact]
    public void Measured_stadia_names_take_priority_and_unrecognized_metadata_stays_numeric()
    {
        var labels = ControllerLiveModel.LiveButtonLabels(0x18D1, 0x9400, 15, 6, 1, true,
            index => index switch { 0 or 11 => "Cross", 13 => "Options", _ => "Unknown77" });
        Assert.Equal("0 (A)", ControllerLiveModel.ButtonIndexLabel(0, labels));
        Assert.Equal("11 (Assistente)", ControllerLiveModel.ButtonIndexLabel(11, labels));
        Assert.Equal("13 (Opzioni)", ControllerLiveModel.ButtonIndexLabel(13, labels));
        Assert.Equal("14", ControllerLiveModel.ButtonIndexLabel(14, labels));
        Assert.Null(ControllerLiveModel.LiveButtonLabels(0, 0, 1, 0, 0, false, _ => ""));
    }

    [Fact]
    public void Label_reads_are_bounded_to_the_visible_controls_and_never_read_a_negative_count()
    {
        var observed = new List<int>();
        var labels = ControllerLiveModel.LiveButtonLabels(0, 0, 128, 0, 0, false, index =>
        {
            observed.Add(index);
            return "XboxA";
        });
        Assert.Equal(Enumerable.Range(0, ControllerLiveModel.VisibleButtonCount), observed);
        Assert.Equal("32", ControllerLiveModel.ButtonIndexLabel(32, labels));
        Assert.Null(ControllerLiveModel.LiveButtonLabels(0, 0, -1, 0, 0, false,
            _ => throw new InvalidOperationException("Should not read metadata")));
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

    [Theory]
    [InlineData(0, 0, false, null)]
    [InlineData(0, 1, false, null)]
    [InlineData(0, 2, false, "Raw axes 0 / 1")]
    [InlineData(0, 3, true, "Assi grezzi 0 / 1")]
    [InlineData(2, 3, false, null)]
    [InlineData(2, 4, false, "Raw axes 2 / 3")]
    [InlineData(2, 6, true, "Assi grezzi 2 / 3")]
    [InlineData(-1, 6, false, null)]
    public void Live_plots_name_only_the_available_raw_axis_pairs(int first, int count,
        bool italian, string? expected) =>
        Assert.Equal(expected, ControllerLiveModel.RawAxisPairCaption(first, count, italian));

    [Theory]
    [InlineData(false, null, false, "No raw switch reported.")]
    [InlineData(false, null, true, "Nessun selettore grezzo rilevato.")]
    [InlineData(false, -1, false, "No raw switch reported.")]
    [InlineData(true, -1, false, "Raw switch 0: centered")]
    [InlineData(true, -1, true, "Selettore grezzo 0: al centro")]
    [InlineData(true, 0, false, "Raw switch 0: position 0")]
    [InlineData(true, 7, true, "Selettore grezzo 0: posizione 7")]
    [InlineData(true, null, false, "Raw switch 0: position unavailable")]
    [InlineData(true, 8, true, "Selettore grezzo 0: posizione non disponibile")]
    public void Live_switch_distinguishes_absence_center_and_unknown_position(bool present, int? position,
        bool italian, string expected) =>
        Assert.Equal(expected, ControllerLiveModel.RawSwitchCaption(present, position, italian));
}
