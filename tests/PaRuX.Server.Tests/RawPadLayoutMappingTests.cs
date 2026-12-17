using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Synthetic raw states for several pad layouts (no hardware): presets and the generic fallback go through the mapper, and
/// the guided-mapping model detects each control kind and builds a working mapping for a pad with no preset at all.
/// </summary>
public sealed class RawPadLayoutMappingTests
{
    [Theory]
    [InlineData(WizardControl.Axis)]
    [InlineData(WizardControl.StickUp)]
    [InlineData(WizardControl.Trigger)]
    [InlineData(WizardControl.Dpad)]
    public void Equal_strongest_raw_axes_never_identify_a_control_even_with_a_new_button(WizardControl step)
    {
        var baseline = State(4, 3);
        var tied = State(4, 3, pressed: [1], moved: [(0, 0.75), (2, -0.75)]);

        Assert.True(RawMappingWizardModel.Detect(step, baseline, tied).IsNone);

        var distinct = State(4, 3, pressed: [1], moved: [(0, 0.75), (1, -0.75), (2, -1.0)]);
        Assert.Equal(new DetectedControl(DetectedKind.Axis, 2, -1), RawMappingWizardModel.Detect(step, baseline, distinct));
    }

    [Fact]
    public void Ambiguous_axis_frame_breaks_the_settled_sequence_and_needs_three_fresh_hits()
    {
        var baseline = State(4, 3);
        var distinct = State(4, 3, moved: [(2, 0.75)]);
        var tied = State(4, 3, moved: [(0, -0.75), (2, 0.75)]);
        var window = new RawMappingSampleWindow();
        bool Observe(RawGamepadState state, int milliseconds) =>
            window.Observe(RawMappingWizardModel.Detect(WizardControl.Axis, baseline, state),
                TimeSpan.FromMilliseconds(milliseconds));

        Assert.False(Observe(distinct, 600));
        Assert.False(Observe(distinct, 650));
        Assert.False(Observe(tied, 700));
        Assert.False(Observe(distinct, 750));
        Assert.False(Observe(distinct, 800));
        Assert.True(Observe(distinct, 850));
    }

