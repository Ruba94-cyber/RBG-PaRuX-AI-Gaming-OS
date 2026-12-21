using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Everything here uses fakes: no real pad, ViGEmBus or HidHide is touched (those need physical hardware).</summary>
public sealed class VirtualPadActivationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-vact-" + Guid.NewGuid().ToString("N"));
    private readonly RawPadMappingStore _deviceStore;
    private readonly GamePadProfileStore _gameStore;
    private readonly string _exe;
    private const string Pad = "{wgi/nrid/test-pad-1}";
    private const string HidPath = @"HID\VID_054C&PID_09CC\7&2a1b3c&0&0000";

    public VirtualPadActivationTests()
    {
        Directory.CreateDirectory(_dir);
        _deviceStore = new RawPadMappingStore(Path.Combine(_dir, "device"));
        _gameStore = new GamePadProfileStore(Path.Combine(_dir, "game"), _deviceStore);
        _exe = Path.Combine(_dir, "PaRuX.exe");
        File.WriteAllBytes(_exe, new byte[20_000]);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ------------------------------------------------------------ fakes

    private sealed class Source : IRawGamepadSource
    {
        public string DeviceId { get; set; } = Pad;
        public volatile bool Connected = true;
        public bool TryRead(out RawGamepadState? state)
        {
            state = Connected ? new RawGamepadState(new[] { true }, new[] { 0.0 }, -1) : null;
            return Connected;
        }
    }

    private sealed class FakePad : IVirtualXboxPad
    {
        public readonly List<Xbox360Report> Reports = new();
        public int Disposals;
        public Action? BeforeDispose;
        public bool Submit(Xbox360Report report) { lock (Reports) Reports.Add(report); return true; }
        public void Dispose()
        {
            BeforeDispose?.Invoke();
            Interlocked.Increment(ref Disposals);
        }
        public Xbox360Report? Last { get { lock (Reports) return Reports.Count == 0 ? null : Reports[^1]; } }
    }

    private sealed class Backend : IVirtualControllerBackend
    {
        public string Id => "fake";
        public int Attempts;
        public int SlotFailures;       // first N creations fail with a transient message
        public string? PermanentError; // every creation fails with this
        public Action? OnAttempt;
        public readonly FakePad Pad = new();
        public IVirtualXboxPad? TryCreatePad(out string? error)
        {
            Attempts++;
            OnAttempt?.Invoke();
            if (PermanentError is not null) { error = PermanentError; return null; }
            if (SlotFailures > 0) { SlotFailures--; error = "The virtual controller driver has no free slot."; return null; }
            error = null;
            return Pad;
        }
    }

    private sealed class Isolation : IPadIsolation
    {
        public bool IsolateSucceeds = true;
        public volatile bool Still = true;
        public bool Throws;
        public int IsolateCalls;
        public Func<CancellationToken, Task<bool>>? Check;
        public Task<PadIsolationOutcome> IsolateAsync(PadDeviceIdentity device, CancellationToken ct)
        {
            IsolateCalls++;
            return Task.FromResult(IsolateSucceeds
                ? new PadIsolationOutcome(true, "hidden", HidPath)
                : new PadIsolationOutcome(false, "The binding could not be proven. Nothing was hidden.", null));
        }
        public Task<bool> IsStillIsolatedAsync(string path, CancellationToken ct)
        {
            if (Throws) throw new InvalidOperationException("synthetic");
            return Check?.Invoke(ct) ?? Task.FromResult(Still);
        }
    }

    private sealed class IsolationClock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _time);
        internal void AdvanceMilliseconds(long amount) => Interlocked.Add(ref _time, amount);
    }

    private static PadDeviceIdentity Identity() => new(Pad, "Test pad", 0x054C, 0x09CC, 1);
    private static PadMapping MapTo(ushort bit) => new() { Buttons = new() { [0] = bit }, LeftXAxis = 0 };

    private sealed class Rig : IAsyncDisposable
    {
        public Backend Backend = new();
        public Isolation Isolation = new();
        public Source Source = new();
        public Func<IRawGamepadSource?>? Reopen;
        public int Opens;
        public bool DriverPresent = true;
        public VirtualPadForwardingService Service = null!;
        public ValueTask DisposeAsync() => Service.DisposeAsync();
    }

    private Rig MakeRig(bool saveDeviceMapping = true,
        Func<string?, CancellationToken, Task<GamingControllerProfile?>>? feel = null,
        VirtualPadServiceOptions? options = null)
    {
        var rig = new Rig();
        if (saveDeviceMapping) Assert.True(_deviceStore.Save(Pad, MapTo(Xbox360Report.A), out _));
        rig.Service = new VirtualPadForwardingService(rig.Backend, id =>
        {
            if (id != Pad) return null;
            rig.Opens++;
            return rig.Reopen is { } reopen ? reopen() : rig.Source;
        },
            () => rig.DriverPresent ? (true, null) : (false, null), rig.Isolation, _gameStore,
            options ?? new VirtualPadServiceOptions
            {
                Interval = TimeSpan.FromMilliseconds(10), RetryDelay = TimeSpan.FromMilliseconds(5),
                IsolationRefresh = TimeSpan.FromMilliseconds(20), IsolationMaxAge = TimeSpan.FromMilliseconds(250),
                // Mapping and disconnect tests do not depend on host scheduling
                // latency. The explicit expiry case below advances this clock.
                IsolationClock = new IsolationClock(), MaxStartAttempts = 3
            }, feel);
        return rig;
    }

    private static async Task WaitUntil(Func<bool> condition, string what = "condition")
    {
        for (int i = 0; i < 400; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.True(condition(), "Never reached: " + what);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_stop_without_confirmed_cleanup_retains_the_exact_pad_until_retry(bool pauseFirst)
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        await using var rig = MakeRig();
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCleanup = new ManualResetEventSlim();
        rig.Backend.Pad.BeforeDispose = () =>
        {
            cleanupEntered.TrySetResult();
            if (!releaseCleanup.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Fixture did not release cleanup.");
        };

        try
        {
            var started = await rig.Service.StartAsync(Identity(), true, null);
            Assert.Equal(VirtualPadPhase.Running, started.Phase);
            if (pauseFirst)
                await rig.Service.OnDeviceRemovedAsync(Pad).WaitAsync(TimeSpan.FromSeconds(8));

            using var interrupted = new CancellationTokenSource();
            var stopping = rig.Service.StopAsync(interrupted.Token);
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            interrupted.Cancel();
            var unconfirmed = await stopping.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(pauseFirst ? VirtualPadPhase.PausedRemoved : VirtualPadPhase.Running, unconfirmed.Phase);
            Assert.Contains("ownership remains", unconfirmed.Message);
            Assert.Equal(unconfirmed.Phase, rig.Service.Status.Phase);
            Assert.Equal(1, rig.Backend.Attempts);
            Assert.Equal(0, Volatile.Read(ref rig.Backend.Pad.Disposals));
            await rig.Service.OnGameStartedAsync("game-1").WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(PadMappingSource.DeviceMapping, rig.Service.Status.MappingSource);
            Assert.Equal(unconfirmed.GameId, rig.Service.Status.GameId);
            Assert.Equal(1, rig.Backend.Attempts);
        }
        finally { releaseCleanup.Set(); }

        await WaitUntil(() => Volatile.Read(ref rig.Backend.Pad.Disposals) == 1, "pending pad cleaned up");
        await rig.Service.OnGameStoppedAsync();
        await rig.Service.OnDeviceAddedAsync(Pad);
        Assert.False(rig.Service.Status.CanRearm);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Contains("previous Stop", (await rig.Service.StartAsync(Identity(), true, null)).Message);

        var stopped = await rig.Service.StopAsync();
        Assert.Equal(VirtualPadPhase.Idle, stopped.Phase);
        Assert.Equal(default(Xbox360Report), rig.Backend.Pad.Last);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(1, rig.Backend.Pad.Disposals);
    }

    // ------------------------------------------------------------ binding verification (fail closed)

    private static HidGamingDevice Hid(string path, ushort v = 0x054C, ushort p = 0x09CC) => new(path, v, p);

    [Fact]
    public void Raw_controller_isolation_identity_checks_all_devices_not_just_the_ui_first_sixteen()
    {
        var observed = Enumerable.Range(0, 20)
            .Select(n => new RawPadIdentitySnapshot(
                "other-" + n, (ushort)0x045e, (ushort)n)).ToList();
        observed[0] = new RawPadIdentitySnapshot("selected", 0x054c, 0x09cc);
        Assert.Equal(1, PadBindingVerifier.CountMatchingRawControllers(
            "selected", 0x054c, 0x09cc, observed));

        // Identical second controller lies beyond the 16 entries shown in UI.
        observed[19] = new RawPadIdentitySnapshot("duplicate-pad", 0x054c, 0x09cc);
        Assert.Equal(2, PadBindingVerifier.CountMatchingRawControllers(
            "selected", 0x054c, 0x09cc, observed));
        Assert.False(PadBindingVerifier.Verify(0x054c, 0x09cc,
            PadBindingVerifier.CountMatchingRawControllers("selected", 0x054c, 0x09cc, observed),
            new[] { Hid(HidPath) }).Proven);
    }

    [Fact]
    public void Stale_selected_raw_controller_fails_closed_even_when_an_identical_pad_remains()
    {
        var observed = new[]
        {
            new RawPadIdentitySnapshot("different-instance", 0x054c, 0x09cc)
        };
        Assert.Equal(0, PadBindingVerifier.CountMatchingRawControllers(
            "disconnected-instance", 0x054c, 0x09cc, observed));
        Assert.Equal(0, PadBindingVerifier.CountMatchingRawControllers(
            null, 0x054c, 0x09cc, observed));
        Assert.Equal(0, PadBindingVerifier.CountMatchingRawControllers(
            "different-instance", 0, 0, observed));
        Assert.Equal(0, PadBindingVerifier.CountMatchingRawControllers(
            "different-instance", 0x054c, 0x09cc, null));
        Assert.Equal(1, PadBindingVerifier.CountMatchingRawControllers(
            "different-instance", 0x054c, 0x09cc, observed));
    }

    [Fact]
    public void Binding_is_proven_only_for_exactly_one_matching_hid_device()
    {
        var ok = PadBindingVerifier.Verify(0x054C, 0x09CC, 1, new[] { Hid(HidPath), Hid(@"HID\VID_057E&PID_2009\1", 0x057E, 0x2009) });
        Assert.True(ok.Proven);
        Assert.Equal(HidPath, ok.InstancePath);
    }

    [Fact]
    public void Binding_fails_closed_when_ambiguous_missing_or_identity_unknown()
    {
        Assert.False(PadBindingVerifier.Verify(0x054C, 0x09CC, 2, new[] { Hid(HidPath) }).Proven);           // two identical pads
        Assert.False(PadBindingVerifier.Verify(0x054C, 0x09CC, 1, new[] { Hid(HidPath), Hid(@"HID\VID_054C&PID_09CC\2") }).Proven); // two HID matches
        Assert.False(PadBindingVerifier.Verify(0x054C, 0x09CC, 1, new[] { Hid(@"HID\VID_057E&PID_2009\1", 0x057E, 0x2009) }).Proven);               // none match
        Assert.False(PadBindingVerifier.Verify(0x054C, 0x09CC, 1, Array.Empty<HidGamingDevice>()).Proven);
        Assert.False(PadBindingVerifier.Verify(0, 0, 1, new[] { Hid(HidPath, 0, 0) }).Proven);               // unknown identity
        Assert.False(PadBindingVerifier.Verify(0x054C, 0x09CC, 0, new[] { Hid(HidPath) }).Proven);           // pad no longer listed
    }

    [Fact]
    public void Gaming_device_list_parser_reads_present_devices_and_rejects_garbage()
    {
        const string json = """
        [{"friendlyName":"Pad","devices":[{"present":true,"gamingDevice":true,"deviceInstancePath":"HID\\VID_054C&PID_09CC\\7&2a1b3c&0&0000"},
        {"present":false,"deviceInstancePath":"HID\\VID_057E&PID_2009\\gone"}]}]
        """;
        var list = HidGamingDeviceListParser.Parse(json);
        Assert.NotNull(list);
        var only = Assert.Single(list!);
        Assert.Equal((ushort)0x054C, only.VendorId);
        Assert.Null(HidGamingDeviceListParser.Parse("not json"));
        Assert.Null(HidGamingDeviceListParser.Parse(""));
    }

    private sealed class HidCli
    {
        public string GamingOutput = "";
        public int GamingExit;
        public bool Cloak;
        public readonly List<string> Apps = new(), Devices = new(), Log = new();
        public Task<(int, string)> Run(HidHideManager.ProcessSpec spec, CancellationToken ct)
        {
            string cmd = spec.Arguments[0];
            string arg = spec.Arguments.Count > 1 ? spec.Arguments[1] : "";
            Log.Add(cmd);
            switch (cmd)
            {
                case "--dev-gaming": return Task.FromResult((GamingExit, GamingOutput));
                case "--cloak-state": return Task.FromResult((0, Cloak ? "--cloak-on" : "--cloak-off"));
                case "--app-list": return Task.FromResult((0, string.Join("\n", Apps.Select(a => $"--app-reg \"{a}\""))));
                case "--dev-list": return Task.FromResult((0, string.Join("\n", Devices.Select(d => $"--dev-hide \"{d}\""))));
                case "--cloak-on": Cloak = true; break;
                case "--cloak-off": Cloak = false; break;
                case "--app-unreg": Apps.RemoveAll(a => a == arg); break;
                case "--dev-unhide": Devices.RemoveAll(d => d == arg); break;
                case "--app-reg": Apps.Add(arg); break;
                case "--dev-hide": Devices.Add(arg); break;
            }
            return Task.FromResult((0, ""));
        }
    }

    private const string OneDeviceJson =
        """[{"devices":[{"present":true,"deviceInstancePath":"HID\\VID_054C&PID_09CC\\7&2a1b3c&0&0000"}]}]""";

    private HidHideManager HidManager(HidCli cli) =>
        new(() => @"C:\fake\HidHideCLI.exe", cli.Run, Path.Combine(_dir, "journal.json"));

    [Fact]
    public async Task Hide_requires_consent_and_changes_nothing_without_it()
    {
        var cli = new HidCli { GamingOutput = OneDeviceJson };
        var result = await HidManager(cli).HideVerifiedAsync(0x054C, 0x09CC, 1, false, _exe, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(cli.Log);
    }

    [Fact]
    public async Task Hide_is_refused_without_changes_when_the_binding_cannot_be_proven()
    {
        var cli = new HidCli { GamingOutput = OneDeviceJson };
        var ambiguous = await HidManager(cli).HideVerifiedAsync(0x054C, 0x09CC, 2, true, _exe, CancellationToken.None);
        Assert.False(ambiguous.Success);
        Assert.False(ambiguous.BindingProven);
        Assert.Contains("Nothing was hidden", ambiguous.Message);

        cli.GamingOutput = "<<garbage>>";
        Assert.False((await HidManager(cli).HideVerifiedAsync(0x054C, 0x09CC, 1, true, _exe, CancellationToken.None)).Success);
        cli.GamingOutput = OneDeviceJson; cli.GamingExit = 5;
        Assert.False((await HidManager(cli).HideVerifiedAsync(0x054C, 0x09CC, 1, true, _exe, CancellationToken.None)).Success);

        Assert.Empty(cli.Devices);
        Assert.False(cli.Cloak);
        Assert.DoesNotContain("--dev-hide", cli.Log);
        Assert.False(File.Exists(Path.Combine(_dir, "journal.json")));
    }

    [Fact]
    public async Task Hide_with_consent_and_a_proven_binding_hides_exactly_that_instance_and_keeps_the_journal()
    {
        var cli = new HidCli { GamingOutput = OneDeviceJson };
        var manager = HidManager(cli);
        var result = await manager.HideVerifiedAsync(0x054C, 0x09CC, 1, true, _exe, CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(result.BindingProven);
        Assert.Equal(HidPath, result.InstancePath);
        Assert.Equal(new[] { HidPath }, cli.Devices);
        Assert.True(manager.RecoveryRequired);
        Assert.True(await manager.IsIsolatedAsync(HidPath, CancellationToken.None));
        Assert.False(await manager.IsIsolatedAsync(@"HID\VID_057E&PID_2009\1", CancellationToken.None));
        Assert.True((await manager.RestoreAsync(CancellationToken.None)).Success);
        Assert.False(await manager.IsIsolatedAsync(HidPath, CancellationToken.None));
    }

    // ------------------------------------------------------------ mapping model

    [Fact]
    public void Full_mapping_supports_all_buttons_hat_routing_and_axis_inversion()
    {
        var mapping = new PadMapping
        {
            Buttons = new() { [0] = Xbox360Report.A, [1] = Xbox360Report.B, [2] = Xbox360Report.X, [3] = Xbox360Report.Y,
                [4] = Xbox360Report.LeftShoulder, [5] = Xbox360Report.RightShoulder, [6] = Xbox360Report.Back,
                [7] = Xbox360Report.Start, [8] = Xbox360Report.LeftThumb, [9] = Xbox360Report.RightThumb, [10] = Xbox360Report.Guide },
            LeftXAxis = 0, InvertLeftX = true, HatTarget = PadHatTarget.LeftStick
        };
        Assert.Null(mapping.Validate());
        var state = new RawGamepadState(new bool[12].Select((_, i) => i is 4 or 7 or 10).ToArray(), new[] { 0.5 }, 2);
        var report = GenericPadMapper.Map(state, mapping);
        Assert.Equal((ushort)(Xbox360Report.LeftShoulder | Xbox360Report.Start | Xbox360Report.Guide), report.Buttons);
        Assert.Equal(32767, report.LeftX);   // hat right overrides the inverted stick
        Assert.Equal(0, report.LeftY);

        mapping.HatTarget = PadHatTarget.Dpad;
        var dpad = GenericPadMapper.Map(state, mapping);
        Assert.True((dpad.Buttons & Xbox360Report.DpadRight) != 0);
        Assert.True(dpad.LeftX < 0);         // InvertLeftX flips +0.5
        var clone = mapping.Clone();
        clone.Buttons[0] = Xbox360Report.B;
        Assert.Equal(Xbox360Report.A, mapping.Buttons[0]);
        Assert.Equal(PadHatTarget.Dpad, clone.HatTarget);
        mapping.HatTarget = (PadHatTarget)99;
        Assert.NotNull(mapping.Validate());
    }

    // ------------------------------------------------------------ per-game profiles

    [Fact]
    public void Game_profile_wins_and_the_device_mapping_is_the_fallback()
    {
        Assert.True(_deviceStore.Save(Pad, MapTo(Xbox360Report.A), out _));
        Assert.Equal(PadMappingSource.DeviceMapping, _gameStore.Resolve(Pad, "game-1").Source);
        Assert.Equal(PadMappingSource.DeviceMapping, _gameStore.Resolve(Pad, null).Source);
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        var game = _gameStore.Resolve(Pad, "game-1");
        Assert.Equal(PadMappingSource.GameProfile, game.Source);
        Assert.Equal(Xbox360Report.B, game.Mapping!.Buttons[0]);
        Assert.Equal(PadMappingSource.DeviceMapping, _gameStore.Resolve(Pad, "game-2").Source);
        Assert.Equal(PadMappingSource.None, _gameStore.Resolve("{other-pad}", "game-1").Source);
        Assert.True(_gameStore.Delete("game-1", Pad));
        Assert.Equal(PadMappingSource.DeviceMapping, _gameStore.Resolve(Pad, "game-1").Source);
    }

    [Fact]
    public void A_damaged_game_profile_is_preserved_and_the_device_mapping_still_applies()
    {
        Assert.True(_deviceStore.Save(Pad, MapTo(Xbox360Report.A), out _));
        Assert.True(_gameStore.Save("g", Pad, MapTo(Xbox360Report.B), out _));
        string file = Directory.GetFiles(Path.Combine(_dir, "game"), "*.json").Single();
        File.WriteAllText(file, "{ broken");
        var resolved = _gameStore.Resolve(Pad, "g");
        Assert.Equal(PadMappingSource.DeviceMapping, resolved.Source);
        Assert.NotNull(resolved.Error);
        Assert.Equal("{ broken", File.ReadAllText(file));
        Assert.False(_gameStore.Save("g", Pad, MapTo(Xbox360Report.X), out _)); // never overwrites a damaged file
        Assert.Equal("{ broken", File.ReadAllText(file));
    }

    [Fact]
    public void Game_profiles_reject_invalid_ids_and_mappings_and_store_no_plaintext_ids()
    {
        Assert.False(_gameStore.Save("", Pad, MapTo(Xbox360Report.A), out _));
        Assert.False(_gameStore.Save("g\n", Pad, MapTo(Xbox360Report.A), out _));
        var bad = MapTo(Xbox360Report.A); bad.StickDeadzone = double.NaN;
        Assert.False(_gameStore.Save("g", Pad, bad, out _));
        Assert.True(_gameStore.Save("secret-game-id", Pad, MapTo(Xbox360Report.A), out _));
        string file = Directory.GetFiles(Path.Combine(_dir, "game"), "*.json").Single();
        Assert.DoesNotContain("secret-game-id", file + File.ReadAllText(file));
        Assert.DoesNotContain("test-pad-1", file + File.ReadAllText(file));
    }

    // ------------------------------------------------------------ service: refusals

    [Fact]
    public async Task Driver_absent_refuses_before_any_isolation_or_pad_creation()
    {
        await using var rig = MakeRig();
        rig.DriverPresent = false;
        var status = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Contains("never installs", status.Message);
        Assert.Equal(0, rig.Backend.Attempts);
        Assert.Equal(0, rig.Isolation.IsolateCalls);
    }

    [Fact]
    public async Task Start_without_consent_to_hide_is_refused_and_hides_nothing()
    {
        await using var rig = MakeRig();
        rig.Isolation.Still = false;
        var status = await rig.Service.StartAsync(Identity(), false, null);
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Equal(0, rig.Isolation.IsolateCalls);
        Assert.Equal(0, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Unproven_binding_means_no_hiding_and_no_forwarding()
    {
        await using var rig = MakeRig();
        rig.Isolation.IsolateSucceeds = false;
        var status = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Contains("Nothing was hidden", status.Message);
        Assert.Equal(0, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Missing_mapping_is_refused()
    {
        await using var rig = MakeRig(saveDeviceMapping: false);
        var status = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Equal(0, rig.Isolation.IsolateCalls);
    }

    [Fact]
    public async Task Missing_physical_pad_is_refused()
    {
        await using var rig = MakeRig();
        var status = await rig.Service.StartAsync(Identity() with { DeviceId = "{unknown}" }, true, null);
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Equal(0, rig.Backend.Attempts);
    }

    // ------------------------------------------------------------ service: run / stop / isolation

    [Fact]
    public async Task Start_forwards_and_explicit_stop_leaves_a_neutral_unplugged_pad()
    {
        await using var rig = MakeRig();
        var status = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Running, status.Phase);
        Assert.Equal(PadMappingSource.DeviceMapping, status.MappingSource);
        await WaitUntil(() => rig.Backend.Pad.Reports.Any(r => r.Buttons == Xbox360Report.A), "A forwarded");
        var stopped = await rig.Service.StopAsync();
        Assert.Equal(VirtualPadPhase.Idle, stopped.Phase);
        Assert.True(rig.Backend.Pad.Last == default(Xbox360Report), "last report is neutral");
        Assert.Equal(1, rig.Backend.Pad.Disposals);
        Assert.Equal(1, rig.Isolation.IsolateCalls);
    }

    [Fact]
    public async Task A_second_start_while_running_is_refused()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        var again = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Running, again.Phase);
        Assert.Equal(1, rig.Backend.Attempts);
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task Loss_of_isolation_stops_forwarding_and_neutralises()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await WaitUntil(() => rig.Backend.Pad.Reports.Any(r => r.Buttons == Xbox360Report.A));
        rig.Isolation.Still = false;
        await WaitUntil(() => rig.Backend.Pad.Disposals == 1, "pad unplugged");
        Assert.True(rig.Backend.Pad.Last == default(Xbox360Report), "last report is neutral");
        var status = rig.Service.Status;
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Contains("isolation", status.Message, StringComparison.OrdinalIgnoreCase);
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task A_failing_isolation_check_is_treated_as_lost_isolation()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        rig.Isolation.Throws = true;
        await WaitUntil(() => rig.Backend.Pad.Disposals == 1, "pad unplugged");
        Assert.Equal(VirtualPadPhase.Failed, rig.Service.Status.Phase);
    }

    [Fact]
    public async Task Isolation_expires_at_its_bound_when_the_next_check_stalls()
    {
        var clock = new IsolationClock();
        int calls = 0;
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = MakeRig(options: new VirtualPadServiceOptions
        {
            IsolationRefresh = TimeSpan.FromMilliseconds(20),
            IsolationMaxAge = TimeSpan.FromMilliseconds(250),
            IsolationClock = clock
        });
        rig.Isolation.Check = async token =>
        {
            if (Interlocked.Increment(ref calls) == 1) return true;
            refresh.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return false;
        };

        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.StartAsync(Identity(), true, null)).Phase);
        await refresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.AdvanceMilliseconds(249);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "fresh isolation keeps forwarding");
        Assert.Equal(VirtualPadPhase.Running, rig.Service.Status.Phase);

        clock.AdvanceMilliseconds(1);
        await WaitUntil(() => Volatile.Read(ref rig.Backend.Pad.Disposals) == 1
            && rig.Service.Status.Phase == VirtualPadPhase.Failed, "stale isolation removes the pad");
        Assert.Equal(default(Xbox360Report), rig.Backend.Pad.Last);
        Assert.Contains("isolation", rig.Service.Status.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------ service: bounded retries

    [Fact]
    public async Task Transient_driver_busy_is_retried_a_bounded_number_of_times()
    {
        await using var rig = MakeRig();
        rig.Backend.SlotFailures = 2;
        var status = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Running, status.Phase);
        Assert.Equal(3, rig.Backend.Attempts);
        await rig.Service.StopAsync();

        await using var stuck = MakeRig();
        stuck.Backend.SlotFailures = 100;
        var failed = await stuck.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Failed, failed.Phase);
        Assert.Equal(3, stuck.Backend.Attempts);
    }

    [Fact]
    public async Task Permanent_errors_are_not_retried()
    {
        await using var rig = MakeRig();
        rig.Backend.PermanentError = "The installed virtual controller driver is a different version than PaRuX expects.";
        var status = await rig.Service.StartAsync(Identity(), true, null);
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Equal(1, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Cancelled_start_leaves_nothing_running()
    {
        await using var rig = MakeRig();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var status = await rig.Service.StartAsync(Identity(), true, null, cts.Token);
        Assert.Equal(VirtualPadPhase.Idle, status.Phase);
        Assert.Equal(0, rig.Backend.Attempts);
    }

    [Fact]
    public async Task A_cancelled_second_start_preserves_the_active_pad_and_game()
    {
        await using var rig = MakeRig();
        var original = await rig.Service.StartAsync(Identity(), true, "already-running");
        Assert.Equal(VirtualPadPhase.Running, original.Phase);

        using var rejected = new CancellationTokenSource();
        rejected.Cancel();
        var cancelled = await rig.Service.StartAsync(Identity(), true, "cancelled-game", rejected.Token);

        Assert.Equal(VirtualPadPhase.Running, cancelled.Phase);
        Assert.Equal("already-running", cancelled.GameId);
        Assert.Equal(original, rig.Service.Status);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(0, rig.Backend.Pad.Disposals);
    }

    [Fact]
    public async Task Cancellation_while_retrying_drains_the_unpublished_isolation_monitor()
    {
        using var request = new CancellationTokenSource();
        using var cleanup = new CancellationTokenSource();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = MakeRig(options: new VirtualPadServiceOptions
        {
            RetryDelay = TimeSpan.FromSeconds(30),
            IsolationRefresh = TimeSpan.FromMilliseconds(20),
            IsolationMaxAge = TimeSpan.FromSeconds(6)
        });
        rig.Backend.SlotFailures = 1;
        rig.Backend.OnAttempt = () => attempted.TrySetResult();
        rig.Isolation.Check = async checkToken =>
        {
            if (checkToken == request.Token) return true; // Prime, not the monitor's independent refresh.
            refreshEntered.TrySetResult();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cleanup.Token, checkToken);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token); }
            finally
            {
                if (checkToken.IsCancellationRequested) refreshCancelled.TrySetResult();
            }
            return true;
        };

        Task<VirtualPadServiceStatus> starting = rig.Service.StartAsync(Identity(), true, null, request.Token);
        try
        {
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            request.Cancel();
            var stopped = await starting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(VirtualPadPhase.Idle, stopped.Phase);
            Assert.True(refreshCancelled.Task.IsCompletedSuccessfully);
            Assert.Equal(1, rig.Backend.Attempts);
            Assert.Equal(0, rig.Backend.Pad.Disposals);
        }
        finally
        {
            request.Cancel();
            cleanup.Cancel(); // Allows the pre-fix regression path to retire too.
        }
    }

    // ------------------------------------------------------------ service: hot-plug

    [Fact]
    public async Task Removal_neutralises_and_pauses_and_return_only_offers_an_explicit_rearm()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await WaitUntil(() => rig.Backend.Pad.Reports.Any(r => r.Buttons == Xbox360Report.A));

        await rig.Service.OnDeviceRemovedAsync(Pad);
        Assert.Equal(VirtualPadPhase.PausedRemoved, rig.Service.Status.Phase);
        Assert.True(rig.Backend.Pad.Last == default(Xbox360Report), "last report is neutral");
        Assert.Equal(1, rig.Backend.Pad.Disposals);

        await rig.Service.OnDeviceAddedAsync(Pad);
        var offered = rig.Service.Status;
        Assert.Equal(VirtualPadPhase.PausedRemoved, offered.Phase); // never resumes by itself
        Assert.True(offered.CanRearm);
        await Task.Delay(60);
        Assert.Equal(1, rig.Backend.Attempts);

        var rearmed = await rig.Service.RearmAsync();
        Assert.Equal(VirtualPadPhase.Running, rearmed.Phase);
        Assert.Equal(2, rig.Backend.Attempts);
        Assert.Equal(1, rig.Isolation.IsolateCalls); // re-arm never hides anything again
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task Retired_hotplug_notifications_cannot_touch_a_new_same_device_visit()
    {
        await using var rig = MakeRig();
        object current = new();
        object first = current;
        Func<bool> oldVisit = () => ReferenceEquals(current, first);
        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.StartAsync(Identity(), true, null)).Phase);
        Assert.Equal(VirtualPadPhase.Idle, (await rig.Service.StopAsync()).Phase);
        current = new();
        object second = current;
        Func<bool> liveVisit = () => ReferenceEquals(current, second);
        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.StartAsync(Identity(), true, null)).Phase);
        int disposals = rig.Backend.Pad.Disposals;

        await rig.Service.OnDeviceRemovedAsync(Pad, oldVisit);
        Assert.Equal(VirtualPadPhase.Running, rig.Service.Status.Phase);
        Assert.Equal(disposals, rig.Backend.Pad.Disposals);

        await rig.Service.OnDeviceRemovedAsync(Pad, liveVisit);
        Assert.Equal(VirtualPadPhase.PausedRemoved, rig.Service.Status.Phase);
        Assert.Equal(disposals + 1, rig.Backend.Pad.Disposals);
        await rig.Service.OnDeviceAddedAsync(Pad, oldVisit);
        Assert.False(rig.Service.Status.CanRearm);
        await rig.Service.OnDeviceAddedAsync(Pad, liveVisit);
        Assert.True(rig.Service.Status.CanRearm);
        Assert.Equal(2, rig.Backend.Attempts); // Added itself never re-arms.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hotplug_rechecks_ownership_after_waiting_for_the_service_operation(bool removal)
    {
        await using var rig = MakeRig();
        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.StartAsync(Identity(), true, null)).Phase);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDispose = new ManualResetEventSlim(false);
        rig.Backend.Pad.BeforeDispose = () =>
        {
            disposing.TrySetResult();
            if (!releaseDispose.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException("Fixture disposal not released.");
        };
        Task firstRemoval = rig.Service.OnDeviceRemovedAsync(Pad);
        Task? queued = null;
        bool stillCurrent = true;
        int ownershipReads = 0;
        bool Owns() { Interlocked.Increment(ref ownershipReads); return stillCurrent; }
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            queued = removal ? rig.Service.OnDeviceRemovedAsync(Pad, Owns) : rig.Service.OnDeviceAddedAsync(Pad, Owns);
            Assert.False(queued.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref ownershipReads));
            // Change while the callback waits for the existing gate.
            stillCurrent = false;
        }
        finally
        {
            releaseDispose.Set();
            await firstRemoval.WaitAsync(TimeSpan.FromSeconds(3));
            if (queued is not null) await queued.WaitAsync(TimeSpan.FromSeconds(3));
            rig.Backend.Pad.BeforeDispose = null;
        }
        Assert.Equal(1, ownershipReads);
        Assert.Equal(VirtualPadPhase.PausedRemoved, rig.Service.Status.Phase);
        Assert.False(rig.Service.Status.CanRearm);
        Assert.Equal(1, rig.Backend.Pad.Disposals);
        Assert.Equal(1, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Matching_reconnect_during_neutralization_is_offered_after_cleanup_only()
    {
        await using var rig = MakeRig();
        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.StartAsync(Identity(), true, null)).Phase);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        rig.Backend.Pad.BeforeDispose = () =>
        {
            disposing.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(3));
        };

        Task removal = rig.Service.OnDeviceRemovedAsync(Pad);
        Task? reconnect = null;
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            reconnect = rig.Service.OnDeviceAddedAsync(Pad);
            Assert.False(reconnect.IsCompleted);
            Assert.False(rig.Service.Status.CanRearm);
        }
        finally
        {
            release.Set();
            await removal;
            if (reconnect is not null) await reconnect;
            rig.Backend.Pad.BeforeDispose = null;
        }

        Assert.Equal(VirtualPadPhase.PausedRemoved, rig.Service.Status.Phase);
        Assert.True(rig.Service.Status.CanRearm);
        Assert.Equal(1, rig.Backend.Pad.Disposals);
        Assert.Equal(default(Xbox360Report), rig.Backend.Pad.Last.GetValueOrDefault());
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.RearmAsync()).Phase);
        Assert.Equal(2, rig.Backend.Attempts);
    }

    [Fact]
    public async Task A_second_removal_clears_only_the_matching_pending_rearm_offer()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await rig.Service.OnDeviceRemovedAsync(Pad);
        await rig.Service.OnDeviceAddedAsync(Pad);
        Assert.True(rig.Service.Status.CanRearm);

        await rig.Service.OnDeviceRemovedAsync("unrelated");
        Assert.True(rig.Service.Status.CanRearm);
        await rig.Service.OnDeviceRemovedAsync(Pad);
        Assert.False(rig.Service.Status.CanRearm);
        Assert.Equal(VirtualPadPhase.PausedRemoved, (await rig.Service.RearmAsync()).Phase);
        Assert.Equal(1, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Removal_of_another_pad_is_ignored_and_rearm_without_return_is_refused()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await rig.Service.OnDeviceRemovedAsync("{someone-else}");
        Assert.Equal(VirtualPadPhase.Running, rig.Service.Status.Phase);
        await rig.Service.OnDeviceRemovedAsync(Pad);
        var refused = await rig.Service.RearmAsync();            // pad has not come back
        Assert.Equal(VirtualPadPhase.PausedRemoved, refused.Phase);
        Assert.Equal(1, rig.Backend.Attempts);
    }

    [Fact]
    public async Task A_pad_that_vanishes_without_an_event_pauses_and_can_be_rearmed_after_it_returns()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        rig.Source.Connected = false;
        await WaitUntil(() => rig.Service.Status.Phase == VirtualPadPhase.PausedRemoved, "paused");
        Assert.Equal(1, rig.Backend.Pad.Disposals);
        rig.Source.Connected = true;
        await rig.Service.OnDeviceAddedAsync(Pad);
        Assert.True(rig.Service.Status.CanRearm);
        Assert.Equal(VirtualPadPhase.Running, (await rig.Service.RearmAsync()).Phase);
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task Rearm_is_refused_when_the_pad_is_no_longer_hidden()
    {
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await rig.Service.OnDeviceRemovedAsync(Pad);
        await rig.Service.OnDeviceAddedAsync(Pad);
        rig.Isolation.Still = false;
        var status = await rig.Service.RearmAsync();
        Assert.Equal(VirtualPadPhase.Failed, status.Phase);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(1, rig.Isolation.IsolateCalls);
    }

    // ------------------------------------------------------------ service: per-game profile selection

    [Theory]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("different-device")]
    public async Task Unavailable_replacement_source_does_not_unplug_the_working_pad(string unavailable)
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "original mapping");
        rig.Reopen = () => unavailable switch
        {
            "missing" => null,
            "unreadable" => throw new UnauthorizedAccessException(),
            _ => new Source { DeviceId = "different-device" }
        };

        var outcome = await rig.Service.OnGameStartedAsync("game-1");

        Assert.Equal(VirtualPadPhase.Running, outcome.Phase);
        Assert.Equal(PadMappingSource.DeviceMapping, outcome.MappingSource);
        Assert.Contains("kept the current mapping", outcome.Message);
        Assert.Equal(2, rig.Opens);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(0, rig.Backend.Pad.Disposals);
        Assert.Equal(Xbox360Report.A, rig.Backend.Pad.Last?.Buttons);
    }

    [Fact]
    public async Task Changing_the_game_mapping_uses_the_single_admitted_raw_source()
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        int reads = 0;
        rig.Reopen = () => ++reads == 1 ? new Source() : null;
        Assert.Equal(PadMappingSource.GameProfile, (await rig.Service.OnGameStartedAsync("game-1")).MappingSource);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "admitted replacement");
        Assert.Equal(1, reads);
        Assert.Equal(2, rig.Opens);
    }

    [Fact]
    public async Task Game_start_switches_to_its_profile_and_game_stop_falls_back_to_the_device_mapping()
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        await using var rig = MakeRig();
        await rig.Service.StartAsync(Identity(), true, null);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "device mapping");

        var inGame = await rig.Service.OnGameStartedAsync("game-1");
        Assert.Equal(PadMappingSource.GameProfile, inGame.MappingSource);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "game profile applied");

        var other = await rig.Service.OnGameStartedAsync("game-without-profile");
        Assert.Equal(PadMappingSource.DeviceMapping, other.MappingSource);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "fallback");

        await rig.Service.OnGameStartedAsync("game-1");
        var ended = await rig.Service.OnGameStoppedAsync();
        Assert.Equal(PadMappingSource.DeviceMapping, ended.MappingSource);
        Assert.Equal(1, rig.Isolation.IsolateCalls); // switching never re-hides or re-asks
        await rig.Service.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Equivalent_game_and_device_mappings_update_profile_status_without_reconnecting(bool unhidden)
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.A), out _));
        await using var rig = MakeRig();
        var started = await rig.Service.StartAsync(Identity(), !unhidden, null, allowUnhidden: unhidden);
        Assert.Equal(VirtualPadPhase.Running, started.Phase);
        Assert.Equal(PadMappingSource.DeviceMapping, started.MappingSource);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "device mapping");
        int attempts = rig.Backend.Attempts;

        var active = await rig.Service.OnGameStartedAsync("game-1");
        Assert.Equal("game-1", active.GameId);
        Assert.Equal(PadMappingSource.GameProfile, active.MappingSource);
        Assert.Contains("game profile", active.Message);
        Assert.Equal(unhidden, active.Message.Contains(VirtualPadForwardingService.UnhiddenWarning));

        var ended = await rig.Service.OnGameStoppedAsync();
        Assert.Null(ended.GameId);
        Assert.Equal(PadMappingSource.DeviceMapping, ended.MappingSource);
        Assert.Contains("controller mapping", ended.Message);
        Assert.Equal(unhidden, ended.Message.Contains(VirtualPadForwardingService.UnhiddenWarning));
        Assert.Equal(attempts, rig.Backend.Attempts);
        Assert.Equal(1, rig.Opens);
        Assert.Equal(VirtualPadPhase.Running, ended.Phase);
        Assert.Equal(Xbox360Report.A, rig.Backend.Pad.Last?.Buttons);
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task A_game_start_never_activates_forwarding_by_itself()
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        await using var rig = MakeRig();
        var status = await rig.Service.OnGameStartedAsync("game-1");
        Assert.Equal(VirtualPadPhase.Idle, status.Phase);
        Assert.Equal(0, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Start_after_game_start_uses_that_games_profile()
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.B), out _));
        await using var rig = MakeRig();
        var status = await rig.Service.StartAsync(Identity(), true, "game-1");
        Assert.Equal(PadMappingSource.GameProfile, status.MappingSource);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B);
        await rig.Service.StopAsync();
    }

    // ------------------------------------------------------------ service: the game's controller feel reaches the virtual pad

    private static readonly GamingControllerProfile SwapAToB = new()
    {
        ButtonRemap = new() { [Xbox360Report.A] = Xbox360Report.B },
    };

    [Fact]
    public async Task A_games_own_controller_settings_change_what_the_virtual_pad_receives_and_other_games_are_untouched()
    {
        await using var rig = MakeRig(feel: (game, _) => Task.FromResult<GamingControllerProfile?>(game == "game-1" ? SwapAToB : null));
        await rig.Service.StartAsync(Identity(), true, null);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "plain device mapping");

        await rig.Service.OnGameStartedAsync("game-1");
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "feel applied for game-1");

        await rig.Service.OnGameStartedAsync("game-2");
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "game-2 has no own settings");
        Assert.Equal(1, rig.Isolation.IsolateCalls);
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task Start_for_a_game_applies_its_controller_settings_from_the_first_report()
    {
        await using var rig = MakeRig(feel: (_, _) => Task.FromResult<GamingControllerProfile?>(SwapAToB));
        await rig.Service.StartAsync(Identity(), true, "game-1");
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "feel on start");
        Assert.DoesNotContain(rig.Backend.Pad.Reports.ToArray(), r => r.Buttons == Xbox360Report.A);
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task A_failing_settings_lookup_keeps_forwarding_with_the_plain_mapping()
    {
        await using var rig = MakeRig(feel: (_, _) => throw new InvalidOperationException("core offline"));
        var status = await rig.Service.StartAsync(Identity(), true, "game-1");
        Assert.Equal(VirtualPadPhase.Running, status.Phase);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "plain mapping");
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task Changing_the_games_settings_restarts_forwarding_on_the_next_game_start()
    {
        GamingControllerProfile? current = null;
        await using var rig = MakeRig(feel: (_, _) => Task.FromResult(current));
        await rig.Service.StartAsync(Identity(), true, "game-1");
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "plain");
        current = SwapAToB;
        await rig.Service.OnGameStartedAsync("game-1");
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "new settings picked up");
        await rig.Service.StopAsync();
    }

    [Fact]
    public async Task Auto_switch_uses_the_same_feel_sample_for_the_restarted_pad()
    {
        Assert.True(_gameStore.Save("game-1", Pad, MapTo(Xbox360Report.X), out _));
        var verified = new GamingControllerProfile { ButtonRemap = new() { [Xbox360Report.X] = Xbox360Report.B } };
        int lookups = 0;
        await using var rig = MakeRig(feel: (_, _) => ++lookups == 1
            ? Task.FromResult<GamingControllerProfile?>(verified)
            : throw new InvalidOperationException("fixture: Core disappeared after admission"));
        await rig.Service.StartAsync(Identity(), false, null, allowUnhidden: true);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "old mapping");

        var status = await rig.Service.OnGameStartedAsync("game-1");
        Assert.Equal(PadMappingSource.GameProfile, status.MappingSource);
        Assert.Equal(1, lookups);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "admitted feel on restarted mapping");
        Assert.Equal(2, rig.Backend.Attempts);
    }

    [Fact]
    public async Task Unknown_feel_does_not_replace_the_working_pad_even_when_raw_mapping_changes()
    {
        Assert.True(_gameStore.Save("game-2", Pad, MapTo(Xbox360Report.X), out _));
        await using var rig = MakeRig(feel: (game, _) => game == "game-2"
            ? throw new IOException("fixture: settings unavailable")
            : Task.FromResult<GamingControllerProfile?>(SwapAToB));
        await rig.Service.StartAsync(Identity(), false, "game-1", allowUnhidden: true);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "working feel");

        var status = await rig.Service.OnGameStartedAsync("game-2");
        Assert.Equal(VirtualPadPhase.Running, status.Phase);
        Assert.Equal(PadMappingSource.DeviceMapping, status.MappingSource);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(0, rig.Backend.Pad.Disposals);
        Assert.Equal(Xbox360Report.B, rig.Backend.Pad.Last?.Buttons);
        Assert.Contains("could not be verified", status.Message);
        Assert.Contains(VirtualPadForwardingService.UnhiddenWarning, status.Message);
    }

    [Fact]
    public async Task Expired_successful_feel_reply_preserves_the_working_pad_without_reopening()
    {
        Assert.True(_gameStore.Save("late-game", Pad, MapTo(Xbox360Report.X), out _));
        await using var rig = MakeRig(feel: async (_, token) =>
        {
            // Observe the real linked deadline deterministically, then return a
            // positive result despite cancellation, as a late transport might.
            var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var monitor = token.Register(() => expired.TrySetResult());
            await expired.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new GamingControllerProfile { ButtonRemap = new() { [Xbox360Report.X] = Xbox360Report.B } };
        });
        await rig.Service.StartAsync(Identity(), false, null, allowUnhidden: true);
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.A, "working device mapping");
        int opens = rig.Opens;

        var status = await rig.Service.OnGameStartedAsync("late-game");

        Assert.Equal(VirtualPadPhase.Running, status.Phase);
        Assert.Equal(PadMappingSource.DeviceMapping, status.MappingSource);
        Assert.Equal(opens, rig.Opens);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(0, rig.Backend.Pad.Disposals);
        Assert.Equal(Xbox360Report.A, rig.Backend.Pad.Last?.Buttons);
        Assert.Contains("could not be verified", status.Message);

        var restored = await rig.Service.OnGameStoppedAsync();
        Assert.Null(restored.GameId);
        Assert.Equal(PadMappingSource.DeviceMapping, restored.MappingSource);
        Assert.DoesNotContain("could not be verified", restored.Message);
        Assert.Equal(opens, rig.Opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_cancellation_of_an_ongoing_feel_read_still_propagates(bool throwIo)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = MakeRig(feel: async (_, token) =>
        {
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var monitor = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (throwIo) throw new IOException("fixture: transport closed after caller cancellation");
            return null;
        });
        await rig.Service.StartAsync(Identity(), false, null, allowUnhidden: true);
        using var owner = new CancellationTokenSource();
        var operation = rig.Service.OnGameStartedAsync("canceled-game", owner.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, rig.Backend.Attempts);
        Assert.Equal(0, rig.Backend.Pad.Disposals);
        Assert.Equal(VirtualPadPhase.Running, rig.Service.Status.Phase);
        Assert.Equal(PadMappingSource.DeviceMapping, rig.Service.Status.MappingSource);
    }

    [Fact]
    public async Task A_matching_verified_profile_clears_the_unavailable_notice_without_reconnecting()
    {
        bool fail = false;
        await using var rig = MakeRig(feel: (_, _) => fail
            ? throw new InvalidOperationException("fixture: settings unavailable")
            : Task.FromResult<GamingControllerProfile?>(SwapAToB));
        await rig.Service.StartAsync(Identity(), false, "game-1", allowUnhidden: true);
        fail = true;
        Assert.Contains("could not be verified", (await rig.Service.OnGameStartedAsync("game-2")).Message);
        fail = false;

        var status = await rig.Service.OnGameStartedAsync("game-2");
        Assert.DoesNotContain("could not be verified", status.Message);
        Assert.Equal(PadMappingSource.DeviceMapping, status.MappingSource);
        Assert.True(status.Phase == VirtualPadPhase.Running);
        Assert.Equal(1, rig.Backend.Attempts);
    }

    [Fact]
    public async Task A_failed_lookup_on_game_switch_keeps_the_running_settings_without_restarting()
    {
        bool fail = false;
        await using var rig = MakeRig(feel: (_, _) => fail ? throw new InvalidOperationException("core slow") : Task.FromResult<GamingControllerProfile?>(SwapAToB));
        await rig.Service.StartAsync(Identity(), true, "game-1");
        await WaitUntil(() => rig.Backend.Pad.Last?.Buttons == Xbox360Report.B, "feel on start");
        int created = rig.Backend.Attempts;
        fail = true;
        await rig.Service.OnGameStartedAsync("game-1");
        Assert.Equal(created, rig.Backend.Attempts);
        Assert.Equal(Xbox360Report.B, rig.Backend.Pad.Last?.Buttons);
        await rig.Service.StopAsync();
    }
}
