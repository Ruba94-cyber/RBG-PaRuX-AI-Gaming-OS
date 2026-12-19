using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteControllerProfileAdmissionTests
{
    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public void Controller_candidate_needs_the_exact_owned_root_and_unambiguous_native_window(
        bool sameGeneration, bool storeMediated, bool twoWindows, bool expected)
    {
        string folder = Path.Combine(Path.GetTempPath(), "fixture-playnite");
        string original = Path.Combine(folder, "Playnite.FullscreenApp.exe");
        var world = new FakeProcessWorld().Add(11, 1, "Playnite.FullscreenApp.exe", 0, path: original);
        if (storeMediated) world.Add(75, 1, "steam.exe", 1);
        world.Add(22, storeMediated ? 75 : 11, "fixture-game.exe", 9);
        if (twoWindows) world.Add(23, 11, "fixture-other-game.exe", 9);
        var tracker = new PlayniteGameSessionTracker(9999, TimeSpan.Zero);
        var stamp = FakeProcessWorld.T0.AddSeconds(sameGeneration ? 0 : -1);
        var result = tracker.Sample(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(10), TimeSpan.FromSeconds(10), world.Identify, folder, (11, stamp));
        Assert.True(result.GameActive); // Existing Gaming hard-off remains independent of controller authority.
        Assert.Equal(expected, result.ControllerCandidate is { Pid: 22 });
        if (!expected) Assert.Null(result.ControllerCandidate);
    }

    [Fact]
    public void Lookup_rejects_name_only_emulators_launch_arguments_and_ambiguous_executables()
    {
        string path = Path.Combine(Path.GetTempPath(), "native.exe");
        var saved = new ManualGameDto(Guid.NewGuid().ToString("N"), "Same name", path);
        Assert.Equal(saved, PlaynitePadSessionTarget.Resolve(path, [saved]));
        Assert.Null(PlaynitePadSessionTarget.Resolve(path, [saved with { ExecutablePath = path + ".tmp" }]));
        Assert.Null(PlaynitePadSessionTarget.Resolve(path, [saved with { EmulatorId = "fixture" }]));
        Assert.Null(PlaynitePadSessionTarget.Resolve(path, [saved with { Arguments = "other-mode" }]));
        Assert.Null(PlaynitePadSessionTarget.Resolve(path, [saved, saved with { Kind = ManualEntryKinds.Application }]));
    }

    [Fact]
    public void Alternate_saved_spelling_can_veto_but_cannot_grant_a_game_profile()
    {
        string root = Path.GetTempPath();
        string path = Path.Combine(root, "native.exe");
        var saved = new ManualGameDto(Guid.NewGuid().ToString("N"), "Native game", path);
        var alternate = saved with { Id = Guid.NewGuid().ToString("N"), Kind = ManualEntryKinds.Application,
            ExecutablePath = Path.Combine(root, "folder", "..", "native.exe") };
        Assert.Null(PlaynitePadSessionTarget.Resolve(path, [saved, alternate]));
        Assert.Null(PlaynitePadSessionTarget.Resolve(path, [alternate with { Kind = ManualEntryKinds.Game }]));
        Assert.Equal(saved, PlaynitePadSessionTarget.Resolve(path, [saved, alternate with { ExecutablePath = path + "\0" }]));
    }

    [Fact]
    public async Task Observer_does_not_read_when_disarmed_and_accepts_a_receipt_at_most_once()
    {
        using var stop = new CancellationTokenSource();
        var receipt = new ManualGamePadSessionReceipt(new(Guid.NewGuid(), 1, Guid.NewGuid().ToString("N")), "test");
        int tick = 0, read = 0, accepted = 0;
        await PlayniteArmedPadObserver.RunAsync(() => tick > 1, _ =>
        {
            read++;
            return Task.FromResult<ManualGamePadSessionReceipt?>(receipt);
        }, (_, _) => { accepted++; return Task.FromResult(true); }, stop.Token, _ =>
        {
            if (++tick == 6) stop.Cancel();
            return Task.CompletedTask;
        });
        Assert.Equal(4, read);
        Assert.Equal(1, accepted);
    }

    [Fact]
    public async Task Cancellation_before_admission_drops_even_a_successful_late_observation()
    {
        using var stop = new CancellationTokenSource();
        int accepted = 0;
        await PlayniteArmedPadObserver.RunAsync(() => true, _ =>
        {
            stop.Cancel();
            var receipt = new ManualGamePadSessionReceipt(new(Guid.NewGuid(), 1, Guid.NewGuid().ToString("N")), "test");
            return Task.FromResult<ManualGamePadSessionReceipt?>(receipt);
        }, (_, _) => { accepted++; return Task.FromResult(true); }, stop.Token, _ => Task.CompletedTask);
        Assert.Equal(0, accepted);
    }
}
