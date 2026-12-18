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
            new bool[15], null, buttons, null, buttonLabels: labels, italian: true));
        Assert.Equal("pulsante 11", ControllerLiveModel.DescribeChange(new bool[15], null, buttons, null, italian: true));
        Assert.Equal("asse 0", ControllerLiveModel.DescribeChange(
            buttons, new[] { 0.0 }, buttons, new[] { 0.5 }, buttonLabels: labels, italian: true));
        Assert.Equal(11, ControllerLiveModel.DetectIndex(null, null, buttons, null, wantButton: true));
    }

    [Theory]
    [InlineData(true, false, "0 (× Cross) [pressed]", "Button 0 (Cross): pressed")]
    [InlineData(false, false, "0 (× Cross)", "Button 0 (Cross): released")]
    [InlineData(true, true, "0 (× Croce) [premuto]", "Pulsante 0 (Croce): premuto")]
    [InlineData(false, true, "0 (× Croce)", "Pulsante 0 (Croce): rilasciato")]
    public void Button_state_keeps_raw_index_and_physical_label_without_relying_on_color(
        bool pressed, bool italian, string visual, string automation)
    {
        Assert.Equal((visual, automation), ControllerLiveModel.ButtonStateCaption(0,
            [italian ? "Croce" : "Cross"], pressed, italian));
    }

    [Fact]
    public void Unlabelled_button_state_never_invents_a_physical_label()
    {
        Assert.Equal(("7 [pressed]", "Button 7: pressed"), ControllerLiveModel.ButtonStateCaption(7, null, true, false));
        Assert.Equal(("7", "Button 7: released"), ControllerLiveModel.ButtonStateCaption(7, [], false, false));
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
    public void The_first_reading_reports_held_state_but_not_a_last_control_transition()
    {
        Assert.Null(ControllerLiveModel.DescribeChange(null, null, [false], [0.9]));
        Assert.Null(ControllerLiveModel.DescribeChange(null, null, [true], [0.9]));
        Assert.Equal(("0 [pressed]", "Button 0: pressed"), ControllerLiveModel.ButtonStateCaption(0, null, true, false));
        Assert.Null(ControllerLiveModel.DescribeChange([true], [0.9], [true], [0.9]));
        Assert.Equal("button 0", ControllerLiveModel.DescribeChange([false], [0.9], [true], [0.9]));
    }

    [Fact]
    public void A_changed_button_shape_does_not_invent_an_input_edge()
    {
        Assert.Null(ControllerLiveModel.DescribeChange([false], null, [true, false], null));
        Assert.Null(ControllerLiveModel.DescribeChange([false, false], null, [true], null));
        Assert.Equal("button 1", ControllerLiveModel.DescribeChange([false, false], null, [false, true], null));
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
    [InlineData(true, 0, false, "Raw switch 0: position 0 (up)")]
    [InlineData(true, 7, true, "Selettore grezzo 0: posizione 7 (su a sinistra)")]
    [InlineData(true, null, false, "Raw switch 0: position unavailable")]
    [InlineData(true, 8, true, "Selettore grezzo 0: posizione non disponibile")]
    public void Live_switch_distinguishes_absence_center_and_unknown_position(bool present, int? position,
        bool italian, string expected) =>
        Assert.Equal(expected, ControllerLiveModel.RawSwitchCaption(present, position, italian));

    [Theory]
    [InlineData(0, "up", "su", "↑")]
    [InlineData(1, "up-right", "su a destra", "↗")]
    [InlineData(2, "right", "destra", "→")]
    [InlineData(3, "down-right", "giù a destra", "↘")]
    [InlineData(4, "down", "giù", "↓")]
    [InlineData(5, "down-left", "giù a sinistra", "↙")]
    [InlineData(6, "left", "sinistra", "←")]
    [InlineData(7, "up-left", "su a sinistra", "↖")]
    public void Live_switch_keeps_the_raw_number_and_only_names_reported_directions(
        int position, string english, string italian, string glyph)
    {
        Assert.Equal($"Raw switch 0: position {position} ({glyph} {english})",
            ControllerLiveModel.RawSwitchCaption(true, position, false, visual: true));
        Assert.Equal($"Selettore grezzo 0: posizione {position} ({italian})",
            ControllerLiveModel.RawSwitchCaption(true, position, true));
        Assert.Equal("No raw switch reported.",
            ControllerLiveModel.RawSwitchCaption(false, position, false, visual: true));
    }

    [Fact]
    public void Only_an_observed_direction_change_updates_the_last_raw_control()
    {
        string? Describe(int? before, int? after) => ControllerLiveModel.DescribeChange(null, null, null, null,
            previousSwitchPosition: before, switchPosition: after);
        Assert.Null(Describe(null, 1));
        Assert.Null(Describe(8, 1));
        Assert.Null(Describe(1, null));
        Assert.Null(Describe(1, -1));
        Assert.Null(Describe(1, 1));
        Assert.Equal("raw switch 0: position 1 (up-right)", Describe(-1, 1));
        Assert.Equal("raw switch 0: position 7 (up-left)", Describe(1, 7));
    }

    [Fact]
    public void Direction_changes_win_over_axes_but_not_a_simultaneous_new_button()
    {
        Assert.Equal("selettore grezzo 0: posizione 3 (giù a destra)",
            ControllerLiveModel.DescribeChange(null, [0.0], null, [0.9],
                italian: true, previousSwitchPosition: 2, switchPosition: 3));
        Assert.Equal("button 0", ControllerLiveModel.DescribeChange([false], [0.0], [true], [0.9],
            previousSwitchPosition: 2, switchPosition: 3));
        Assert.Equal("axis 0", ControllerLiveModel.DescribeChange([false], [0.0], [false], [0.9],
            previousSwitchPosition: 3, switchPosition: 3));
    }

    [Fact]
    public void Live_view_displays_current_pressed_state_independently_of_the_last_edge()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ControllerLiveView.cs"));
        int reset = view.IndexOf("_previousButtons = null;", StringComparison.Ordinal);
        int start = view.IndexOf("_timer.Start();", StringComparison.Ordinal);
        int currentState = view.IndexOf("UpdateButtonStates(buttons);", StringComparison.Ordinal);
        int edge = view.IndexOf("ControllerLiveModel.DescribeChange(_previousButtons, _previousAxes, buttons, axes,", StringComparison.Ordinal);
        int nextBaseline = view.IndexOf("_previousButtons = buttons;", StringComparison.Ordinal);
        Assert.True(reset >= 0 && reset < start && start < currentState && currentState < edge && edge < nextBaseline);
    }

    [Fact]
    public void Live_hat_visual_and_accessible_caption_use_the_same_raw_observation()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ControllerLiveView.cs"));
        Assert.Contains("int? switchPosition = hasSwitch ? source.FirstRawSwitchPosition : null;", view);
        Assert.Contains("RawSwitchCaption(hasSwitch, switchPosition, IsItalian, visual: true)", view);
        Assert.Contains("SetName(_rawSwitch, ControllerLiveModel.RawSwitchCaption(hasSwitch, switchPosition, IsItalian))", view);
        Assert.Contains("previousSwitchPosition: _previousSwitchPosition, switchPosition: switchPosition", view);

        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "WindowsRawGamepadSource.cs"));
        string[] directions = ["Up", "UpRight", "Right", "DownRight", "Down", "DownLeft", "Left", "UpLeft"];
        for (int i = 0; i < directions.Length; i++)
            Assert.Contains($"GameControllerSwitchPosition.{directions[i]} => {i},", source);
    }

}
