using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PadDesktopMouseWiringTests
{
    [Fact]
    public void Desktop_mouse_is_off_by_default_and_old_settings_files_keep_it_off()
    {
        Assert.False(new PadActionSettings().DesktopMouse.Enabled);
        PadActionSettings old = JsonSerializer.Deserialize<PadActionSettings>("""{"version":1,"enabled":true}""")!;
        Assert.False(old.DesktopMouse.Enabled);
        Assert.Equal(new PadDesktopMouseSettings().Normalized(), old.DesktopMouse);
    }

    [Fact]
    public void Desktop_mouse_settings_round_trip_and_out_of_range_values_are_clamped()
    {
        var s = new PadActionSettings
        {
            DesktopMouse = new PadDesktopMouseSettings(Enabled: true, Deadzone: 0.25, MaxSpeedPxPerSec: 900, Exponent: 1.5,
                ScrollLinesPerSec: 20, LeftClickButton: Xbox360Report.X, RightClickButton: Xbox360Report.Y, MiddleClickButton: Xbox360Report.RightThumb)
        };
        PadActionSettings back = JsonSerializer.Deserialize<PadActionSettings>(JsonSerializer.Serialize(s))!;
        Assert.Equal(s.DesktopMouse, back.DesktopMouse);

        PadActionSettings wild = JsonSerializer.Deserialize<PadActionSettings>(
            """{"desktopMouse":{"enabled":true,"deadzone":5,"maxSpeedPxPerSec":-3,"exponent":"x","scrollLinesPerSec":1000}}""")!;
        Assert.True(wild.DesktopMouse.Enabled);
        Assert.Equal(0.6, wild.DesktopMouse.Deadzone);
        Assert.Equal(100, wild.DesktopMouse.MaxSpeedPxPerSec);
        Assert.Equal(2.0, wild.DesktopMouse.Exponent);
        Assert.Equal(60, wild.DesktopMouse.ScrollLinesPerSec);
    }

    [Fact]
    public void Mouse_buttons_and_sticks_are_reserved_so_a_desktop_binding_cannot_fire_and_click_at_once()
    {
        var mouse = new PadDesktopMouseSettings(Enabled: true);
        var bindings = new List<PadButtonBinding>
        {
            PadButtonBinding.Make(PadControlId.Any, PadControlId.Xbox("A"), PadActionId.OpenMenu),
            PadButtonBinding.Make(PadControlId.Any, PadControlId.Xbox("LSUp"), PadActionId.Screenshot),
            PadButtonBinding.Make(PadControlId.Any, PadControlId.Xbox("Guide"), PadActionId.MiniAgent),
            PadButtonBinding.Make("18D1:9400", PadControlId.Raw(0), PadActionId.Screenshot),
        };

        IReadOnlyList<PadButtonBinding> kept = PadDesktopMouseReservations.WithoutMouseControls(bindings, mouse);

        Assert.Equal(new[] { PadControlId.Xbox("Guide"), PadControlId.Raw(0) }, kept.Select(b => b.Control).ToArray());
        Assert.Contains(PadControlId.Xbox("B"), PadDesktopMouseReservations.ReservedControls(mouse));
        Assert.DoesNotContain(PadControlId.Xbox("X"), PadDesktopMouseReservations.ReservedControls(mouse));
    }

    [Fact]
    public void Mode_monitoring_stays_on_when_only_the_desktop_mouse_is_enabled()
    {
        var s = new PadActionSettings { Bindings = new List<PadButtonBinding>(), DesktopMouse = new PadDesktopMouseSettings(Enabled: true) };
        Assert.True(PadControllerProfileResolver.NeedsModeMonitoring(s));
        s.DesktopMouse = new PadDesktopMouseSettings(Enabled: false);
        Assert.False(PadControllerProfileResolver.NeedsModeMonitoring(s));
    }
}