    [Theory]
    [InlineData(720, true)]
    [InlineData(721, false)]
    [InlineData(600, false)]
    [InlineData(590, false)]
    public void Wizard_requires_consecutive_monotonic_samples_within_the_same_window(int second, bool accepts)
    {
        var timing = new RawMappingSampleWindow();
        var button = new DetectedControl(DetectedKind.Button, 4);
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(599)));
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(600)));
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(second)));
        Assert.Equal(accepts, timing.Observe(button, TimeSpan.FromMilliseconds(second + 40)));
    }

    [Fact]
    public void Wizard_invalid_read_breaks_a_deliberate_press()
    {
        var timing = new RawMappingSampleWindow();
        var button = new DetectedControl(DetectedKind.Button, 4);
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(600)));
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(640)));
        Assert.False(timing.Observe(default, TimeSpan.FromMilliseconds(680)));
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(720)));
        Assert.False(timing.Observe(button, TimeSpan.FromMilliseconds(760)));
        Assert.True(timing.Observe(button, TimeSpan.FromMilliseconds(800)));
    }

    [Theory]
    [InlineData(WizardControl.StickUp, 0, -1, -1)]
    [InlineData(WizardControl.Trigger, -1, 1, 1)]
    [InlineData(WizardControl.Trigger, 1, -1, -1)]
    [InlineData(WizardControl.Dpad, 0, 1, 1)]
    public void Guided_axis_waits_for_release_and_keeps_the_observed_direction_and_range(
        WizardControl step, double rest, double moved, int direction)
    {
        var baseline = State(4, 3, moved: [(1, rest)]);
        var held = State(4, 3, moved: [(1, moved)]);
        var window = new RawMappingSampleWindow();
        bool Observe(RawGamepadState state, int at, out DetectedControl captured) =>
            window.ObserveGesture(RawMappingWizardModel.Detect(step, baseline, state), state,
                TimeSpan.FromMilliseconds(at), out captured);
        foreach (int at in new[] { 600, 640, 680, 720 })
            Assert.False(Observe(held, at, out _));

        Assert.False(Observe(baseline, 760, out _));
        Assert.False(Observe(held, 800, out _)); // first neutral sample did not survive a fresh excursion
        Assert.False(Observe(baseline, 840, out _));
        Assert.True(Observe(baseline, 880, out DetectedControl captured));
        Assert.Equal(new DetectedControl(DetectedKind.Axis, 1, direction, rest), captured);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("regression")]
    [InlineData("different-axis")]
    [InlineData("different-layout")]
    [InlineData("nonfinite-axis")]
    public void Retired_axis_candidate_cannot_be_confirmed_by_a_later_release(string variant)
    {
        var baseline = State(4, 3);
        var reached = State(4, 3, moved: [(0, 1d)]);
        var window = new RawMappingSampleWindow();
        bool Observe(RawGamepadState state, int at) =>
            window.ObserveGesture(RawMappingWizardModel.Detect(WizardControl.Trigger, baseline, state), state,
                TimeSpan.FromMilliseconds(at), out _);
        Assert.False(Observe(reached, 600));
        Assert.False(Observe(reached, 640));
        Assert.False(Observe(reached, 680));
        Assert.False(Observe(baseline, 720));
        int next = variant switch { "gap" => 841, "regression" => 700, _ => 760 };
        var changed = variant switch
        {
            "different-layout" => State(5, 3),
            "different-axis" => State(4, 3, moved: [(1, -1d)]),
            "nonfinite-axis" => State(4, 3, moved: [(0, double.NaN)]),
            _ => baseline
        };
        Assert.False(Observe(changed, next));
        Assert.False(Observe(baseline, next + 40));
        Assert.False(Observe(baseline, next + 80));
        Assert.False(Observe(reached, next + 120));
        Assert.False(Observe(reached, next + 160));
        Assert.False(Observe(reached, next + 200));
        Assert.False(Observe(baseline, next + 240));
        Assert.True(Observe(baseline, next + 280));
    }

    [Theory]
    [InlineData(DetectedKind.Button)]
    [InlineData(DetectedKind.Hat)]
    public void Digital_controls_keep_their_existing_confirmation_without_waiting_for_axis_release(DetectedKind kind)
    {
        var window = new RawMappingSampleWindow();
        var state = State(4, 3);
        var hit = new DetectedControl(kind, 0);
        Assert.False(window.ObserveGesture(hit, state, TimeSpan.FromMilliseconds(600), out _));
        Assert.False(window.ObserveGesture(hit, state, TimeSpan.FromMilliseconds(640), out _));
        Assert.True(window.ObserveGesture(hit, state, TimeSpan.FromMilliseconds(680), out var confirmed));
        Assert.Equal(hit, confirmed);
    }

    [Fact]
    public void Wizard_updates_the_draft_from_confirmed_gesture_not_the_held_frame()
    {
        const string relative = "src/PaRuX.App/Views/ControllerMappingWizard.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string poll = view[view.IndexOf("private void Poll()", StringComparison.Ordinal)..];
        Assert.Contains("if (_sampleWindow.ObserveGesture(hit, state, elapsed, out DetectedControl confirmed)) Advance(confirmed);", poll);
        Assert.DoesNotContain("Advance(hit)", poll);
        Assert.DoesNotContain("Save(", poll);
    }

    [Theory]
    [InlineData(DpadDirection.Up, 0, "↑")]
    [InlineData(DpadDirection.Right, 2, "→")]
    [InlineData(DpadDirection.Down, 4, "↓")]
    [InlineData(DpadDirection.Left, 6, "←")]
    public void Only_the_requested_canonical_hat_direction_can_finish_the_chosen_wizard_step(
        DpadDirection requested, int canonical, string glyph)
    {
        var initial = State(2, 2);
        foreach (int position in Enumerable.Range(0, 9))
        {
            var map = new PadMapping { HatIsDpad = false, DpadXAxis = 0, DpadYAxis = 1 };
            DetectedControl observed = RawMappingWizardModel.Detect(WizardControl.Dpad, initial, State(2, 2, position));
            Assert.Equal(position == canonical, RawMappingWizardModel.IsExactDpadHat(requested, observed));
            Assert.Equal(position == canonical, RawMappingWizardModel.ApplyDpad(map, requested, observed));
            if (position == canonical)
            {
                Assert.True(map.HatIsDpad);
                Assert.Null(map.DpadXAxis);
                Assert.Null(map.DpadYAxis);
            }
            else
            {
                Assert.False(map.HatIsDpad);
                Assert.Equal(0, map.DpadXAxis);
                Assert.Equal(1, map.DpadYAxis);
            }
        }
        Assert.Equal(glyph, RawMappingWizardModel.DpadGlyph(requested));
    }

    [Fact]
    public void Hat_identity_must_agree_and_a_held_read_does_not_complete_a_step()
    {
        var wrong = new DetectedControl(DetectedKind.Hat, 7, 0);
        Assert.False(RawMappingWizardModel.IsExactDpadHat(DpadDirection.Up, wrong));
        Assert.False(RawMappingWizardModel.IsExactDpadHat((DpadDirection)99, new(DetectedKind.Hat, 2, 2)));
        var held = State(2, 2, 0);
        Assert.True(RawMappingWizardModel.Detect(WizardControl.Dpad, held, held).IsNone);
    }

    [Theory]
    [InlineData(WizardControl.Button)]
    [InlineData(WizardControl.Trigger)]
    [InlineData(WizardControl.Dpad)]
    public void Ambiguous_new_presses_are_ignored_but_one_new_press_beside_a_held_button_is_learnable(WizardControl step)
    {
        var baseline = State(4, 2, pressed: [0]);
        Assert.True(RawMappingWizardModel.Detect(step, baseline, State(4, 2, pressed: [0, 1, 3])).IsNone);
        Assert.Equal(new DetectedControl(DetectedKind.Button, 3),
            RawMappingWizardModel.Detect(step, baseline, State(4, 2, pressed: [0, 3])));
    }

    [Theory]
    [InlineData(WizardControl.Button, 5, 2)]
    [InlineData(WizardControl.Axis, 4, 3)]
    [InlineData(WizardControl.Trigger, 4, 1)]
    [InlineData(WizardControl.Dpad, 3, 2)]
    public void A_changed_sample_layout_cannot_complete_any_wizard_step(WizardControl step, int buttons, int axes)
    {
        var after = State(buttons, axes, hat: 0, pressed: [1], moved: [(0, 0.9)]);
        Assert.True(RawMappingWizardModel.Detect(step, State(4, 2), after).IsNone);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Nonfinite_axis_rest_cannot_invent_motion_and_other_observed_axes_still_work(double unknown)
    {
        var baseline = State(4, 2, moved: [(0, unknown)]);
        Assert.True(RawMappingWizardModel.Detect(WizardControl.Trigger, baseline,
            State(4, 2, moved: [(0, 1.0)])).IsNone);
        Assert.Equal(new DetectedControl(DetectedKind.Axis, 1, 1, 0),
            RawMappingWizardModel.Detect(WizardControl.Trigger, baseline,
                State(4, 2, moved: [(0, 1.0), (1, 0.7)])));
    }

    [Theory]
    [InlineData(-2, 0)]
    [InlineData(-1, 8)]
    public void An_unknown_switch_sample_is_not_center_and_cannot_complete_a_dpad_step(int before, int after) =>
        Assert.True(RawMappingWizardModel.Detect(WizardControl.Dpad, State(2, 2, before), State(2, 2, after)).IsNone);

    [Theory]
    [InlineData(true, 1.0)]
    [InlineData(false, 1.0)]
    [InlineData(true, 0.0)]
    [InlineData(false, 0.0)]
    public void Guided_reversed_trigger_preserves_rest_full_travel_and_the_other_trigger(bool leftFirst, double invertedRest)
    {
        var rest = State(4, 2, moved: [(0, invertedRest), (1, -1.0)]);
        var left = State(4, 2, moved: [(0, -1.0), (1, -1.0)]);
        var right = State(4, 2, moved: [(0, invertedRest), (1, 1.0)]);
        var map = new PadMapping();
        var leftHit = RawMappingWizardModel.Detect(WizardControl.Trigger, rest, left);
        var rightHit = RawMappingWizardModel.Detect(WizardControl.Trigger, rest, right);
        RawMappingWizardModel.ApplyTrigger(map, leftFirst, leftFirst ? leftHit : rightHit);
        RawMappingWizardModel.ApplyTrigger(map, !leftFirst, leftFirst ? rightHit : leftHit);

        string dir = Path.Combine(Path.GetTempPath(), "parux-trigger-polarity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RawPadMappingStore(dir);
            Assert.True(store.Save("fixture-pad", map, out string? saveError), saveError);
            PadMapping? restored = new RawPadMappingStore(dir).Load("fixture-pad", out string? loadError);
            Assert.Null(loadError);
            Assert.NotNull(restored);
            foreach (var candidate in new[] { map, map.Clone(), restored! })
            {
                Assert.Equal((0, 0), Pressures(rest, candidate));
                Assert.Equal((255, 0), Pressures(left, candidate));
                Assert.Equal((0, 255), Pressures(right, candidate));
                Assert.Equal((128, 0), Pressures(State(4, 2, moved: [(0, (invertedRest - 1) / 2), (1, -1.0)]), candidate));
                Assert.Equal((0, 0), Pressures(State(4, 2, moved: [(0, double.NaN), (1, -1.0)]), candidate));
            }

            // Switching this trigger to a digital button must clear its stored analogue polarity.
            RawMappingWizardModel.ApplyTrigger(map, true, new(DetectedKind.Button, 0));
            Assert.Equal((255, 0), Pressures(State(4, 2, pressed: [0], moved: [(1, -1.0)]), map));
            Assert.Equal((0, 0), Pressures(rest, map));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

        static (int, int) Pressures(RawGamepadState state, PadMapping mapping)
        {
            Xbox360Report report = GenericPadMapper.Map(state, mapping);
            return (report.LeftTrigger, report.RightTrigger);
        }
    }

    [Theory]
    [InlineData(-1.0, 1.0)]
    [InlineData(1.0, -1.0)]
    public void Independently_learned_opposite_stick_polarities_both_produce_xinput_up(double left, double right)
    {
        var rest = State(4, 2);
        var leftHit = RawMappingWizardModel.Detect(WizardControl.StickUp, rest, State(4, 2, moved: [(0, left)]));
        var rightHit = RawMappingWizardModel.Detect(WizardControl.StickUp, rest, State(4, 2, moved: [(1, right)]));
        var mapping = new PadMapping
        {
            LeftYAxis = leftHit.Index, RightYAxis = rightHit.Index,
            InvertLeftY = RawMappingWizardModel.StickUpNeedsInvert(leftHit),
            InvertRightY = RawMappingWizardModel.StickUpNeedsInvert(rightHit)
        };

        Xbox360Report output = GenericPadMapper.Map(State(4, 2, moved: [(0, left), (1, right)]), mapping);
        Assert.Equal(((short)32767, (short)32767), (output.LeftY, output.RightY));
    }

    [Theory]
    [InlineData(DpadDirection.Up, Xbox360Report.DpadUp)]
    [InlineData(DpadDirection.Down, Xbox360Report.DpadDown)]
    [InlineData(DpadDirection.Left, Xbox360Report.DpadLeft)]
    [InlineData(DpadDirection.Right, Xbox360Report.DpadRight)]
    public void Relearning_a_dpad_button_replaces_old_bindings_for_only_that_direction(DpadDirection direction, ushort bit)
    {
        ushort other = direction == DpadDirection.Up ? Xbox360Report.DpadRight : Xbox360Report.DpadUp;
        var mapping = new PadMapping { HatIsDpad = false };
        mapping.Buttons[12] = bit;
        mapping.Buttons[13] = bit;
        mapping.Buttons[10] = other;
        mapping.Buttons[0] = Xbox360Report.A;
        var before = State(16, 0);
        var after = State(16, 0, pressed: [15]);
        var learned = RawMappingWizardModel.Detect(WizardControl.Dpad, before, after);
        for (int i = 0; i < 2; i++)
            Assert.False(RawMappingWizardModel.ApplyDpad(mapping, direction, learned));

        Assert.Equal(15, Assert.Single(mapping.Buttons.Where(entry => entry.Value == bit)).Key);
        Assert.Equal(other, mapping.Buttons[10]);
        Assert.Equal(Xbox360Report.A, mapping.Buttons[0]);
        Assert.Equal(0, GenericPadMapper.Map(State(16, 0, pressed: [12, 13]), mapping).Buttons);
        Assert.Equal(bit, GenericPadMapper.Map(after, mapping.Clone()).Buttons);
        string dir = Path.Combine(Path.GetTempPath(), "parux-dpad-relearn-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(new RawPadMappingStore(dir).Save("test-pad", mapping, out string? saveError), saveError);
            PadMapping? restored = new RawPadMappingStore(dir).Load("test-pad", out string? loadError);
            Assert.Null(loadError);
            Assert.NotNull(restored);
            Assert.Equal(15, Assert.Single(restored!.Buttons.Where(entry => entry.Value == bit)).Key);
            Assert.Equal(bit, GenericPadMapper.Map(after, restored).Buttons);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Relearning_a_dpad_button_preserves_the_existing_one_target_per_physical_button_rule()
    {
        var mapping = new PadMapping { HatIsDpad = false };
        mapping.Buttons[9] = Xbox360Report.DpadLeft;
        mapping.Buttons[10] = Xbox360Report.DpadRight;
        mapping.Buttons[11] = Xbox360Report.DpadUp;

        RawMappingWizardModel.ApplyDpad(mapping, DpadDirection.Left, new(DetectedKind.Button, 10));

        Assert.False(mapping.Buttons.ContainsKey(9));
        Assert.Equal(Xbox360Report.DpadLeft, mapping.Buttons[10]);
        Assert.Equal(Xbox360Report.DpadUp, mapping.Buttons[11]);
        Assert.DoesNotContain(mapping.Buttons, entry => entry.Value == Xbox360Report.DpadRight);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Learning_a_dpad_axis_retires_both_old_button_paths_on_its_plane(bool vertical)
    {
        var mapping = new PadMapping { HatIsDpad = true, DpadXAxis = vertical ? 1 : null, DpadYAxis = vertical ? null : 1 };
        ushort first = vertical ? Xbox360Report.DpadUp : Xbox360Report.DpadLeft;
        ushort opposite = vertical ? Xbox360Report.DpadDown : Xbox360Report.DpadRight;
        ushort otherPlane = vertical ? Xbox360Report.DpadRight : Xbox360Report.DpadDown;
        mapping.Buttons[5] = first;
        mapping.Buttons[6] = opposite;
        mapping.Buttons[7] = otherPlane;
        mapping.Buttons[8] = Xbox360Report.A;
        RawMappingWizardModel.ApplyDpad(mapping, vertical ? DpadDirection.Up : DpadDirection.Left,
            new(DetectedKind.Axis, 0, -1));

        Assert.False(mapping.HatIsDpad);
        Assert.Equal(0, GenericPadMapper.Map(State(9, 2, hat: 0, pressed: [5, 6]), mapping).Buttons);
        Assert.Equal(first, GenericPadMapper.Map(State(9, 2, moved: [(0, -1.0)]), mapping).Buttons);
        Assert.Equal(opposite, GenericPadMapper.Map(State(9, 2, moved: [(0, 1.0)]), mapping).Buttons);
        Assert.Equal(otherPlane, GenericPadMapper.Map(State(9, 2, moved: [(1, 1.0)]), mapping).Buttons);
        Assert.Equal(otherPlane | Xbox360Report.A, GenericPadMapper.Map(State(9, 2, pressed: [7, 8]), mapping).Buttons);
    }

    private static RawGamepadState State(int buttons, int axes, int hat = -1, double axisRest = 0, int[]? pressed = null,
        (int Index, double Value)[]? moved = null)
    {
        var b = new bool[buttons];
        foreach (int i in pressed ?? Array.Empty<int>()) b[i] = true;
        var a = new double[axes];
        Array.Fill(a, axisRest);
        foreach (var (index, value) in moved ?? Array.Empty<(int, double)>()) a[index] = value;
        return new RawGamepadState(b, a, hat);
    }

    // ---------------------------------------------------------------- presets through the mapper

    [Theory]
    [InlineData(0x18D1, 0x9400, 15, 6)]   // Google Stadia
    [InlineData(0x2DC8, 0x2101, 15, 6)]   // 8BitDo SN30 Pro
    [InlineData(0x054C, 0x09CC, 14, 6)]   // DualShock 4 v2
    [InlineData(0x057E, 0x2009, 14, 4)]   // Switch Pro
    public void Every_preset_validates_and_maps_south_button_hat_and_a_pushed_stick(int vid, int pid, int buttons, int axes)
    {
        PadMappingPreset preset = PadMappingPresets.Find((ushort)vid, (ushort)pid)!;
        Assert.NotNull(preset);
        Assert.Null(preset.Mapping.Validate());
        Assert.Equal(RawPadRoute.NeedsForwarding, PadMappingPresets.Classify((ushort)vid, (ushort)pid));

        // Rest: signed triggers rest at -1, sticks at 0; nothing may leak.
        var rest = State(buttons, axes, axisRest: 0, moved: Rests(preset.Mapping));
        Xbox360Report neutral = GenericPadMapper.Map(rest, preset.Mapping);
        Assert.Equal(0, neutral.Buttons);
        Assert.Equal((byte)0, neutral.LeftTrigger);
        Assert.Equal((byte)0, neutral.RightTrigger);

        int south = preset.Mapping.Buttons.First(kv => kv.Value == Xbox360Report.A).Key;
        Xbox360Report a = GenericPadMapper.Map(State(buttons, axes, pressed: new[] { south }, moved: Rests(preset.Mapping)), preset.Mapping);
        Assert.Equal(Xbox360Report.A, a.Buttons);

        Xbox360Report right = GenericPadMapper.Map(State(buttons, axes, hat: 2, moved: Rests(preset.Mapping)), preset.Mapping);
        Assert.Equal(Xbox360Report.DpadRight, right.Buttons);

        // Stick pushed up (HID value -1) must become XInput Y positive.
        int ly = preset.Mapping.LeftYAxis!.Value;
        var up = Rests(preset.Mapping).Where(r => r.Index != ly).Append((ly, -1.0)).ToArray();
        Assert.True(GenericPadMapper.Map(State(buttons, axes, moved: up), preset.Mapping).LeftY > 30000);
    }

    private static (int Index, double Value)[] Rests(PadMapping m)
    {
        double rest = m.TriggerAxisIsSigned ? -1.0 : 0.0;
        var list = new List<(int, double)>();
        if (m.LeftTriggerAxis is { } l) list.Add((l, rest));
        if (m.RightTriggerAxis is { } r) list.Add((r, rest));
        return list.ToArray();
    }

    [Fact]
    public void Stadia_triggers_are_axes_and_switch_pro_triggers_are_buttons()
    {
        PadMapping stadia = PadMappingPresets.Find(0x18D1, 0x9400)!.Mapping;
        var pulled = State(15, 6, moved: new[] { (stadia.LeftTriggerAxis!.Value, 1.0), (stadia.RightTriggerAxis!.Value, 0.0) });
        Xbox360Report s = GenericPadMapper.Map(pulled, stadia);
        Assert.Equal((byte)255, s.LeftTrigger);
        Assert.InRange(s.RightTrigger, (byte)127, (byte)128);

        PadMapping pro = PadMappingPresets.Find(0x057E, 0x2009)!.Mapping;
        Assert.Null(pro.LeftTriggerAxis);
        Xbox360Report p = GenericPadMapper.Map(State(14, 4, pressed: new[] { pro.LeftTriggerButton!.Value }), pro);
        Assert.Equal((byte)255, p.LeftTrigger);
        Assert.Equal((byte)0, p.RightTrigger);
    }

    // ---------------------------------------------------------------- generic fallback as the starting point

    [Fact]
    public void Generic_start_for_an_unknown_pad_is_built_from_its_counts_and_is_never_verified()
    {
        PadMappingPreset? start = RawMappingWizardModel.GenericStart("Mystery pad", 0x1234, 0x5678, 12, 6, 1);
        Assert.NotNull(start);
        Assert.False(start!.Verified);
        Assert.Null(start.Mapping.Validate());
        Xbox360Report r = GenericPadMapper.Map(State(12, 6, hat: 0, pressed: new[] { 0, 7 }), start.Mapping);
        Assert.Equal(Xbox360Report.A | Xbox360Report.Start | Xbox360Report.DpadUp, r.Buttons);
        // Not a pad: refused, so a mouse or keyboard is never offered.
        Assert.Null(RawMappingWizardModel.GenericStart("Mouse", 1, 2, 3, 2, 0));
        Assert.Null(RawMappingWizardModel.GenericStart("Wheel", 1, 2, 12, 1, 0));
    }

    [Fact]
    public void Generic_start_without_a_hat_still_works_for_a_pad_with_two_axes()
    {
        PadMappingPreset? start = RawMappingWizardModel.GenericStart("Old pad", 0x0079, 0x0006, 10, 4, 0);
        Assert.NotNull(start);
        Assert.False(start!.Mapping.HatIsDpad);
        Xbox360Report r = GenericPadMapper.Map(State(10, 4, moved: new[] { (0, 1.0) }), start.Mapping);
        Assert.True(r.LeftX > 20000);
    }

    // ---------------------------------------------------------------- wizard model: detection per control kind

    [Fact]
    public void Button_detection_ignores_a_button_that_was_already_held_in_the_baseline()
    {
        var baseline = State(12, 4, pressed: new[] { 3 });
        var now = State(12, 4, pressed: new[] { 3, 9 });
        DetectedControl c = RawMappingWizardModel.Detect(WizardControl.Button, baseline, now);
        Assert.Equal(DetectedKind.Button, c.Kind);
        Assert.Equal(9, c.Index);
        Assert.True(RawMappingWizardModel.Detect(WizardControl.Button, baseline, baseline).IsNone);
    }

    [Fact]
    public void Axis_detection_reports_index_direction_and_rest_and_picks_the_largest_move()
    {
        var baseline = State(8, 6, axisRest: 0);
        var now = State(8, 6, moved: new[] { (2, 0.6), (4, -1.0) });
        DetectedControl c = RawMappingWizardModel.Detect(WizardControl.Axis, baseline, now);
        Assert.Equal((DetectedKind.Axis, 4, -1), (c.Kind, c.Index, c.Direction));
        // A resting-off-centre stick does not count; only the move since the baseline does.
        var offCentre = State(8, 6, moved: new[] { (1, 0.45) });
        Assert.True(RawMappingWizardModel.Detect(WizardControl.Axis, offCentre, offCentre).IsNone);
    }

    [Theory]
    [InlineData(-1, true)]    // up lowers the value (typical HID): invert
    [InlineData(1, false)]    // up raises the value: no inversion
    public void Stick_up_decides_the_vertical_inversion(int direction, bool invert)
    {
        double value = direction;
        DetectedControl c = RawMappingWizardModel.Detect(WizardControl.StickUp, State(4, 4), State(4, 4, moved: new[] { (1, value) }));
        Assert.Equal(invert, RawMappingWizardModel.StickUpNeedsInvert(c));
    }

    [Fact]
    public void Trigger_detection_finds_an_axis_with_its_range_or_a_plain_button()
    {
        // Signed (rest -1) analogue trigger that also raises a button at full travel: the axis wins.
        var baseline = State(12, 6, moved: new[] { (5, -1.0) });
        var now = State(12, 6, pressed: new[] { 6 }, moved: new[] { (5, 1.0) });
        DetectedControl axis = RawMappingWizardModel.Detect(WizardControl.Trigger, baseline, now);
        Assert.Equal((DetectedKind.Axis, 5), (axis.Kind, axis.Index));
        var map = new PadMapping();
        RawMappingWizardModel.ApplyTrigger(map, left: true, axis);
        Assert.Equal(5, map.LeftTriggerAxis);
        Assert.True(map.LeftTriggerAxisIsSigned);

        // Unsigned (rest 0..1) trigger.
        var unsignedNow = State(12, 6, moved: new[] { (5, 1.0) });
        DetectedControl u = RawMappingWizardModel.Detect(WizardControl.Trigger, State(12, 6), unsignedNow);
        RawMappingWizardModel.ApplyTrigger(map, left: false, u);
        Assert.False(map.RightTriggerAxisIsSigned);
        Assert.Equal((byte)255, GenericPadMapper.Map(unsignedNow, map).RightTrigger);

        // Digital trigger: only a button changes.
        DetectedControl btn = RawMappingWizardModel.Detect(WizardControl.Trigger, State(14, 4), State(14, 4, pressed: new[] { 6 }));
        Assert.Equal((DetectedKind.Button, 6), (btn.Kind, btn.Index));
        RawMappingWizardModel.ApplyTrigger(map, left: true, btn);
        Assert.Null(map.LeftTriggerAxis);
        Assert.Equal(6, map.LeftTriggerButton);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Learning_the_second_analogue_trigger_does_not_change_the_first_range(bool signedFirst)
    {
        var map = new PadMapping { TriggerAxisIsSigned = true };
        var signed = new DetectedControl(DetectedKind.Axis, 0, 1, -1.0);
        var unsigned = new DetectedControl(DetectedKind.Axis, 1, 1, 0.0);
        if (signedFirst)
        {
            RawMappingWizardModel.ApplyTrigger(map, true, signed);
            RawMappingWizardModel.ApplyTrigger(map, false, unsigned);
        }
        else
        {
            RawMappingWizardModel.ApplyTrigger(map, false, unsigned);
            RawMappingWizardModel.ApplyTrigger(map, true, signed);
        }

        var copy = map.Clone();
        var rest = GenericPadMapper.Map(State(4, 2, moved: [(0, -1.0)]), copy);
        Assert.Equal((0, 0), ((int)rest.LeftTrigger, (int)rest.RightTrigger));
        var bothHalf = GenericPadMapper.Map(State(4, 2, moved: [(1, 0.5)]), copy);
        Assert.Equal((128, 128), ((int)bothHalf.LeftTrigger, (int)bothHalf.RightTrigger));
        RawMappingWizardModel.ApplyTrigger(copy, true, new(DetectedKind.Button, 2));
        Assert.Null(copy.LeftTriggerAxis);
        Assert.Equal((byte)255, GenericPadMapper.Map(State(4, 2, pressed: [2]), copy).LeftTrigger);
        Assert.Equal((byte)0, GenericPadMapper.Map(State(4, 2, pressed: [2]), copy).RightTrigger);
    }

    // ---------------------------------------------------------------- wizard model: D-pad kinds and a full build for a pad with no preset

    [Fact]
    public void Dpad_as_hat_covers_all_four_directions_in_one_step_and_clears_other_dpad_sources()
    {
        var map = new PadMapping { DpadXAxis = 6, DpadYAxis = 7 };
        map.Buttons[14] = Xbox360Report.DpadUp;
        DetectedControl hat = RawMappingWizardModel.Detect(WizardControl.Dpad, State(8, 4, hat: -1), State(8, 4, hat: 0));
        Assert.Equal(DetectedKind.Hat, hat.Kind);
        Assert.True(RawMappingWizardModel.ApplyDpad(map, DpadDirection.Up, hat));
        Assert.True(map.HatIsDpad);
        Assert.Null(map.DpadXAxis);
        Assert.DoesNotContain(map.Buttons, kv => kv.Value == Xbox360Report.DpadUp);
    }

    [Fact]
    public void Dpad_as_digital_axes_is_detected_per_direction_and_maps_both_ways()
    {
        var map = new PadMapping();
        // This pad: axis 6 horizontal (right = +1), axis 7 vertical but UP = +1 (inverted relative to the default).
        foreach (var (dir, axis, value) in new[]
                 { (DpadDirection.Up, 7, 1.0), (DpadDirection.Down, 7, -1.0), (DpadDirection.Left, 6, -1.0), (DpadDirection.Right, 6, 1.0) })
        {
            DetectedControl c = RawMappingWizardModel.Detect(WizardControl.Dpad, State(8, 8), State(8, 8, moved: new[] { (axis, value) }));
            Assert.False(RawMappingWizardModel.ApplyDpad(map, dir, c));
        }
        Assert.False(map.HatIsDpad);
        Assert.Equal((6, 7, false, true), (map.DpadXAxis!.Value, map.DpadYAxis!.Value, map.InvertDpadX, map.InvertDpadY));
        Assert.Equal(Xbox360Report.DpadUp, GenericPadMapper.Map(State(8, 8, moved: new[] { (7, 1.0) }), map).Buttons);
        Assert.Equal(Xbox360Report.DpadDown, GenericPadMapper.Map(State(8, 8, moved: new[] { (7, -1.0) }), map).Buttons);
        Assert.Equal(Xbox360Report.DpadLeft | Xbox360Report.DpadDown,
            GenericPadMapper.Map(State(8, 8, moved: new[] { (6, -1.0), (7, -1.0) }), map).Buttons);
        Assert.Equal(0, GenericPadMapper.Map(State(8, 8, moved: new[] { (6, 0.3) }), map).Buttons);
    }

    [Fact]
    public void Dpad_as_four_buttons_is_detected_and_maps()
    {
        var map = new PadMapping();
        foreach (var (dir, index) in new[] { (DpadDirection.Up, 12), (DpadDirection.Down, 13), (DpadDirection.Left, 14), (DpadDirection.Right, 15) })
        {
            DetectedControl c = RawMappingWizardModel.Detect(WizardControl.Dpad, State(16, 4), State(16, 4, pressed: new[] { index }));
            Assert.Equal(DetectedKind.Button, c.Kind);
            RawMappingWizardModel.ApplyDpad(map, dir, c);
        }
        Assert.Null(map.Validate());
        Assert.Equal(Xbox360Report.DpadLeft, GenericPadMapper.Map(State(16, 4, pressed: new[] { 14 }), map).Buttons);
    }

    [Fact]
    public void A_pad_with_no_preset_and_an_axis_dpad_with_button_triggers_can_be_mapped_end_to_end()
    {
        // Start from the generic layout, then let the wizard model override what this particular pad does differently.
        PadMapping map = RawMappingWizardModel.GenericStart("Odd pad", 0x1111, 0x2222, 13, 8, 0)!.Mapping.Clone();
        RawMappingWizardModel.ApplyTrigger(map, true, new DetectedControl(DetectedKind.Button, 10));
        RawMappingWizardModel.ApplyTrigger(map, false, new DetectedControl(DetectedKind.Button, 11));
        RawMappingWizardModel.ApplyDpad(map, DpadDirection.Right, new DetectedControl(DetectedKind.Axis, 6, 1, 0));
        RawMappingWizardModel.ApplyDpad(map, DpadDirection.Down, new DetectedControl(DetectedKind.Axis, 7, 1, 0));
        Assert.Null(map.Validate());

        Xbox360Report r = GenericPadMapper.Map(State(13, 8, pressed: new[] { 1, 10 }, moved: new[] { (6, 1.0) }), map);
        Assert.Equal(Xbox360Report.B | Xbox360Report.DpadRight, r.Buttons);
        Assert.Equal((byte)255, r.LeftTrigger);
        Assert.Equal((byte)0, r.RightTrigger);
    }

    [Fact]
    public void An_extended_mapping_survives_the_store_round_trip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "parux-layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RawPadMappingStore(dir);
            var map = new PadMapping { DpadXAxis = 6, DpadYAxis = 7, InvertDpadY = true, LeftTriggerButton = 10, HatIsDpad = false };
            Assert.True(store.Save("pad-xyz", map, out _));
            PadMapping loaded = store.Load("pad-xyz", out string? error)!;
            Assert.Null(error);
            Assert.Equal((6, 7, true, 10, false), (loaded.DpadXAxis!.Value, loaded.DpadYAxis!.Value, loaded.InvertDpadY, loaded.LeftTriggerButton!.Value, loaded.HatIsDpad));
            Assert.NotNull(map.Clone().DpadXAxis);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
