using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

internal sealed class FakeYieldTarget : IPlayniteYieldTarget
{
    public string CurrentState { get; set; } = "AiReady";
    public long? ActiveSessionVersion { get; set; }
    public int EnterCalls, ExitCalls;
    public int EnterFailures, ExitFailures;
    public long NextVersion = 7;
    public bool EnterThrows;
    public Action? OnEntered;
    public Func<Task>? OnEnterFailure, OnExitFailure;
    public Action? BeforeFreshRestoreProbe;
    public long? DeferredVersion;
    public int OpenedAi;
    public List<(int Pid, long Version)> Registered = new();
    public List<long> Cleared = new();

    public async Task<long?> EnterAsync(CancellationToken ct)
    {
        EnterCalls++;
        if (EnterThrows) throw new InvalidOperationException("boom");
        if (EnterFailures > 0)
        {
            EnterFailures--;
            if (OnEnterFailure is { } fail) await fail();
            return null;
        }
        CurrentState = "GamingLocal";
        ActiveSessionVersion = NextVersion;
        OnEntered?.Invoke();
        return NextVersion;
    }

    public bool HasDeferredRestore(long version) => DeferredVersion == version;

    public async Task<PlayniteRestoreOutcome> ExitAsync(long version, Func<bool> confirmIdle, CancellationToken ct)
    {
        ExitCalls++;
        if (ExitFailures > 0)
        {
            ExitFailures--;
            if (OnExitFailure is { } fail) await fail();
            return PlayniteRestoreOutcome.Failed;
        }
        if (BeforeFreshRestoreProbe is { } before)
        {
            before();
            if (!confirmIdle())
            {
                DeferredVersion = version;
                ActiveSessionVersion = null;
                return PlayniteRestoreOutcome.Deferred;
            }
        }
        OpenedAi++;
        DeferredVersion = null;
        CurrentState = "AiReady";
        ActiveSessionVersion = null;
        return PlayniteRestoreOutcome.Restored;
    }

    public void RegisterOwnedGame(int pid, DateTime startUtc, string imagePath, long version) => Registered.Add((pid, version));
    public void ClearOwnedGame(long version) => Cleared.Add(version);
}

internal sealed class FakeHost : IPlayniteProcessHost
{
    public sealed class Proc : IOwnedPlayniteProcess
    {
        public int Id { get; init; }
        public DateTime StartUtc { get; init; } = DateTime.UtcNow;
        public bool HasExited { get; set; }
        public bool ExitsOnClose = true;
        public int CloseCalls;
        public bool CloseMainWindow() { CloseCalls++; if (ExitsOnClose) { HasExited = true; Exited?.Invoke(); } return true; }
        public Action? OnWait;
        public bool WaitForExit(int ms) { OnWait?.Invoke(); return HasExited; }
        public event Action? Exited;
        public void Dispose() { }
        public void ExitNow() { HasExited = true; Exited?.Invoke(); }
    }

    public List<(string Exe, string Dir, bool Minimized)> Starts = new();
    public List<int> Focused = new();
    public Proc? Last;
    public bool ReturnNull;
    public DateTime? FixtureStartUtc;
    public IOwnedPlayniteProcess? Start(string exePath, string workingDirectory, bool minimized)
    {
        Starts.Add((exePath, workingDirectory, minimized));
        if (ReturnNull) return null;
        return Last = new Proc { Id = 4000 + Starts.Count, StartUtc = FixtureStartUtc ?? DateTime.UtcNow };
    }
    public bool Focus(int pid) { Focused.Add(pid); return true; }
}

internal sealed class FakeEnv : IPlayniteEnvironment
{
    public string LocalAppData { get; set; } = @"C:\Users\x\AppData\Local";
    public string AppData { get; set; } = @"C:\Users\x\AppData\Roaming";
    public string ProgramFiles { get; set; } = @"C:\Program Files";
    public List<PlayniteUninstallEntry> Uninstall = new();
    public HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Versions = new(StringComparer.OrdinalIgnoreCase);
    public List<PlayniteRunningProcess> Running = new();
    public Action? OnProcessSnapshot { get; set; }
    public IEnumerable<PlayniteUninstallEntry> UninstallEntries() => Uninstall;
    public bool FileExists(string path) => Files.Contains(path);
    public string? FileVersion(string path) => Versions.TryGetValue(path, out string? v) ? v : null;
    public IReadOnlyList<PlayniteRunningProcess> RunningPlaynite()
    {
        OnProcessSnapshot?.Invoke();
        return Running.ToList();
    }
}

