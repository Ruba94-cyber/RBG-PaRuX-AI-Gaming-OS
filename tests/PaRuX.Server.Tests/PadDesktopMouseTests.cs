using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PadDesktopMouseTests
{
    private static Xbox360Report R(ushort buttons = 0, short lx = 0, short ly = 0, short rx = 0, short ry = 0) =>
        new(buttons, 0, 0, lx, ly, rx, ry);

    private static PadDesktopMouseEngine Engine(double deadzone = 0.18, double exponent = 2.0, double maxSpeed = 1400,
        double scrollLinesPerSec = 12) =>
        new(new PadDesktopMouseSettings(Enabled: true, Deadzone: deadzone, Exponent: exponent,
            MaxSpeedPxPerSec: maxSpeed, ScrollLinesPerSec: scrollLinesPerSec));

    private static IEnumerable<PadMouseOutput.Move> Moves(IEnumerable<PadMouseOutput> outputs) =>
        outputs.OfType<PadMouseOutput.Move>();

    [Fact]
    public void DeadzoneGivesNoOutput()
    {
        var engine = Engine();
        Assert.Empty(engine.Step(R(lx: 3000, ly: 3000), 16));
        Assert.Empty(engine.Step(R(rx: 3000, ry: -3000), 16));
    }

    [Fact]
    public void FullDeflectionForOneHundredMsMovesAboutMaxSpeedTimesTenthOfASecond()
    {
        var engine = Engine();
        var move = Assert.Single(Moves(engine.Step(R(lx: 32767), 100)));
        Assert.InRange(move.Dx, 139, 141);
        Assert.Equal(0, move.Dy);
    }

    [Fact]
    public void SlowDeflectionAccumulatesSubPixelMovement()
    {
        // About 0.74 px per 10 ms step, so no single step moves a whole pixel. Over one second it must still move.
        var engine = Engine(deadzone: 0.05, exponent: 1.0);
        int total = 0;
        for (int i = 0; i < 100; i++)
            total += Moves(engine.Step(R(lx: 3277), 10)).Sum(m => m.Dx);
        Assert.InRange(total, 72, 75);
    }

    [Fact]
    public void StickUpMovesCursorUp()
    {
        var engine = Engine();
        var up = Moves(engine.Step(R(ly: 32767), 100)).Single();
        Assert.True(up.Dy < 0);
        Assert.Equal(0, up.Dx);

        var down = Moves(Engine().Step(R(ly: -32767), 100)).Single();
        Assert.True(down.Dy > 0);
    }

    [Fact]
    public void RightStickUpScrollsUpInWheelDeltaMultiples()
    {
        // 12 lines per second over 2 s is 24 lines, and whole lines are emitted in WHEEL_DELTA multiples.
        var engine = Engine();
        var wheels = new List<PadMouseOutput.Wheel>();
        for (int i = 0; i < 20; i++)
            wheels.AddRange(engine.Step(R(ry: 32767), 100).OfType<PadMouseOutput.Wheel>());

        Assert.NotEmpty(wheels);
        Assert.All(wheels, w => Assert.False(w.Horizontal));
        Assert.All(wheels, w => Assert.True(w.Delta > 0)); // stick up = scroll up
        Assert.All(wheels, w => Assert.Equal(0, w.Delta % 120));
        Assert.InRange(wheels.Sum(w => w.Delta) / 120, 22, 24);
    }

    [Fact]
    public void RightStickLeftScrollsHorizontallyLeft()
    {
        var engine = Engine();
        var wheels = new List<PadMouseOutput.Wheel>();
        for (int i = 0; i < 20; i++)
            wheels.AddRange(engine.Step(R(rx: -32767), 100).OfType<PadMouseOutput.Wheel>());

        Assert.NotEmpty(wheels);
        Assert.All(wheels, w => Assert.True(w.Horizontal));
        Assert.All(wheels, w => Assert.True(w.Delta < 0)); // stick left = scroll left
        Assert.All(wheels, w => Assert.Equal(0, w.Delta % 120));
    }

    [Fact]
    public void ClickEdgesEmitDownThenUp()
    {
        var engine = Engine();
        Assert.Empty(engine.Step(R(), 16));
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Left, true), Assert.Single(engine.Step(R(Xbox360Report.A), 16)));
        Assert.Empty(engine.Step(R(Xbox360Report.A), 16));
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Left, false), Assert.Single(engine.Step(R(), 16)));
    }

    [Fact]
    public void RightAndMiddleBindingsUseTheirOwnButtons()
    {
        var engine = new PadDesktopMouseEngine(new PadDesktopMouseSettings(Enabled: true, MiddleClickButton: Xbox360Report.X));
        Assert.Empty(engine.Step(R(), 16)); // arm with nothing held
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Right, true), Assert.Single(engine.Step(R(Xbox360Report.B), 16)));
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Right, false), Assert.Single(engine.Step(R(), 16)));
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Middle, true), Assert.Single(engine.Step(R(Xbox360Report.X), 16)));
    }

    [Fact]
    public void ButtonHeldAtConstructionIsIgnoredUntilReleased()
    {
        var engine = Engine();
        Assert.Empty(engine.Step(R(Xbox360Report.A), 16));  // held across the mode switch: no click
        Assert.Empty(engine.Step(R(Xbox360Report.A), 16));
        Assert.Empty(engine.Step(R(), 16));                 // released: still no click, guard clears
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Left, true), Assert.Single(engine.Step(R(Xbox360Report.A), 16)));
    }

    [Fact]
    public void ResetReleasesHeldButtonAndRearmsTheGuard()
    {
        var engine = Engine();
        Assert.Empty(engine.Step(R(), 16)); // arm with nothing held
        Assert.Single(engine.Step(R(Xbox360Report.A), 16));
        var release = Assert.Single(engine.Reset());
        Assert.Equal(new PadMouseOutput.Button(PadMouseButton.Left, false), release);
        Assert.Empty(engine.Reset());                       // nothing left held

        // Still held after Reset: the guard applies again, so no click until released.
        Assert.Empty(engine.Step(R(Xbox360Report.A), 16));
        Assert.Empty(engine.Step(R(), 16));
        Assert.Single(engine.Step(R(Xbox360Report.A), 16));
    }

    [Fact]
    public void DisabledEngineEmitsNothing()
    {
        var disabled = new PadDesktopMouseEngine(new PadDesktopMouseSettings(Enabled: false));
        Assert.Empty(disabled.Step(R(Xbox360Report.A, lx: 32767, ry: 32767), 100));
    }

    [Fact]
    public void ElapsedTimeIsClampedAfterAStall()
    {
        var hundred = Moves(Engine().Step(R(lx: 32767), 100)).Single();
        var stalled = Moves(Engine().Step(R(lx: 32767), 5000)).Single();
        Assert.Equal(hundred.Dx, stalled.Dx);

        var negative = Engine().Step(R(lx: 32767), -50);
        Assert.Empty(negative);
    }

    [Fact]
    public void SettingsNormalizeClampsToSafeRanges()
    {
        var s = new PadDesktopMouseSettings(Deadzone: 0.99, MaxSpeedPxPerSec: 1, Exponent: 9, ScrollLinesPerSec: 500).Normalized();
        Assert.Equal(0.6, s.Deadzone);
        Assert.Equal(100, s.MaxSpeedPxPerSec);
        Assert.Equal(3.5, s.Exponent);
        Assert.Equal(60, s.ScrollLinesPerSec);
        Assert.Equal(0.18, new PadDesktopMouseSettings(Deadzone: double.NaN).Normalized().Deadzone);
    }
}
