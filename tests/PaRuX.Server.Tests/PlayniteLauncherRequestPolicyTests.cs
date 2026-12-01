using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherRequestPolicyTests
{
    [Fact]
    public void A_free_launcher_gate_starts_one_request()
    {
        Assert.Equal(PlayniteLauncherRequestDisposition.Start,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: false, opening: false, closing: false));
    }

    [Fact]
    public void A_request_during_async_opening_is_ignored_by_the_gate()
    {
        Assert.Equal(PlayniteLauncherRequestDisposition.Ignore,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: false, opening: true, closing: false));
    }

    [Fact]
    public void An_open_surface_forwards_requests_unless_it_is_closing()
    {
        Assert.Equal(PlayniteLauncherRequestDisposition.ForwardToOpenSurface,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: true, opening: true, closing: false));
        Assert.Equal(PlayniteLauncherRequestDisposition.QueueLatest,
            PlayniteLauncherRequestPolicy.Decide(surfaceOpen: true, opening: true, closing: true));
    }
}