public sealed class PlayniteSessionServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-pl-" + Guid.NewGuid().ToString("N"));
    private readonly FakeProcessWorld _world = new FakeProcessWorld().Add(100, 1, "Playnite.FullscreenApp.exe", -60);
    private readonly FakeYieldTarget _target = new();
    private DateTime _now = FakeProcessWorld.T0;
    private readonly PlayniteSettingsStore _settings;
    private readonly PlayniteSessionService _service;
    private readonly FakeHost _host = new();

    public PlayniteSessionServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _settings = new PlayniteSettingsStore(Path.Combine(_dir, "s.json"));
        var env = new FakeEnv();
        _service = new PlayniteSessionService(_settings, new PlayniteLocator(env),
            new PlayniteLauncher(_host, env, _ => true), _world, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)), () => _now, elapsedClock: () => _now - FakeProcessWorld.T0);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private async Task Run(double fromSeconds, double toSeconds)
    {
        for (double s = fromSeconds; s <= toSeconds; s++)
        {
            _now = FakeProcessWorld.T0.AddSeconds(s);
            await _service.TickAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("reused")]
    [InlineData("outside")]
    public async Task Controller_receipt_uses_owned_live_game_and_ends_only_on_complete_exit_evidence(string rootDrift)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        File.WriteAllText(game, "fixture only; FakeProcessWorld observes a synthetic process");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var component = new PlayniteLocator(env).Detect(_dir);
        Assert.True(launcher.Launch(component, _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "NativeGame.exe", 10, path: game);
        var pad = new PadFixture();
        var service = new PlayniteSessionService(_settings, new PlayniteLocator(env), launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad, elapsedClock: () => _now - FakeProcessWorld.T0);

        _now = FakeProcessWorld.T0.AddSeconds(10);
        await service.TickAsync(default);
        Assert.Null(service.GetControllerSession());
        _now = FakeProcessWorld.T0.AddSeconds(14);
        await service.TickAsync(default);
        var receipt = Assert.IsType<ManualGamePadSessionReceipt>(service.GetControllerSession());
        Assert.Equal(game, Assert.Single(pad.Registered));
        Assert.Equal(receipt, service.GetControllerSession());

        // The owner handle can still look live when the process snapshot
        // cannot attest its generation and installation. Do not lose Gaming
        // or the ledger, and resume the exact receipt when evidence returns.
        if (rootDrift != "intact")
        {
            switch (rootDrift)
            {
                case "missing": source.Remove(root.Id); break;
                case "unreadable": source.UnreadablePid = root.Id; break;
                case "reused": source.Add(root.Id, 1, "Playnite.FullscreenApp.exe", 13, path: playnite); break;
                case "outside":
                    source.Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0,
                        path: Path.Combine(Path.GetTempPath(), "fixture-other-playnite", "Playnite.FullscreenApp.exe"));
                    break;
            }
            await service.TickAsync(default);
            Assert.Null(service.GetControllerSession());
            Assert.True(service.GameRunning);
            Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);
            Assert.Single(pad.Registered);
            source.UnreadablePid = null;
            source.Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite);
            await service.TickAsync(default);
            Assert.Equal(receipt, service.GetControllerSession());
        }

        // A later process queried for the same static row is not a
        // confirmed departure of the exact registered generation.
        source.AfterCapture = () =>
        {
            source.AfterCapture = null;
            source.Add(44, 1, "NativeGame.exe", 14.1, path: game);
        };
        await service.TickAsync(default);
        Assert.Null(service.GetControllerSession());
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);
        Assert.Single(pad.Registered);
        source.Add(44, root.Id, "NativeGame.exe", 10, path: game);
        await service.TickAsync(default);
        Assert.Equal(receipt, service.GetControllerSession());

        // A contradictory path with the same numeric PID and start stamp
        // is not a trusted mapping readback or proof of the old game exiting.
        source.Add(44, root.Id, "NativeGame.exe", 10, path: Path.Combine(_dir, "OtherGame.exe"));
        await service.TickAsync(default);
        Assert.Null(service.GetControllerSession());
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);
        Assert.Single(pad.Registered);
        source.Add(44, root.Id, "NativeGame.exe", 10, path: game);
        await service.TickAsync(default);
        Assert.Equal(receipt, service.GetControllerSession());

        source.SnapshotUnavailable = true;
        await service.TickAsync(default);
        Assert.Null(service.GetControllerSession());
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);
        source.SnapshotUnavailable = false;
        source.UnreadablePid = 44;
        await service.TickAsync(default);
        Assert.Null(service.GetControllerSession());
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);

        source.UnreadablePid = null;
        source.Remove(44);
        _now = FakeProcessWorld.T0.AddSeconds(15);
        await service.TickAsync(default);
        Assert.Null(service.GetControllerSession());
        Assert.Equal(ManualGamePadSessionStates.Ended, pad.Ledger.Get(receipt.Identity)?.State);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("reused")]
    [InlineData("path")]
    [InlineData("window")]
    [InlineData("unreadable")]
    public async Task Receipt_checks_exact_game_identity_between_watcher_ticks_without_retiring_the_ledger(string change)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var locator = new PlayniteLocator(env);
        Assert.True(launcher.Launch(locator.Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "NativeGame.exe", 10, path: game);
        var pad = new PadFixture();
        var service = new PlayniteSessionService(_settings, locator, launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad,
            elapsedClock: () => _now - FakeProcessWorld.T0);
        _now = FakeProcessWorld.T0.AddSeconds(10);
        await service.TickAsync(default);
        _now = FakeProcessWorld.T0.AddSeconds(14);
        await service.TickAsync(default);

        var receipt = Assert.IsType<ManualGamePadSessionReceipt>(service.GetControllerSession());
        switch (change)
        {
            case "exit": source.Remove(44); break;
            case "reused": source.Add(44, root.Id, "NativeGame.exe", 14, path: game); break;
            case "path": source.Add(44, root.Id, "NativeGame.exe", 10, path: game + ".other"); break;
            case "window": source.Add(44, root.Id, "NativeGame.exe", 10, window: false, path: game); break;
            case "unreadable": source.UnreadablePid = 44; break;
        }

        // The pad observer must not start a mapping using a stale receipt.
        int reads = source.IdentifyCalls;
        Assert.Null(service.GetControllerSession());
        Assert.Equal(reads + 1, source.IdentifyCalls);
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);
        Assert.Single(pad.Registered);
        Assert.True(service.GameRunning);

        if (change == "unreadable")
        {
            source.UnreadablePid = null;
            Assert.Equal(receipt, service.GetControllerSession());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task New_exact_game_generation_gets_its_mapping_only_while_playnite_owns_the_same_gaming(
        bool reusePidAndExecutable, bool ownerTookOver)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string firstPath = Path.Combine(_dir, "FirstGame.exe");
        string nextPath = reusePidAndExecutable ? firstPath : Path.Combine(_dir, "SecondGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        File.WriteAllText(firstPath, "fixture only");
        if (!reusePidAndExecutable) File.WriteAllText(nextPath, "fixture only");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        Assert.True(launcher.Launch(new PlayniteLocator(env).Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "FirstGame.exe", 10, path: firstPath);
        var pad = new PadFixture();
        var service = new PlayniteSessionService(_settings, new PlayniteLocator(env), launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad,
            elapsedClock: () => _now - FakeProcessWorld.T0);

        async Task Tick(int seconds)
        {
            _now = FakeProcessWorld.T0.AddSeconds(seconds);
            await service.TickAsync(default);
        }

        await Tick(10);
        await Tick(14);
        var first = Assert.IsType<ManualGamePadSessionReceipt>(service.GetControllerSession());
        long gamingVersion = Assert.IsType<long>(_target.ActiveSessionVersion);
        var desktop = new ManualGamePadSessionFence(first.Identity.CoreEpoch);
        Assert.True(desktop.TryStart(first.Identity));

        if (!reusePidAndExecutable)
        {
            source.Add(45, root.Id, "SecondGame.exe", 15, path: nextPath);
            await Tick(15);
            Assert.Null(service.GetControllerSession());
            Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(first.Identity)?.State);
            Assert.Single(pad.Registered);
            source.UnreadablePid = 44;
            await Tick(16);
            Assert.Null(service.GetControllerSession());
            Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(first.Identity)?.State);
            Assert.Single(pad.Registered);
            source.UnreadablePid = null;
        }

        source.Remove(44);
        if (reusePidAndExecutable) source.Add(44, root.Id, "FirstGame.exe", 16, path: nextPath);
        source.SnapshotUnavailable = true;
        await Tick(17);
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(first.Identity)?.State);
        Assert.Null(service.GetControllerSession());

        source.SnapshotUnavailable = false;
        if (ownerTookOver)
        {
            _target.ActiveSessionVersion = gamingVersion + 1;
            var manual = Assert.IsType<ManualGamePadSessionReceipt>(
                pad.Ledger.TryRegister(gamingVersion + 1, Guid.NewGuid().ToString("N"), "manual takeover"));
            Assert.True(desktop.TryStart(manual.Identity));
            await Tick(18);
            Assert.Null(service.GetControllerSession());
            Assert.Single(pad.Registered);
            Assert.Equal(ManualGamePadSessionStates.Ended, pad.Ledger.Get(first.Identity)?.State);
            Assert.False(desktop.TryStop(first.Identity));
            Assert.Equal(manual.Identity, desktop.Active);
            Assert.Equal(gamingVersion + 1, _target.ActiveSessionVersion);
            Assert.Equal(0, _target.ExitCalls);
            return;
        }
        await Tick(18);
        var next = Assert.IsType<ManualGamePadSessionReceipt>(service.GetControllerSession());
        Assert.Equal(new[] { firstPath, nextPath }, pad.Registered);
        Assert.Equal(gamingVersion, _target.ActiveSessionVersion);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Equal(0, _target.ExitCalls);
        Assert.Equal(reusePidAndExecutable, next.Identity.GameId == first.Identity.GameId);
        Assert.True(next.Identity.Version > first.Identity.Version);
        Assert.Equal(ManualGamePadSessionStates.Ended, pad.Ledger.Get(first.Identity)?.State);
        Assert.True(desktop.TryStart(next.Identity));
        Assert.False(desktop.TryStop(first.Identity));
        Assert.Equal(next.Identity, desktop.Active);

        source.Remove(reusePidAndExecutable ? 44 : 45);
        await Tick(19);
        Assert.Equal(ManualGamePadSessionStates.Ended, pad.Ledger.Get(next.Identity)?.State);
        Assert.True(desktop.TryStop(next.Identity));
        Assert.Null(desktop.Active);
        await Tick(28);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Contains(gamingVersion, _target.Cleared);
        Assert.Null(_target.ActiveSessionVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreadable_owned_competitor_does_not_make_the_other_window_unique(bool competitorFirst)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        string other = Path.Combine(_dir, "OtherGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var locator = new PlayniteLocator(env);
        Assert.True(launcher.Launch(locator.Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "NativeGame.exe", competitorFirst ? 11 : 10, path: game)
            .Add(45, root.Id, "OtherGame.exe", competitorFirst ? 10 : 11, path: other);
        var pad = new PadFixture();
        var service = new PlayniteSessionService(_settings, locator, launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad, elapsedClock: () => _now - FakeProcessWorld.T0);

        _now = FakeProcessWorld.T0.AddSeconds(11);
        await service.TickAsync(default);
        _now = FakeProcessWorld.T0.AddSeconds(15);
        await service.TickAsync(default);
        Assert.True(service.GameRunning);
        Assert.Empty(pad.Registered);

        source.UnreadablePid = 45;
        _now = FakeProcessWorld.T0.AddSeconds(16);
        await service.TickAsync(default);
        Assert.True(service.GameRunning);
        Assert.Null(service.GetControllerSession());
        Assert.Empty(pad.Registered);

        source.Remove(45);
        _now = FakeProcessWorld.T0.AddSeconds(17);
        await service.TickAsync(default);
        Assert.Equal(game, Assert.Single(pad.Registered));
        Assert.NotNull(service.GetControllerSession());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task First_unreadable_owned_child_only_blocks_controller_selection(
        bool competitorFirst, bool useOwnedWrapper)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        string other = Path.Combine(_dir, "OtherGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var locator = new PlayniteLocator(env);
        Assert.True(launcher.Launch(locator.Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite);
        int competingParent = useOwnedWrapper ? 43 : root.Id;
        if (competitorFirst) source.Add(45, competingParent, "OtherGame.exe", 11, path: other);
        source.Add(44, root.Id, "NativeGame.exe", 10, path: game);
        if (!competitorFirst) source.Add(45, competingParent, "OtherGame.exe", 11, path: other);
        // In the wrapper case the competing row precedes its parent in the process table.
        if (useOwnedWrapper) source.Add(43, root.Id, "LauncherWrapper.exe", 6, window: false);
        source.UnreadablePid = 45;
        var pad = new PadFixture();
        var service = new PlayniteSessionService(_settings, locator, launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad,
            elapsedClock: () => _now - FakeProcessWorld.T0);

        await Tick(11);
        await Tick(15);
        Assert.True(service.GameRunning);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Null(service.GetControllerSession());
        Assert.Empty(pad.Registered);
        Assert.Equal(useOwnedWrapper ? 2 : 1, service.GetSession().TrackedProcessCount);

        source.UnreadablePid = null;
        await Tick(16); // two proven windows, still not unique
        Assert.True(service.GameRunning);
        Assert.Null(service.GetControllerSession());
        Assert.Empty(pad.Registered);
        Assert.Equal(useOwnedWrapper ? 3 : 2, service.GetSession().TrackedProcessCount);

        source.Remove(45);
        await Tick(17);
        Assert.Equal(game, Assert.Single(pad.Registered));
        var receipt = Assert.IsType<ManualGamePadSessionReceipt>(service.GetControllerSession());

        source.Add(46, competingParent, "FreshCandidate.exe", 18);
        source.UnreadablePid = 46;
        await Tick(18);
        Assert.True(service.GameRunning);
        Assert.Null(service.GetControllerSession());
        Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(receipt.Identity)?.State);
        Assert.Single(pad.Registered);

        source.Remove(46);
        await Tick(19);
        Assert.Equal(receipt, service.GetControllerSession());
        Assert.Single(pad.Registered);
        Assert.Equal(1, _target.EnterCalls);

        // A name/PID without exact owning ancestry, helper, and store cannot create ambiguity.
        foreach (var (pid, parent, image) in new[]
        {
            (47, 1, "OutsideWindow.exe"), (48, root.Id, "steamwebhelper.exe"), (49, root.Id, "GalaxyClient.exe")
        })
        {
            source.Add(pid, parent, image, 20);
            source.UnreadablePid = pid;
            await Tick(pid);
            Assert.Equal(receipt, service.GetControllerSession());
            source.Remove(pid);
        }

        async Task Tick(int seconds)
        {
            _now = FakeProcessWorld.T0.AddSeconds(seconds);
            await service.TickAsync(default);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tracking_cap_does_not_confer_controller_uniqueness_when_later_rows_are_not_inspected(
        bool competitorUnreadable)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var locator = new PlayniteLocator(env);
        Assert.True(launcher.Launch(locator.Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "NativeGame.exe", 10, path: game);
        for (int i = 0; i < PlayniteGameSessionTracker.MaxTracked - 1; i++)
            source.Add(100 + i, root.Id, "Worker.exe", 10, window: false);
        source.Add(45, root.Id, "CompetingWindow.exe", 10);
        if (competitorUnreadable) source.UnreadablePid = 45;
        var pad = new PadFixture();
        var service = new PlayniteSessionService(_settings, locator, launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad,
            elapsedClock: () => _now - FakeProcessWorld.T0);

        await Tick(10); // scan reaches the cap before the final competing row
        await Tick(14); // scan starts capped with the competitor still present
        Assert.True(service.GameRunning);
        Assert.Equal(PlayniteGameSessionTracker.MaxTracked, service.GetSession().TrackedProcessCount);
        Assert.Null(service.GetControllerSession());
        Assert.Empty(pad.Registered);

        source.Remove(45, 100);
        await Tick(15);
        Assert.True(service.GameRunning);
        Assert.Equal(PlayniteGameSessionTracker.MaxTracked - 1, service.GetSession().TrackedProcessCount);
        Assert.Equal(game, Assert.Single(pad.Registered));
        Assert.NotNull(service.GetControllerSession());
        Assert.Equal(1, _target.EnterCalls);

        async Task Tick(int seconds)
        {
            _now = FakeProcessWorld.T0.AddSeconds(seconds);
            await service.TickAsync(default);
        }
    }

    [Theory]
    [InlineData("owned-root")]
    [InlineData("owned-root-unreadable")]
    [InlineData("owned-root-path")]
    [InlineData("owned-root-generation")]
    [InlineData("game-generation")]
    [InlineData("game-path")]
    [InlineData("unreadable")]
    [InlineData("policy")]
    [InlineData("unchanged")]
    public async Task Controller_registration_carries_only_a_still_owned_exact_candidate(string drift)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var locator = new PlayniteLocator(env);
        Assert.True(launcher.Launch(locator.Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "NativeGame.exe", 10, path: game);
        var pad = new PadFixture
        {
            AfterRegistration = () =>
            {
                switch (drift)
                {
                    case "owned-root": root.ExitNow(); break;
                    case "owned-root-unreadable": source.UnreadablePid = root.Id; break;
                    case "owned-root-path":
                        source.Remove(root.Id).Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0,
                            path: Path.Combine(_dir, "other", "Playnite.FullscreenApp.exe"));
                        break;
                    case "owned-root-generation":
                        source.Remove(root.Id).Add(root.Id, 1, "Playnite.FullscreenApp.exe", 1, path: playnite);
                        break;
                    case "game-generation": source.Remove(44).Add(44, root.Id, "NativeGame.exe", 13, path: game); break;
                    case "game-path": source.Remove(44).Add(44, root.Id, "OtherGame.exe", 10, path: game + ".different"); break;
                    case "unreadable": source.UnreadablePid = 44; break;
                    case "policy": SetYield(false); break;
                }
            }
        };
        var service = new PlayniteSessionService(_settings, locator, launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad,
            elapsedClock: () => _now - FakeProcessWorld.T0);

        _now = FakeProcessWorld.T0.AddSeconds(10);
        await service.TickAsync(default);
        _now = FakeProcessWorld.T0.AddSeconds(14);
        await service.TickAsync(default);
        Assert.Equal(game, Assert.Single(pad.Registered));
        ManualGamePadSessionReceipt registered = Assert.IsType<ManualGamePadSessionReceipt>(pad.LastReceipt);
        if (drift == "unchanged")
        {
            Assert.Equal(registered, service.GetControllerSession());
            Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(registered.Identity)?.State);
            source.UnreadablePid = root.Id;
            Assert.Null(service.GetControllerSession()); // No subsequent process tick or inferred exit.
            Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(registered.Identity)?.State);
            source.UnreadablePid = -1;
            Assert.Equal(registered, service.GetControllerSession());
            root.ExitNow(); // No subsequent topology/process tick is needed to withhold new admissions.
            Assert.Null(service.GetControllerSession());
            Assert.Equal(ManualGamePadSessionStates.Active, pad.Ledger.Get(registered.Identity)?.State);
        }
        else
        {
            Assert.Null(service.GetControllerSession());
            Assert.Equal(ManualGamePadSessionStates.Unknown, pad.Ledger.Get(registered.Identity)?.State);
        }
    }

    [Theory]
    [InlineData("recovers")]
    [InlineData("persistent")]
    [InlineData("permanent")]
    [InlineData("lost-snapshot")]
    [InlineData("policy")]
    [InlineData("owner-path")]
    [InlineData("downtime")]
    public async Task Saved_controller_lookup_retries_only_exact_bounded_transient_reads(string scenario)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var locator = new PlayniteLocator(env);
        var launcher = new PlayniteLauncher(host, env, _ => true);
        Assert.True(launcher.Launch(locator.Detect(_dir), _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld()
            .Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite)
            .Add(44, root.Id, "NativeGame.exe", 10, path: game);
        var pad = new PadFixture
        {
            TransientReads = scenario == "persistent" ? 10 : scenario == "permanent" ? 0 : 1,
            RefusePermanently = scenario == "permanent",
        };
        var service = new PlayniteSessionService(_settings, locator, launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, padTarget: pad,
            elapsedClock: () => _now - FakeProcessWorld.T0);
        async Task Tick(int seconds)
        {
            _now = FakeProcessWorld.T0.AddSeconds(seconds);
            await service.TickAsync(default);
        }

        await Tick(10);
        await Tick(14);
        Assert.Single(pad.Registered);
        Assert.Null(service.GetControllerSession());
        if (scenario == "lost-snapshot") source.SnapshotUnavailable = true;
        if (scenario == "policy") SetYield(false);
        if (scenario == "owner-path")
            source.Remove(root.Id).Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite + ".other");
        if (scenario != "downtime") await Tick(15);
        Assert.Single(pad.Registered);
        source.SnapshotUnavailable = false;
        if (scenario == "policy") SetYield(true);
        if (scenario == "owner-path")
            source.Remove(root.Id).Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite);
        if (scenario != "downtime")
        {
            await Tick(16);
            int admittedAtFirstRetry = scenario is "persistent" or "recovers" ? 2 : 1;
            Assert.Equal(admittedAtFirstRetry, pad.Registered.Count);
            await Tick(20);
            Assert.Equal(admittedAtFirstRetry, pad.Registered.Count);
            await Tick(21);
            Assert.Equal(scenario == "persistent" ? 3 : admittedAtFirstRetry, pad.Registered.Count);
        }
        await Tick(28);
        await Tick(34);
        Assert.Equal(scenario == "persistent" ? 3 : scenario == "recovers" ? 2 : 1, pad.Registered.Count);
        Assert.Equal(scenario == "recovers", service.GetControllerSession() is not null);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070020), true)]
    [InlineData(unchecked((int)0x80070021), true)]
    [InlineData(unchecked((int)0x80070002), false)]
    [InlineData(unchecked((int)0x80070005), false)]
    [InlineData(unchecked((int)0x80131620), false)]
    public void Controller_lookup_only_classifies_positive_sharing_or_lock_failure(int hresult, bool eligible) =>
        Assert.Equal(eligible, PlaynitePadSessionTarget.IsTransientLibraryRead(new IOException("synthetic", hresult)));

    private sealed class PadFixture : IPlaynitePadSessionTarget
    {
        internal readonly PaRuX.Server.Orchestration.Gaming.ManualGamePadSessionLedger Ledger = new();
        internal readonly List<string> Registered = new();
        private readonly Dictionary<string, string> _gameIds = new(StringComparer.OrdinalIgnoreCase);
        internal int TransientReads { get; set; }
        internal bool RefusePermanently { get; init; }
        internal Action? AfterRegistration { get; init; }
        internal ManualGamePadSessionReceipt? LastReceipt { get; private set; }
        public PlaynitePadRegistration Register(long version, string executablePath)
        {
            Registered.Add(executablePath);
            if (RefusePermanently) return default;
            if (TransientReads > 0)
            {
                TransientReads--;
                return new(null, true);
            }
            if (!_gameIds.TryGetValue(executablePath, out var gameId))
                _gameIds[executablePath] = gameId = Guid.NewGuid().ToString("N");
            LastReceipt = Ledger.TryRegisterPlaynite(version, gameId, "nativegame");
            AfterRegistration?.Invoke();
            return new(LastReceipt, false);
        }
        public void Finish(ManualGamePadSessionIdentity identity, bool confirmed) => Ledger.Finish(identity, confirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Slow_transition_failures_do_not_spend_their_own_retry_backoff(bool entering)
    {
        TimeSpan elapsed = TimeSpan.Zero;
        var env = new FakeEnv();
        var service = new PlayniteSessionService(_settings, new PlayniteLocator(env),
            new PlayniteLauncher(_host, env, _ => true), _world, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.Zero, TimeSpan.Zero),
            () => FakeProcessWorld.T0.AddSeconds(10) + elapsed, elapsedClock: () => elapsed);
        _world.Add(200, 100, "game.exe", 10);

        async Task CrossSlowFailure()
        {
            await Task.Yield();
            elapsed += TimeSpan.FromSeconds(30);
        }

        if (entering)
        {
            _target.EnterFailures = 2;
            _target.OnEnterFailure = CrossSlowFailure;
        }
        else
        {
            await service.TickAsync(default);
            Assert.Equal(1, _target.EnterCalls);
            _world.Remove(200);
            _target.ExitFailures = 2;
            _target.OnExitFailure = CrossSlowFailure;
        }

        int Calls() => entering ? _target.EnterCalls : _target.ExitCalls;
        await service.TickAsync(default);
        Assert.Equal(1, Calls());
        Assert.Equal(TimeSpan.FromSeconds(30), elapsed);
        elapsed += TimeSpan.FromMilliseconds(1999);
        await service.TickAsync(default);
        Assert.Equal(1, Calls());
        elapsed += TimeSpan.FromMilliseconds(1);
        await service.TickAsync(default);
        Assert.Equal(2, Calls());
        Assert.Equal(TimeSpan.FromSeconds(62), elapsed);
        elapsed += TimeSpan.FromMilliseconds(4999);
        await service.TickAsync(default);
        Assert.Equal(2, Calls());
        elapsed += TimeSpan.FromMilliseconds(1);
        await service.TickAsync(default);
        Assert.Equal(3, Calls());
        Assert.Equal(entering ? "yielded" : "idle", service.GetSession().State);
    }

    [Fact]
    public async Task Gaming_entry_and_restore_retries_use_elapsed_time_across_wall_clock_changes()
    {
        var env = new FakeEnv();
        TimeSpan elapsed = TimeSpan.Zero;
        var service = new PlayniteSessionService(_settings, new PlayniteLocator(env),
            new PlayniteLauncher(_host, env, _ => true), _world, _target,
            clock: () => _now, elapsedClock: () => elapsed);
        // Keep both fixture creation timestamps before every simulated
        // display UTC. This test isolates monotonic debounce/retry timing;
        // contradictory process custody is covered independently.
        _world.Add(100, 1, "Playnite.FullscreenApp.exe", -7_200)
            .Add(200, 100, "game.exe", -7_100);
        _target.EnterFailures = 1;
        _target.ExitFailures = 1;

        async Task Tick(double utcSeconds, double elapsedSeconds, int entered, int exited)
        {
            _now = FakeProcessWorld.T0.AddSeconds(utcSeconds);
            elapsed = TimeSpan.FromSeconds(elapsedSeconds);
            await service.TickAsync(default);
            Assert.Equal(entered, _target.EnterCalls);
            Assert.Equal(exited, _target.ExitCalls);
        }

        await Tick(10, 0, 0, 0);
        await Tick(3610, 3, 0, 0);
        await Tick(-3590, 4, 1, 0);
        await Tick(3610, 5, 1, 0);
        await Tick(-3590, 6, 2, 0);
        _world.Remove(200);
        await Tick(17, 7, 2, 0);
        await Tick(3610, 14, 2, 0);
        await Tick(-3590, 15, 2, 1);
        await Tick(3610, 16, 2, 1);
        await Tick(-3590, 17, 2, 2);
        Assert.Equal("AiReady", _target.CurrentState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_process_cannot_borrow_the_static_snapshot_parents_ancestry(bool nextSnapshotIsOwned)
    {
        const int pid = 200;
        _world.Add(pid, 100, "game.exe", 0);
        _world.AfterCapture = () =>
        {
            _world.AfterCapture = null;
            // Keep the numeric PID and name, but replace the actual process
            // after the old parent relationship was captured.
            _world.Add(pid, nextSnapshotIsOwned ? 100 : 1, "game.exe", 10.1);
        };

        await Run(10, 14);
        Assert.Equal(0, _target.EnterCalls);
        await Run(15, 16);
        Assert.Equal(nextSnapshotIsOwned ? 1 : 0, _target.EnterCalls);
        Assert.Equal(nextSnapshotIsOwned, _service.GameRunning);
    }

    [Fact]
    public async Task Utc_moving_backward_during_a_snapshot_withholds_the_exact_observation()
    {
        _world.Add(200, 100, "game.exe", 0);
        await Run(10, 13);
        _world.AfterCapture = () =>
        {
            _world.AfterCapture = null;
            _now = FakeProcessWorld.T0.AddSeconds(12);
        };
        await Run(14, 14);
        Assert.True(_service.GetSession().ProcessSnapshotUnavailable);
        Assert.Equal(0, _target.EnterCalls);

        await Run(15, 19);
        Assert.Equal(1, _target.EnterCalls);
        Assert.False(_service.GetSession().ProcessSnapshotUnavailable);
    }

    [Fact]
    public async Task Game_start_yields_the_gpu_once()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Equal("yielded", _service.GetSession().State);
        Assert.Equal("game", _service.GetSession().GameProcessName);
    }

    [Fact]
    public async Task Yield_retry_waits_for_a_currently_confirmed_game()
    {
        _target.EnterFailures = 1;
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 14);
        Assert.Equal(1, _target.EnterCalls);
        _world.UnreadablePid = 200;

        await Run(15, 45);
        Assert.Equal(1, _target.EnterCalls);
        Assert.True(_service.GameRunning);
        Assert.Equal(0, _target.ExitCalls);

        _world.UnreadablePid = null;
        await Run(46, 46);
        Assert.Equal(2, _target.EnterCalls);
        Assert.Equal("yielded", _service.GetSession().State);
    }

    [Fact]
    public async Task Unavailable_snapshots_do_not_end_gaming_or_count_toward_exit_grace()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        Assert.Equal(1, _target.EnterCalls);
        _world.Remove(200);
        await Run(31, 31); // One genuine empty observation is not the whole exit grace.
        _world.SnapshotUnavailable = true;
        await Run(32, 50);
        Assert.Equal(0, _target.ExitCalls);
        Assert.True(_service.GameRunning);
        Assert.Contains("snapshot", _service.GetSession().LastError!);
        Assert.True(_service.GetSession().ProcessSnapshotUnavailable);

        _world.SnapshotUnavailable = false;
        await Run(51, 58);
        Assert.Equal(0, _target.ExitCalls);
        await Run(59, 59);
        Assert.Equal(1, _target.ExitCalls);
        Assert.False(_service.GameRunning);
        Assert.Null(_service.GetSession().LastError);
        Assert.False(_service.GetSession().ProcessSnapshotUnavailable);
    }

    [Fact]
    public async Task Unavailable_snapshots_do_not_count_toward_start_debounce()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 11);
        _world.SnapshotUnavailable = true;
        await Run(12, 22);
        _world.SnapshotUnavailable = false;
        await Run(23, 26);
        Assert.Equal(0, _target.EnterCalls);
        await Run(27, 27);
        Assert.Equal(1, _target.EnterCalls);
    }

    [Fact]
    public async Task Game_exit_restores_ai_availability()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _world.Remove(200);
        await Run(31, 60);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal("idle", _service.GetSession().State);
        Assert.Equal("AiReady", _target.CurrentState);
        Assert.Contains(7L, _target.Cleared);
    }

    [Fact]
    public async Task Nothing_happens_without_a_game()
    {
        await Run(0, 60);
        Assert.Equal(0, _target.EnterCalls);
        Assert.Equal("idle", _service.GetSession().State);
    }

    [Fact]
    public async Task Entry_is_retried_with_backoff_then_succeeds()
    {
        _target.EnterFailures = 2;
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 40);
        Assert.Equal(3, _target.EnterCalls);
        Assert.Equal("yielded", _service.GetSession().State);
        Assert.Null(_service.GetSession().LastError);
    }

    [Fact]
    public async Task Entry_failure_is_reported_honestly_after_bounded_attempts()
    {
        _target.EnterFailures = 99;
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 120);
        Assert.Equal(PlayniteSessionService.MaxAttempts, _target.EnterCalls);
        PlayniteSessionDto s = _service.GetSession();
        Assert.Equal("failed", s.State);
        Assert.False(string.IsNullOrWhiteSpace(s.LastError));
    }

    [Fact]
    public async Task Entry_exception_counts_as_a_failure_not_a_crash()
    {
        _target.EnterThrows = true;
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 120);
        Assert.Equal("failed", _service.GetSession().State);
        Assert.Contains("failed", _service.GetSession().LastError!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Exit_is_retried_then_succeeds()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _target.ExitFailures = 2;
        _world.Remove(200);
        await Run(31, 80);
        Assert.Equal(3, _target.ExitCalls);
        Assert.Equal("idle", _service.GetSession().State);
    }

    [Fact]
    public async Task The_final_restore_probe_cannot_use_an_outside_replacement_to_dismiss_a_captured_root()
    {
        const int ambiguousRoot = 101;
        var env = new FakeEnv();
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        File.WriteAllText(playnite, "fixture only");
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        _world.Add(100, 1, "Playnite.FullscreenApp.exe", -60, path: playnite)
            .Add(200, 100, "first-game.exe", 10);
        var service = new PlayniteSessionService(_settings, new PlayniteLocator(env),
            new PlayniteLauncher(_host, env, _ => true), _world, _target,
            clock: () => _now, elapsedClock: () => _now - FakeProcessWorld.T0);

        async Task TickThrough(int first, int last)
        {
            for (int tick = first; tick <= last; tick++)
            {
                _now = FakeProcessWorld.T0.AddSeconds(tick);
                await service.TickAsync(default);
            }
        }

        await TickThrough(10, 30);
        Assert.Equal(1, _target.EnterCalls);
        _world.Remove(200);
        _target.BeforeFreshRestoreProbe = () =>
        {
            if (_target.ExitCalls != 1) return;
            _world.Add(ambiguousRoot, 1, "Playnite.FullscreenApp.exe", 36, path: playnite)
                .Add(201, ambiguousRoot, "possible-game.exe", 37);
            _world.AfterCapture = () =>
            {
                _world.AfterCapture = null;
                _world.Add(ambiguousRoot, 1, "Playnite.FullscreenApp.exe", 39.1,
                    path: Path.Combine(Path.GetTempPath(), "fixture-other-playnite", "Playnite.FullscreenApp.exe"));
            };
        };

        await TickThrough(31, 39);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal(0, _target.OpenedAi);
        Assert.Equal("restore-deferred", service.GetSession().State);
        await TickThrough(40, 50);
        Assert.Equal(1, _target.OpenedAi);
        Assert.Equal("idle", service.GetSession().State);
    }

    [Fact]
    public async Task Watcher_never_spends_restore_grace_on_a_plausible_unreadable_successor()
    {
        _world.Add(200, 100, "first-game.exe", 10);
        await Run(10, 30);
        long ownedVersion = Assert.IsType<long>(_target.ActiveSessionVersion);
        _world.Remove(200);
        await Run(31, 35);
        _world.Add(201, 100, "possible-successor.exe", 36);
        _world.UnreadablePid = 201;

        await Run(36, 49);
        Assert.True(_service.GameRunning);
        Assert.Equal(ownedVersion, _target.ActiveSessionVersion);
        Assert.Equal(0, _target.ExitCalls);
        Assert.Empty(_target.Registered);

        _world.Remove(201);
        _world.UnreadablePid = null;
        await Run(50, 57);
        Assert.True(_service.GameRunning);
        Assert.Equal(0, _target.ExitCalls);
        Assert.Equal(0, _target.OpenedAi);

        await Run(58, 58);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal(1, _target.OpenedAi);
        Assert.Equal("idle", _service.GetSession().State);
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("unreadable")]
    [InlineData("idle")]
    public async Task The_late_restore_probe_never_opens_ai_on_a_new_or_unconfirmed_game(string observation)
    {
        _world.Add(200, 100, "first-game.exe", 10);
        await Run(10, 30);
        long ownedVersion = Assert.IsType<long>(_target.ActiveSessionVersion);
        _world.Remove(200);
        _target.BeforeFreshRestoreProbe = () =>
        {
            if (_target.ExitCalls != 1 || observation == "idle") return;
            _world.Add(201, 100, "second-game.exe", 39);
            if (observation == "unreadable") _world.UnreadablePid = 201;
        };
        await Run(31, 39);

        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal(observation == "idle" ? 1 : 0, _target.OpenedAi);
        if (observation == "idle") return;
        Assert.Equal("restore-deferred", _service.GetSession().State);
        Assert.Equal(ownedVersion, _target.DeferredVersion);
        Assert.Null(_target.ActiveSessionVersion);
        Assert.False(_service.GameRunning); // the detached observation did not publish or advance the live debounce

        _world.UnreadablePid = null;
        await Run(40, 50);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Empty(_target.Registered);
        Assert.True(_service.GameRunning);
        Assert.Equal(1, _target.EnterCalls);
        _world.Remove(201);
        await Run(51, 65);
        Assert.Equal(2, _target.ExitCalls);
        Assert.Equal(1, _target.OpenedAi);
        Assert.Equal("idle", _service.GetSession().State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_game_during_restore_retries_inherits_only_the_exact_owned_restore_obligation(bool ownerReplacedVersion)
    {
        _world.Add(200, 100, "first-game.exe", 10);
        await Run(10, 30);
        Assert.Equal(1, _target.EnterCalls);
        long ownedVersion = Assert.IsType<long>(_target.ActiveSessionVersion);
        _target.ExitFailures = 2;

        _world.Remove(200);
        await Run(31, 39); // end grace expires and first restore fails
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal("restoring", _service.GetSession().State);
        _world.Add(201, 100, "second-game.exe", 40);
        await Run(40, 43); // a due retry must not restore AI while the candidate qualifies
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal("restoring", _service.GetSession().State);
        if (ownerReplacedVersion) _target.ActiveSessionVersion = ownedVersion + 1;

        await Run(44, 50); // the new game qualifies and carries only the original exact obligation
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Equal("yielded", _service.GetSession().State);
        Assert.Equal("second-game", _service.GetSession().GameProcessName);
        bool oldProcessClaimCleared = _target.Cleared.Contains(ownedVersion);
        Assert.Empty(_target.Registered); // don't acquire control of the other game

        _world.Remove(201);
        await Run(51, 65);
        Assert.Equal("idle", _service.GetSession().State);
        if (ownerReplacedVersion)
        {
            Assert.Equal(1, _target.ExitCalls);
            Assert.Equal(ownedVersion + 1, _target.ActiveSessionVersion);
            Assert.Equal("GamingLocal", _target.CurrentState);
        }
        else
        {
            Assert.Equal(3, _target.ExitCalls);
            Assert.True(oldProcessClaimCleared);
            Assert.Null(_target.ActiveSessionVersion);
            Assert.Equal("AiReady", _target.CurrentState);
        }
    }

    [Fact]
    public async Task A_short_replacement_candidate_delays_but_never_consumes_the_restore_retry()
    {
        _world.Add(200, 100, "first-game.exe", 10);
        await Run(10, 30);
        long ownedVersion = Assert.IsType<long>(_target.ActiveSessionVersion);
        _target.ExitFailures = 1;
        _world.Remove(200);
        await Run(31, 39);
        Assert.Equal(1, _target.ExitCalls);

        _world.Add(201, 100, "short-game.exe", 40);
        await Run(40, 41);
        _world.UnreadablePid = 201;
        await Run(42, 43);
        Assert.False(_service.GameRunning);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Equal(ownedVersion, _target.ActiveSessionVersion);

        _world.Remove(201);
        await Run(44, 44);
        Assert.Equal(2, _target.ExitCalls);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Equal("idle", _service.GetSession().State);
        Assert.Equal("AiReady", _target.CurrentState);
        Assert.Null(_target.ActiveSessionVersion);
    }

    [Fact]
    public async Task Exit_failure_is_reported_never_hidden()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _target.ExitFailures = 99;
        _world.Remove(200);
        await Run(31, 150);
        Assert.Equal(PlayniteSessionService.MaxAttempts, _target.ExitCalls);
        Assert.Equal("failed", _service.GetSession().State);
        Assert.Contains("Return to AI", _service.GetSession().LastError!);
    }

    [Fact]
    public async Task Already_active_gaming_is_not_driven_or_ended_by_playnite()
    {
        _target.CurrentState = "GamingLocal";
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _world.Remove(200);
        await Run(31, 60);
        Assert.Equal(0, _target.EnterCalls);
        Assert.Equal(0, _target.ExitCalls);
    }

    [Fact]
    public async Task Owner_returning_to_ai_during_the_game_is_respected()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _target.ActiveSessionVersion = null;     // the owner pressed Return to AI
        _target.CurrentState = "AiReady";
        await Run(31, 60);
        Assert.Equal(1, _target.EnterCalls);      // never re-entered during the same game
        Assert.Equal("user-override", _service.GetSession().State);
        _world.Remove(200);
        await Run(61, 90);
        Assert.Equal(0, _target.ExitCalls);       // nothing of ours left to restore
    }

    [Fact]
    public async Task Disabled_ai_yield_keeps_passive_game_protection_without_touching_the_orchestrator()
    {
        SetYield(false);
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        Assert.True(_service.GameRunning);
        Assert.Equal("game", _service.GetSession().GameProcessName);
        Assert.Equal("disabled", _service.GetSession().State);
        Assert.Equal(PlayniteWatchCadence.Fast, _service.NextDelay);
        Assert.Equal(0, _target.EnterCalls);
        Assert.Empty(_target.Registered);

        _world.Remove(200);
        _world.SnapshotUnavailable = true;
        await Run(31, 45);
        Assert.True(_service.GameRunning);
        _world.SnapshotUnavailable = false;
        await Run(46, 60);
        Assert.False(_service.GameRunning);
        Assert.Equal("disabled", _service.GetSession().State);
        Assert.Equal(0, _target.ExitCalls);
    }

    [Fact]
    public async Task Disabling_automatic_yield_revokes_queued_retry_but_not_passive_observation()
    {
        _target.EnterFailures = 1;
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 14);
        Assert.Equal(1, _target.EnterCalls);
        SetYield(false);
        await Run(15, 30);
        Assert.Equal(1, _target.EnterCalls);
        Assert.True(_service.GameRunning);
        SetYield(true);
        await Run(31, 42);
        Assert.Equal(1, _target.EnterCalls); // Do not create a new yield for an already active game.
        _world.Remove(200);
        await Run(43, 55);
        _world.Add(201, 100, "next-game.exe", 60);
        await Run(60, 75);
        Assert.Equal(2, _target.EnterCalls);
        Assert.Equal("next-game", _service.GetSession().GameProcessName);
    }

    [Fact]
    public async Task Disabling_automatic_yield_keeps_the_owned_restore_and_does_not_yield_next_game()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        Assert.Equal(1, _target.EnterCalls);
        long owned = Assert.IsType<long>(_target.ActiveSessionVersion);
        SetYield(false);
        await Run(31, 40);
        Assert.True(_service.GameRunning);
        Assert.Equal(0, _target.ExitCalls);
        _world.Remove(200);
        await Run(41, 58);
        Assert.Equal(1, _target.ExitCalls);
        Assert.Contains(owned, _target.Cleared);
        _world.Add(201, 100, "next-game.exe", 60);
        await Run(60, 76);
        Assert.True(_service.GameRunning);
        Assert.Equal(1, _target.EnterCalls);
        Assert.Equal(1, _target.ExitCalls);
    }

    private void SetYield(bool enabled)
    {
        var settings = _settings.Get();
        settings.AiYieldEnabled = enabled;
        _settings.Save(settings);
    }

    [Fact]
    public async Task Skipped_component_never_touches_the_orchestrator()
    {
        _settings.SetSkipped(true);
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 60);
        Assert.Equal(0, _target.EnterCalls);
        Assert.False(_service.GameRunning);
        Assert.Equal(PlayniteWatchCadence.Disabled, _service.NextDelay);
    }

    [Fact]
    public async Task Closing_playnite_during_the_game_keeps_ai_off_until_the_game_ends()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _world.Remove(100);
        await Run(31, 100);
        Assert.Equal(0, _target.ExitCalls);
        _world.Remove(200);
        await Run(101, 130);
        Assert.Equal(1, _target.ExitCalls);
    }

    [Fact]
    public async Task Relaunch_drives_a_second_session()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        _world.Remove(200);
        await Run(31, 60);
        _target.NextVersion = 9;
        _world.Add(201, 100, "game2.exe", 70);
        await Run(70, 90);
        Assert.Equal(2, _target.EnterCalls);
        Assert.Equal("yielded", _service.GetSession().State);
    }

    [Fact]
    public async Task Rapid_start_stop_does_not_reach_the_orchestrator()
    {
        for (int i = 0; i < 4; i++)
        {
            _world.Add(300 + i, 100, "stub.exe", i * 10);
            await Run(i * 10, i * 10 + 1);
            _world.Remove(300 + i);
            await Run(i * 10 + 2, i * 10 + 8);
        }
        Assert.Equal(0, _target.EnterCalls);
    }

    [Fact]
    public async Task Cancellation_stops_a_tick_cleanly()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 12);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _now = FakeProcessWorld.T0.AddSeconds(20);
        // The entry attempt observes the cancelled token through the target; the fake ignores it, so it must at least not throw.
        await _service.TickAsync(cts.Token);
    }

    [Fact]
    public async Task Pause_ownership_is_registered_only_for_a_playnite_that_paRuX_started()
    {
        _world.Add(200, 100, "game.exe", 10);
        await Run(10, 30);
        Assert.Empty(_target.Registered);   // Playnite was not started by PaRuX in this test
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("owned-window-opening")]
    [InlineData("store-child")]
    [InlineData("same-pid-replacement")]
    [InlineData("path-changed")]
    [InlineData("unreadable")]
    [InlineData("root-ended")]
    [InlineData("version-changed")]
    [InlineData("yield-disabled")]
    public async Task Pause_receipt_requires_the_exact_live_owned_game_after_yield(string transition)
    {
        string playnite = Path.Combine(_dir, "Playnite.FullscreenApp.exe");
        string game = Path.Combine(_dir, "NativeGame.exe");
        File.WriteAllText(playnite, "fixture only; FakeHost never executes it");
        var env = new FakeEnv();
        env.Files.Add(playnite);
        Assert.True(_settings.SetLocatedFolder(_dir));
        var host = new FakeHost { FixtureStartUtc = FakeProcessWorld.T0 };
        var launcher = new PlayniteLauncher(host, env, _ => true);
        var component = new PlayniteLocator(env).Detect(_dir);
        Assert.True(launcher.Launch(component, _settings.Get(), "console", null, explicitRequest: true).Ok);
        var root = Assert.IsType<FakeHost.Proc>(host.Last);
        var source = new FakeProcessWorld().Add(root.Id, 1, "Playnite.FullscreenApp.exe", 0, path: playnite);
        const int gamePid = 44;
        if (transition == "store-child")
            source.Add(43, 1, "steam.exe", 1).Add(gamePid, 43, "NativeGame.exe", 10, path: game);
        else
            source.Add(gamePid, root.Id, "NativeGame.exe", 10, window: transition != "owned-window-opening", path: game);
        _target.OnEntered = () =>
        {
            switch (transition)
            {
                case "same-pid-replacement": source.Add(gamePid, root.Id, "NativeGame.exe", 14, path: game); break;
                case "path-changed": source.Add(gamePid, root.Id, "NativeGame.exe", 10, path: game + ".other"); break;
                case "unreadable": source.UnreadablePid = gamePid; break;
                case "root-ended": root.ExitNow(); break;
                case "version-changed": _target.ActiveSessionVersion = _target.NextVersion + 1; break;
                case "yield-disabled":
                    var settings = _settings.Get();
                    settings.AiYieldEnabled = false;
                    Assert.Null(_settings.Save(settings).Error);
                    break;
            }
        };
        var service = new PlayniteSessionService(_settings, new PlayniteLocator(env), launcher, source, _target,
            new PlayniteGameSessionTracker(9999, TimeSpan.FromSeconds(4)), () => _now, elapsedClock: () => _now - FakeProcessWorld.T0);
        _now = FakeProcessWorld.T0.AddSeconds(10);
        await service.TickAsync(default);
        _now = FakeProcessWorld.T0.AddSeconds(14);
        await service.TickAsync(default);

        Assert.Equal(1, _target.EnterCalls); // Observational Gaming yield does not confer process ownership.
        Assert.Equal("yielded", service.GetSession().State);
        if (transition is "owned" or "owned-window-opening")
            Assert.Equal((gamePid, _target.NextVersion), Assert.Single(_target.Registered));
        else
            Assert.Empty(_target.Registered);

        source.UnreadablePid = null;
        source.Remove(gamePid);
        _now = FakeProcessWorld.T0.AddSeconds(16);
        await service.TickAsync(default);
        _now = FakeProcessWorld.T0.AddSeconds(25);
        await service.TickAsync(default);
        Assert.Equal(transition == "version-changed" ? 0 : 1, _target.ExitCalls);
    }

    [Fact]
    public async Task Foreign_process_activity_never_changes_state()
    {
        _world.Add(500, 1, "chrome.exe", 5).Add(501, 500, "chrome-render.exe", 5);
        await Run(5, 60);
        Assert.Equal(0, _target.EnterCalls);
        Assert.Equal(0, _service.GetSession().TrackedProcessCount);
    }
}
