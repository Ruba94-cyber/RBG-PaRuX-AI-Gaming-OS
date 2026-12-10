using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeDependencyInternetAdmissionTests
{
    [Fact]
    public void Neither_initial_offline_nor_a_revoked_period_can_start_dependency_work()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("dependency-admission-fixture-");
        try
        {
            var settings = new InternetSettingsService(directory.FullName);
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings));

            settings.SetEnabled(true);
            var original = Assert.IsType<RuntimeDependencyInternetAdmission>(
                RuntimeDependencyInternetAdmission.Capture(settings));
            using var running = CancellationTokenSource.CreateLinkedTokenSource(original.Epoch);
            int launches = 0;
            Assert.Equal(1, original.Start(() => ++launches));
            settings.SetEnabled(false);
            Assert.True(running.IsCancellationRequested);
            Assert.False(original.IsCurrent);
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings));

            settings.SetEnabled(true);
            Assert.Throws<InvalidOperationException>(() => original.Start(() => ++launches));
            var fresh = Assert.IsType<RuntimeDependencyInternetAdmission>(
                RuntimeDependencyInternetAdmission.Capture(settings));
            Assert.Equal(2, fresh.Start(() => ++launches));

            using IDisposable strict = ModelNetworkPolicy.OverrideForTests(true);
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings));
            Assert.Throws<InvalidOperationException>(() => fresh.Start(() => ++launches));
            Assert.Equal(2, launches);
        }
        finally { directory.Delete(recursive: true); }
    }
    [Fact]
    public void Guided_capture_requires_the_exact_original_enabled_epoch()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("dependency-exact-epoch-fixture-");
        try
        {
            var settings = new InternetSettingsService(Path.Combine(directory.FullName, "first"));
            var other = new InternetSettingsService(Path.Combine(directory.FullName, "other"));
            settings.SetEnabled(true);
            other.SetEnabled(true);
            CancellationToken old = settings.SwitchOffToken;
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings, CancellationToken.None));
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings, other.SwitchOffToken));
            using var callerLink = CancellationTokenSource.CreateLinkedTokenSource(old);
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings, callerLink.Token));
            var exact = Assert.IsType<RuntimeDependencyInternetAdmission>(RuntimeDependencyInternetAdmission.Capture(settings, old));
            int launches = 0;
            Assert.Equal(1, exact.Start(() => ++launches));

            settings.SetEnabled(false);
            Assert.True(old.IsCancellationRequested);
            settings.SetEnabled(true);
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings, old));
            Assert.Throws<InvalidOperationException>(() => exact.Start(() => ++launches));
            CancellationToken fresh = settings.SwitchOffToken;
            var current = Assert.IsType<RuntimeDependencyInternetAdmission>(RuntimeDependencyInternetAdmission.Capture(settings, fresh));
            Assert.Equal(fresh, current.Epoch);
            using IDisposable strict = ModelNetworkPolicy.OverrideForTests(true);
            Assert.Null(RuntimeDependencyInternetAdmission.Capture(settings, fresh));
            Assert.Equal(1, launches);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("speech")]
    [InlineData("3d")]
    public async Task Guided_installer_rejects_stale_epoch_before_package_detection(string target)
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("runtime-guided-epoch-fixture-");
        string before = PaRuXDataRoot.Path;
        PaRuXDataRoot.UseForTests(directory.FullName);
        try
        {
            var settings = new InternetSettingsService(Path.Combine(directory.FullName, "fixture-state"));
            settings.SetEnabled(true);
            CancellationToken old = settings.SwitchOffToken;
            settings.SetEnabled(false);
            settings.SetEnabled(true);
            int detection = 0;
            Task<TorchHardwareProfile> InertDetection(CancellationToken _)
            {
                Interlocked.Increment(ref detection);
                return Task.FromException<TorchHardwareProfile>(new InvalidOperationException("Inert fixture: no package runtime can start."));
            }
            using var speech = new SpeechService(settings) { DetectInstallHardware = InertDetection };
            var threed = new ThreedService(settings) { DetectInstallHardware = InertDetection };
            Func<CancellationToken, CancellationToken?, Task<string>> run = target == "speech"
                ? speech.InstallEngineAsync : threed.InstallEngineAsync;

            foreach (CancellationToken incorrect in new[] { old, CancellationToken.None, new CancellationToken(canceled: true) })
            {
                // CancellationToken.None for the caller models the awkward boundary:
                // the caller's separate work token cannot prove the source grant.
                var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => run(CancellationToken.None, incorrect));
                Assert.Contains("Internet permission changed", refusal.Message);
            }
            Assert.Equal(0, Volatile.Read(ref detection));
            Assert.False(Directory.Exists(Path.Combine(directory.FullName, "ai-runtimes")));
        }
        finally
        {
            PaRuXDataRoot.UseForTests(before);
            directory.Delete(recursive: true);
        }
    }
}
