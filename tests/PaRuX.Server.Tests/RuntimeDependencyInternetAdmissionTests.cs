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
}
