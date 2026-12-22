using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RawDpadVisitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_two_exact_buttons_replace_the_old_axis_without_touching_the_other_plane(bool vertical)
    {
        var mapping = Initial();
        var visit = new RawMappingDpadVisit();
        var first = vertical ? DpadDirection.Up : DpadDirection.Left;
        var second = vertical ? DpadDirection.Down : DpadDirection.Right;
        int axis = vertical ? 1 : 0;
        int otherAxis = vertical ? 0 : 1;
        string folder = Path.Combine(Path.GetTempPath(), "fixture-dpad-visit-" + Guid.NewGuid().ToString("N"));
        var store = new RawPadMappingStore(folder);
        try
        {
            Assert.True(store.Save("fixture-pad", mapping, out _));

            Assert.False(visit.Apply(mapping, first, ConfirmButton(0)));
            Assert.Equal(axis, vertical ? mapping.DpadYAxis : mapping.DpadXAxis);
            Assert.False(visit.Apply(mapping, second, ConfirmButton(1)));
            Assert.Null(vertical ? mapping.DpadYAxis : mapping.DpadXAxis);
            Assert.False(vertical ? mapping.InvertDpadY : mapping.InvertDpadX);
            Assert.Equal(otherAxis, vertical ? mapping.DpadXAxis : mapping.DpadYAxis);
            Assert.True(vertical ? mapping.InvertDpadX : mapping.InvertDpadY);
            Assert.Equal(Xbox360Report.A, mapping.Buttons[5]);
            Assert.Equal(0, GenericPadMapper.Map(Move(axis, 1), mapping).Buttons);
            Assert.Equal(RawMappingWizardModel.DpadBit(first),
                GenericPadMapper.Map(Press(0, axis, -1), mapping).Buttons);
            Assert.Equal(RawMappingWizardModel.DpadBit(second),
                GenericPadMapper.Map(Press(1, axis, 1), mapping).Buttons);
            var expectedOther = vertical ? Xbox360Report.DpadLeft : Xbox360Report.DpadUp;
            Assert.Equal(expectedOther, GenericPadMapper.Map(Move(otherAxis, 1), mapping).Buttons);

            // The wizard's draft mutation is not a save or a forward.
            var beforeReview = store.Load("fixture-pad", out _)!;
            Assert.Equal(axis, vertical ? beforeReview.DpadYAxis : beforeReview.DpadXAxis);
            Assert.True(store.Save("fixture-pad", mapping, out _)); // Simulate explicit existing Save.
            Assert.Equal(0, GenericPadMapper.Map(Move(axis, 1), store.Load("fixture-pad", out _)!).Buttons);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("skipped opposite")]
    [InlineData("new visit")]
    [InlineData("mixed plane")]
    [InlineData("same raw button")]
    [InlineData("opposite remapped")]
    [InlineData("axis remapped")]
    [InlineData("axis polarity edited")]
    public void Incomplete_conflicting_or_manually_changed_evidence_does_not_remove_an_axis(string scenario)
    {
        var mapping = Initial();
        var visit = new RawMappingDpadVisit();
        if (scenario == "skipped opposite") mapping.Buttons[4] = Xbox360Report.DpadUp; // Existing manual/preset value.
        else visit.Apply(mapping, DpadDirection.Up, ConfirmButton(0));

        if (scenario == "new visit") visit.Reset();
        if (scenario == "opposite remapped")
        {
            mapping.Buttons.Remove(0);
            mapping.Buttons[4] = Xbox360Report.DpadUp;
        }
        if (scenario == "axis remapped") mapping.DpadYAxis = 2;
        if (scenario == "axis polarity edited") mapping.InvertDpadY = false;

        visit.Apply(mapping, scenario == "mixed plane" ? DpadDirection.Left : DpadDirection.Down,
            ConfirmButton(scenario == "same raw button" ? 0 : 1));

        Assert.Equal(scenario == "axis remapped" ? 2 : 1, mapping.DpadYAxis);
        Assert.Equal(scenario != "axis polarity edited", mapping.InvertDpadY);
        Assert.Equal(0, mapping.DpadXAxis);
        Assert.True(mapping.InvertDpadX);
    }

    [Fact]
    public void A_confirmed_hat_keeps_its_existing_all_directions_behavior()
    {
        var mapping = Initial();
        var visit = new RawMappingDpadVisit();
        Assert.True(visit.Apply(mapping, DpadDirection.Up, new(DetectedKind.Hat, 0, 0)));
        Assert.True(mapping.HatIsDpad);
        Assert.Null(mapping.DpadXAxis);
        Assert.Null(mapping.DpadYAxis);
        Assert.Equal(Xbox360Report.DpadRight,
            GenericPadMapper.Map(new RawGamepadState(new bool[6], new double[3], 2), mapping).Buttons);
    }

    [Theory]
    [InlineData(PadHatTarget.LeftStick)]
    [InlineData(PadHatTarget.RightStick)]
    [InlineData(PadHatTarget.Dpad)]
    public void Button_relearning_does_not_disable_a_hat_mapped_to_a_different_control(PadHatTarget target)
    {
        var mapping = Initial();
        mapping.HatIsDpad = true;
        mapping.HatTarget = target;
        var visit = new RawMappingDpadVisit();
        visit.Apply(mapping, DpadDirection.Up, ConfirmButton(0));
        visit.Apply(mapping, DpadDirection.Down, ConfirmButton(1));

        var hatRight = new RawGamepadState(new bool[6], new double[3], 2);
        var report = GenericPadMapper.Map(hatRight, mapping);
        Assert.Equal(target != PadHatTarget.Dpad, mapping.HatIsDpad);
        Assert.Equal(target == PadHatTarget.LeftStick ? short.MaxValue : (short)0, report.LeftX);
        Assert.Equal(target == PadHatTarget.RightStick ? short.MaxValue : (short)0, report.RightX);
        Assert.Equal(0, report.Buttons);
    }

    [Fact]
    public void The_raw_editor_uses_a_fresh_visit_and_keeps_its_existing_confirmation_and_save_boundary()
    {
        string relative = "src/PaRuX.App/Views/GamingDevicesPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string panel = File.ReadAllText(Path.Combine(root.FullName, relative));
        string wizard = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ControllerMappingWizard.cs"));
        int visit = panel.IndexOf("var dpadVisit = new RawMappingDpadVisit();", StringComparison.Ordinal);
        Assert.True(visit >= 0);
        int start = panel.IndexOf("dpadVisit.Reset();", visit, StringComparison.Ordinal);
        int begin = panel.IndexOf("wizard.Begin(id, preset", start, StringComparison.Ordinal);
        Assert.True(visit >= 0 && start > visit && begin > start);
        Assert.Contains("DpadStep(dpadVisit, DpadDirection.Left", panel);
        Assert.Contains("ApplyDetected(m => all = visit.Apply(m, direction, d));", panel);
        Assert.Contains("if (_sampleWindow.ObserveGesture(hit, state, elapsed, out DetectedControl confirmed)) Advance(confirmed);", wizard);
        Assert.Contains("if (step.OnDetected is not null) skip = Math.Max(0, step.OnDetected(found));", wizard);
        Assert.Contains("() => store.Save(id, mapping, out saveError)", panel);
    }

    private static PadMapping Initial() => new()
    {
        HatIsDpad = false, DpadXAxis = 0, DpadYAxis = 1, InvertDpadX = true, InvertDpadY = true,
        Buttons = new() { [5] = Xbox360Report.A }
    };

    private static RawGamepadState Move(int axis, double value) => Press(-1, axis, value);

    private static RawGamepadState Press(int index, int axis = 0, double value = 0)
    {
        var buttons = new bool[6];
        if (index >= 0) buttons[index] = true;
        var axes = new double[3];
        axes[axis] = value;
        return new(buttons, axes, -1);
    }

    private static DetectedControl ConfirmButton(int index)
    {
        var state = Press(index);
        var hit = RawMappingWizardModel.Detect(WizardControl.Dpad, Press(-1), state);
        var window = new RawMappingSampleWindow();
        Assert.False(window.ObserveGesture(hit, state, TimeSpan.FromMilliseconds(600), out _));
        Assert.False(window.ObserveGesture(hit, state, TimeSpan.FromMilliseconds(640), out _));
        Assert.True(window.ObserveGesture(hit, state, TimeSpan.FromMilliseconds(680), out var confirmed));
        return confirmed;
    }
}
