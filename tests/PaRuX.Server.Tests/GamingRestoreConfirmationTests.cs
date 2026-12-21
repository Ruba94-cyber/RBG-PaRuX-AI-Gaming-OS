using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Providers;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamingRestoreConfirmationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_stop_prevents_restore_and_an_explicit_confirmed_retry_recovers(bool restoreOnExit)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-gaming-restore-confirm-");
        try
        {
            using var stateScope = LocalAiPaths.UseStateDirForTests(temp.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.GameMarkerFile)!);
            string marker = LocalAiPaths.GameMarkerFile;
            File.WriteAllText(marker, "{}");
            var profiles = new GamingProfileStore(Path.Combine(temp.FullName, "profiles.json"));
            var profile = new GamingProfileDto
            {
                Name = "Restore fixture", SessionType = "local", LauncherProvider = "none",
                InputProvider = "inert", QuickResumePolicy = "off", RestoreAiOnExit = restoreOnExit
            };
            profiles.Save(profile);
            GamingSessionRecord.Save(new GamingSessionRecord(profile.Id, "manual-game", "inert", "none", DateTime.UtcNow));
            var process = new LocalAiProcessManager();
            using var gpu = process.OverrideVramMibForTests(0);
            var runtime = new LocalRuntimeService(new FixtureHost(), process, new ExternalTextProviderService());
            runtime.SetGamingState(true);
            var resumable = new RecordingResumable();
            int checks = 0, reloads = 0, endAttempts = 0;
            using var orchestrator = new WorkloadOrchestrator(
                runtime, process, new MediaJobService(null!), new SpeechService(runtime), profiles,
                inputProviders: new IInputProvider[] { new InertInput() }, launcherProviders: new[] { new NoneLauncherProvider() },
                runtimeHealthCheck: _ => { checks++; return Task.FromResult(true); },
                restoreRuntimeToReady: _ => { reloads++; return Task.CompletedTask; },
                resumables: new[] { resumable })
            {
                EndGamingForTests = _ =>
                {
                    // Simulate an earlier marker removal without child shutdown confirmation.
                    File.Delete(marker);
                    return Task.FromResult(++endAttempts > 1);
                }
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            orchestrator.ReconcileWithPersistedRuntimeState();
            Assert.Equal("GamingLocal", orchestrator.CurrentState);

            Assert.False(await orchestrator.ExitGamingSessionAutomaticallyAsync(deadline.Token));
            Assert.Equal(1, endAttempts);
            Assert.Equal("Error", orchestrator.CurrentState);
            Assert.Contains("did not confirm it stopped", orchestrator.GetStatus().Message, StringComparison.Ordinal);
            Assert.Equal(0, reloads);
            Assert.Equal(0, checks);
            Assert.Equal(0, resumable.Calls);
            Assert.True(runtime.GamingCancellationToken.IsCancellationRequested);
            Assert.False(File.Exists(marker));
            Assert.NotNull(GamingSessionRecord.Load());

            Assert.True(await orchestrator.ExitGamingSessionAsync(deadline.Token));
            Assert.Equal(2, endAttempts);
            Assert.Equal("AiReady", orchestrator.CurrentState);
            Assert.DoesNotContain("Failed to restore AI", orchestrator.GetStatus().Message, StringComparison.Ordinal);
            Assert.Equal(1, reloads);
            Assert.Equal(1, checks);
            Assert.Equal(restoreOnExit ? 1 : 0, resumable.Calls);
            Assert.False(runtime.GamingCancellationToken.IsCancellationRequested);
            Assert.Null(GamingSessionRecord.Load());
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Watcher_retries_only_the_exact_released_playnite_session(
        bool playniteSession, bool stopConfirmed, bool manualReturn)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-playnite-ai-retry-");
        try
        {
            using var stateScope = LocalAiPaths.UseStateDirForTests(temp.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.GameMarkerFile)!);
            File.WriteAllText(LocalAiPaths.GameMarkerFile, "{}");
            var profiles = new GamingProfileStore(Path.Combine(temp.FullName, "profiles.json"));
            var profile = new GamingProfileDto
            {
                Name = "Retry fixture", SessionType = "local", LauncherProvider = "recording",
                InputProvider = "recording", QuickResumePolicy = "off", RestoreAiOnExit = false
            };
            profiles.Save(profile);
            var provider = new RecordingProvider(stopConfirmed);
            string trigger = playniteSession ? WorkloadOrchestrator.PlayniteGameTrigger : "manual-game";
            GamingSessionRecord.Save(new GamingSessionRecord(profile.Id, trigger, provider.Id, provider.Id, DateTime.UtcNow));
            var process = new LocalAiProcessManager();
            using var gpu = process.OverrideVramMibForTests(0);
            var runtime = new LocalRuntimeService(new FixtureHost(), process, new ExternalTextProviderService());
            runtime.SetGamingState(true);
            int attempts = 0;
            using var orchestrator = new WorkloadOrchestrator(
                runtime, process, new MediaJobService(null!), new SpeechService(runtime), profiles,
                inputProviders: new IInputProvider[] { provider }, launcherProviders: new IGameLauncherProvider[] { provider },
                runtimeHealthCheck: _ => Task.FromResult(true),
                restoreRuntimeToReady: _ => Task.CompletedTask)
            {
                EndGamingForTests = _ =>
                {
                    bool confirmed = ++attempts > 1;
                    if (confirmed) File.Delete(LocalAiPaths.GameMarkerFile);
                    return Task.FromResult(confirmed);
                }
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            CancellationToken ct = deadline.Token;
            orchestrator.ReconcileWithPersistedRuntimeState();
            long version = (playniteSession
                ? orchestrator.ActivePlayniteGameSessionVersion : orchestrator.ActiveManualGameSessionVersion)!.Value;
            if (!playniteSession)
            {
                Assert.False(await orchestrator.ExitPlayniteGameSessionAsync(version, ct));
                Assert.Equal("GamingLocal", orchestrator.CurrentState);
                Assert.Equal((0, 0), (provider.InputStops, provider.LauncherStops));
            }

            Assert.False(playniteSession
                ? await orchestrator.ExitPlayniteGameSessionAsync(version, ct)
                : await orchestrator.ExitManualGameSessionAfterProcessExitAsync(version, ct));
            Assert.Equal("Error", orchestrator.CurrentState);
            Assert.Equal(stopConfirmed ? 1 : 0, attempts);
            Assert.Equal((1, 1), (provider.InputStops, provider.LauncherStops));
            Assert.NotNull(GamingSessionRecord.Load());

            Assert.False(await orchestrator.ExitPlayniteGameSessionAsync(version + 1, ct));
            if (manualReturn)
                Assert.True(await orchestrator.ExitGamingSessionAsync(ct));

            bool watcherRecovered = await orchestrator.ExitPlayniteGameSessionAsync(version, ct);
            Assert.Equal(playniteSession && stopConfirmed && !manualReturn, watcherRecovered);
            Assert.Equal(stopConfirmed ? (playniteSession ? 2 : 1) : 0, attempts);
            Assert.Equal(manualReturn ? (2, 2) : (1, 1), (provider.InputStops, provider.LauncherStops));
            Assert.Equal(watcherRecovered || manualReturn ? "AiReady" : "Error", orchestrator.CurrentState);
            if (watcherRecovered || manualReturn) Assert.Null(GamingSessionRecord.Load());
            else Assert.NotNull(GamingSessionRecord.Load());

            Assert.False(await orchestrator.ExitPlayniteGameSessionAsync(version, ct));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("unknown")]
    [InlineData("idle")]
    [InlineData("manual")]
    [InlineData("prior-stop-removed-marker")]
    public async Task Fresh_owned_restore_veto_runs_after_provider_stop_and_before_game_stop(string late)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-playnite-fresh-return-");
        try
        {
            using var stateScope = LocalAiPaths.UseStateDirForTests(temp.FullName);
            string marker = LocalAiPaths.GameMarkerFile;
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, "{}");
            var profiles = new GamingProfileStore(Path.Combine(temp.FullName, "profiles.json"));
            var profile = new GamingProfileDto
            {
                Name = "Fresh return fixture", SessionType = "local", LauncherProvider = "recording",
                InputProvider = "recording", QuickResumePolicy = "off", RestoreAiOnExit = false
            };
            profiles.Save(profile);
            var provider = new RecordingProvider(true);
            bool manual = late == "manual";
            string trigger = manual ? "manual-game" : WorkloadOrchestrator.PlayniteGameTrigger;
            GamingSessionRecord.Save(new GamingSessionRecord(profile.Id, trigger, provider.Id, provider.Id, DateTime.UtcNow));
            var process = new LocalAiProcessManager();
            using var gpu = process.OverrideVramMibForTests(0);
            var runtime = new LocalRuntimeService(new FixtureHost(), process, new ExternalTextProviderService());
            runtime.SetGamingState(true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            int probes = 0, ends = 0;
            bool? idle = true;
            provider.BeforeLauncherStopFinishes = async () =>
            {
                // Yield beyond the initial exit observation. The synthetic
                // process observer can change while the provider stop waits.
                await Task.Yield();
                idle = late switch { "candidate" => false, "unknown" => null, _ => true };
            };
            using var orchestrator = new WorkloadOrchestrator(
                runtime, process, new MediaJobService(null!), new SpeechService(runtime), profiles,
                inputProviders: new IInputProvider[] { provider }, launcherProviders: new IGameLauncherProvider[] { provider },
                runtimeHealthCheck: _ => Task.FromResult(true),
                restoreRuntimeToReady: _ => Task.CompletedTask)
            {
                EndGamingForTests = _ =>
                {
                    ends++;
                    File.Delete(marker);
                    // This scenario removes the marker but refuses its first stop acknowledgement.
                    return Task.FromResult(late != "prior-stop-removed-marker" || ends > 1);
                }
            };
            orchestrator.ReconcileWithPersistedRuntimeState();
            long version = (manual ? orchestrator.ActiveManualGameSessionVersion : orchestrator.ActivePlayniteGameSessionVersion)!.Value;
            bool ConfirmIdle()
            {
                probes++;
                Assert.Equal((1, 1), (provider.InputStops, provider.LauncherStops));
                return idle == true;
            }

            var result = await orchestrator.ExitPlayniteGameSessionWithFreshIdleAsync(version, ConfirmIdle, deadline.Token);
            if (manual)
            {
                Assert.Equal(PlayniteRestoreOutcome.Failed, result);
                Assert.Equal((0, 0), (provider.InputStops, provider.LauncherStops));
                Assert.Equal(0, probes);
                Assert.True(await orchestrator.ExitManualGameSessionAfterProcessExitAsync(version, deadline.Token));
                Assert.Equal(0, probes);
                Assert.Equal(1, ends);
                return;
            }

            if (late == "prior-stop-removed-marker")
            {
                Assert.Equal(PlayniteRestoreOutcome.Failed, result);
                Assert.Equal(1, ends);
                Assert.Equal("Error", orchestrator.CurrentState);
                Assert.False(File.Exists(marker));
                idle = false;
                Assert.Equal(PlayniteRestoreOutcome.Deferred,
                    await orchestrator.ExitPlayniteGameSessionWithFreshIdleAsync(version, ConfirmIdle, deadline.Token));
                Assert.Equal("Error", orchestrator.CurrentState);
                Assert.True(orchestrator.HasDeferredPlayniteRestore(version));
                Assert.Equal(1, ends);
                Assert.Equal((1, 1), (provider.InputStops, provider.LauncherStops));
                idle = true;
                Assert.Equal(PlayniteRestoreOutcome.Restored,
                    await orchestrator.ExitPlayniteGameSessionWithFreshIdleAsync(version, ConfirmIdle, deadline.Token));
                Assert.Equal(2, ends);
                Assert.Equal(3, probes);
                Assert.Equal((1, 1), (provider.InputStops, provider.LauncherStops));
                return;
            }

            Assert.Equal(1, probes);
            if (late == "idle")
            {
                Assert.Equal(PlayniteRestoreOutcome.Restored, result);
                Assert.Equal(1, ends);
                Assert.Equal("AiReady", orchestrator.CurrentState);
                return;
            }

            Assert.Equal(PlayniteRestoreOutcome.Deferred, result);
            Assert.Equal(0, ends);
            Assert.True(File.Exists(marker));
            Assert.True(runtime.GamingCancellationToken.IsCancellationRequested);
            Assert.NotNull(GamingSessionRecord.Load());
            Assert.Null(orchestrator.ActivePlayniteGameSessionVersion);
            Assert.True(orchestrator.HasDeferredPlayniteRestore(version));
            Assert.Equal(PlayniteRestoreOutcome.Failed,
                await orchestrator.ExitPlayniteGameSessionWithFreshIdleAsync(version + 1, ConfirmIdle, deadline.Token));
            Assert.Equal(1, probes);
            idle = true;
            Assert.Equal(PlayniteRestoreOutcome.Restored,
                await orchestrator.ExitPlayniteGameSessionWithFreshIdleAsync(version, ConfirmIdle, deadline.Token));
            Assert.Equal((1, 1), (provider.InputStops, provider.LauncherStops));
            Assert.Equal(2, probes);
            Assert.Equal(1, ends);
            Assert.Equal("AiReady", orchestrator.CurrentState);
            Assert.Null(GamingSessionRecord.Load());
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class RecordingProvider(bool confirmLauncherStop) : IInputProvider, IGameLauncherProvider
    {
        public string Id => "recording";
        public string Name => "Recording";
        public bool IsInstalled => true;
        public string? ExecutablePath => null;
        public int InputStops { get; private set; }
        public int LauncherStops { get; private set; }
        internal Func<Task>? BeforeLauncherStopFinishes { get; set; }
        public Task<bool> StartAsync(GamingProfileDto profile, CancellationToken ct) =>
            throw new InvalidOperationException("The fixture never starts input.");
        public Task<bool> LaunchAsync(GamingProfileDto profile, CancellationToken ct) =>
            throw new InvalidOperationException("The fixture never launches games.");
        Task<bool> IInputProvider.StopAsync(GamingProfileDto profile, CancellationToken ct)
        {
            InputStops++;
            return Task.FromResult(true);
        }
        async Task<bool> IGameLauncherProvider.StopAsync(GamingProfileDto profile, CancellationToken ct)
        {
            LauncherStops++;
            if (BeforeLauncherStopFinishes is { } before) await before();
            return confirmLauncherStop;
        }
    }

    private sealed class InertInput : IInputProvider
    {
        public string Id => "inert";
        public string Name => "Inert";
        public bool IsInstalled => true;
        public string? ExecutablePath => null;
        public Task<bool> StartAsync(GamingProfileDto profile, CancellationToken ct) =>
            throw new InvalidOperationException("This fixture never starts Gaming.");
        public Task<bool> StopAsync(GamingProfileDto profile, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class RecordingResumable : IGamingResumable
    {
        public int Calls { get; private set; }
        public Task<int> ResumeGamingPausedAsync(CancellationToken ct) => Task.FromResult(++Calls);
    }

    private sealed class FixtureHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "RestoreConfirmationFixture";
        public string ApplicationName { get; set; } = nameof(GamingRestoreConfirmationTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
