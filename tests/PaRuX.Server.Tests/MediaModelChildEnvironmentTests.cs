using System.Diagnostics;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaModelChildEnvironmentTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Child_has_no_inherited_hub_credentials_and_probes_or_strict_mode_use_cache_only(
        bool offline, bool statusProbe)
    {
        using IDisposable scope = ModelNetworkPolicy.OverrideForTests(offline);
        var info = new ProcessStartInfo();
        info.Environment["HF_TOKEN"] = "fixture-value";
        info.Environment["HUGGING_FACE_HUB_TOKEN"] = "fixture-value";
        info.Environment["HF_DEBUG"] = "1";
        info.Environment.Remove("HF_HUB_OFFLINE");
        info.Environment.Remove("TRANSFORMERS_OFFLINE");

        MediaModelChildEnvironment.Apply(info, statusProbe);

        Assert.False(info.Environment.ContainsKey("HF_TOKEN"));
        Assert.False(info.Environment.ContainsKey("HUGGING_FACE_HUB_TOKEN"));
        Assert.False(info.Environment.ContainsKey("HF_DEBUG"));
        Assert.Equal("1", info.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"]);
        Assert.Equal("1", info.Environment["HF_HUB_DISABLE_TELEMETRY"]);
        Assert.Equal("1", info.Environment["DO_NOT_TRACK"]);
        Assert.Equal(offline || statusProbe, info.Environment.ContainsKey("HF_HUB_OFFLINE"));
        Assert.Equal(offline || statusProbe, info.Environment.ContainsKey("TRANSFORMERS_OFFLINE"));
    }

    [Fact]
    public void Explicit_internet_epochs_bind_only_the_children_that_could_use_network()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        string temporary = Path.Combine(Path.GetTempPath(), "parux-child-internet-test-" + Guid.NewGuid().ToString("N"));
        var settings = new InternetSettingsService(temporary);
        try
        {
            var defaultScope = MediaModelChildEnvironment.Capture(settings);
            Assert.True(defaultScope.CacheOnly);
            Assert.False(defaultScope.SwitchOff.CanBeCanceled);
            settings.SetEnabled(true);
            var active = MediaModelChildEnvironment.Capture(settings);
            Assert.False(active.CacheOnly);
            Assert.True(active.SwitchOff.CanBeCanceled);
            Assert.False(active.SwitchOff.IsCancellationRequested);
            int launches = 0;
            Assert.Equal(1, settings.UseEnabledEpoch(active.SwitchOff, () => ++launches));
            Assert.True(MediaModelChildEnvironment.Capture(settings, onlyLocalProbe: true).CacheOnly);
            settings.SetEnabled(false);
            Assert.True(active.SwitchOff.IsCancellationRequested);
            Assert.True(MediaModelChildEnvironment.Capture(settings).CacheOnly);
            settings.SetEnabled(true);
            var next = MediaModelChildEnvironment.Capture(settings);
            Assert.False(next.SwitchOff.IsCancellationRequested);
            Assert.Throws<InvalidOperationException>(() => settings.UseEnabledEpoch(active.SwitchOff, () => ++launches));
            Assert.Equal(1, launches);
            Assert.Equal(2, settings.UseEnabledEpoch(next.SwitchOff, () => ++launches));
            Assert.True(active.SwitchOff.IsCancellationRequested);
            using IDisposable strict = ModelNetworkPolicy.OverrideForTests(true);
            Assert.True(MediaModelChildEnvironment.Capture(settings).CacheOnly);
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    [Theory]
    [InlineData("PARUX_DEPTH_VERIFIED:True", true)]
    [InlineData("PARUX_DEPTH_VERIFIED:False", false)]
    [InlineData("PARUX_DEPTH_VERIFIED:True\nPARUX_DEPTH_VERIFIED:False", false)]
    [InlineData("PARUX_DEPTH_VERIFIED:True\nPARUX_DEPTH_VERIFIED:True", false)]
    [InlineData("PARUX_DEPTH_CACHE:True", false)]
    public void Depth_integrity_requires_one_unambiguous_identity_observation(string stdout, bool expected) =>
        Assert.Equal(expected, ThreedService.HasVerifiedDepthStatus(stdout));

    [Theory]
    [InlineData("PARUX_DEPTH_CACHE:True", true)]
    [InlineData("PARUX_DEPTH_CACHE:False", false)]
    [InlineData("PARUX_DEPTH_CACHE:True\nPARUX_DEPTH_CACHE:False", null)]
    [InlineData("PARUX_DEPTH_CACHE:unknown", null)]
    [InlineData("", null)]
    public void Depth_cache_evidence_is_separate_from_torch_installation_and_cuda(string cacheLine, bool? expected)
    {
        string probe = "PARUX_STATUS:2.9\nPARUX_CUDA:False\n" + cacheLine;
        var result = ThreedService.ParseDependencyProbe(0, probe, "previous install failure");
        Assert.True(result.Installed);
        Assert.False(result.CudaVerified);
        Assert.Null(result.LastError);
        Assert.Equal(expected, result.DepthCacheDetected);
        result = ThreedService.ParseDependencyProbe(1, probe, "previous install failure");
        Assert.False(result.Installed);
        Assert.Null(result.DepthCacheDetected);
        Assert.Equal("previous install failure", result.LastError);
    }

    [Fact]
    public async Task Threed_runtime_install_refuses_before_work_when_internet_is_disabled()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        string temporary = Path.Combine(Path.GetTempPath(), "parux-child-internet-test-" + Guid.NewGuid().ToString("N"));
        var service = new ThreedService(new InternetSettingsService(temporary));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallEngineAsync(CancellationToken.None));
        Assert.Contains("explicitly enabled Internet", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(temporary));
    }

    [Fact]
    public async Task Speech_runtime_install_refuses_before_work_when_internet_is_disabled()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        string temporary = Path.Combine(Path.GetTempPath(), "parux-child-internet-test-" + Guid.NewGuid().ToString("N"));
        using var speech = new SpeechService(new InternetSettingsService(temporary));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => speech.InstallEngineAsync(CancellationToken.None));
        Assert.Contains("explicitly enabled Internet", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(temporary));
    }

    [LinuxOwnedMediaFact]
    public async Task Threed_generation_worker_uses_the_cache_only_environment_even_when_internet_is_on()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        string temporary = Path.Combine(Path.GetTempPath(), "parux-child-internet-test-" + Guid.NewGuid().ToString("N"));
        var settings = new InternetSettingsService(temporary);
        try
        {
            settings.SetEnabled(true);
            var service = new ThreedService(settings);
            var observation = await service.RunDepthCacheOnlyProcessAsync("/bin/sh",
                ["-c", "echo $HF_HUB_OFFLINE:$TRANSFORMERS_OFFLINE"], CancellationToken.None, TimeSpan.FromSeconds(5));
            Assert.Equal(0, observation.ExitCode);
            Assert.Equal("1:1", observation.Stdout.Trim());
            Assert.True(settings.GetEnabled());
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    [LinuxOwnedMediaFact]
    public async Task Threed_cache_only_runner_preserves_argument_boundaries_and_utf8_data()
    {
        string temporary = Path.Combine(Path.GetTempPath(), "depth-argv-fixture-" + Guid.NewGuid().ToString("N"));
        var service = new ThreedService(new InternetSettingsService(temporary));
        string[] values = ["fixture with spaces/immagine.png", "a quoted \"nome\"", "più alto", "-unchanged"];
        string[] args = ["-c", "printf '%s\\n' \"$@\"", "fixture", .. values];
        var observation = await service.RunDepthCacheOnlyProcessAsync(
            "/bin/sh", args, CancellationToken.None, TimeSpan.FromSeconds(5));
        Assert.Equal(0, observation.ExitCode);
        Assert.Equal(values, observation.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.False(Directory.Exists(temporary));
    }

    [LinuxOwnedMediaFact]
    public async Task Threed_worker_deadline_is_not_reported_as_gaming_or_caller_cancellation()
    {
        string temporary = Path.Combine(Path.GetTempPath(), "parux-3d-deadline-test-" + Guid.NewGuid().ToString("N"));
        var service = new ThreedService(new InternetSettingsService(temporary));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => service.RunCapturedAsync(
            "/bin/sleep", ["30"], CancellationToken.None, TimeSpan.FromMilliseconds(100), onlyLocalProbe: true));
        Assert.Contains("did not finish in time", error.Message);
    }

    [LinuxOwnedMediaFact]
    public async Task Threed_worker_observes_caller_cancellation_as_cancellation()
    {
        string temporary = Path.Combine(Path.GetTempPath(), "parux-3d-cancel-test-" + Guid.NewGuid().ToString("N"));
        var service = new ThreedService(new InternetSettingsService(temporary));
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunCapturedAsync(
            "/bin/sleep", ["30"], caller.Token, TimeSpan.FromSeconds(10), onlyLocalProbe: true));
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    [Fact]
    public void One_shot_speech_values_preserve_exact_argument_boundaries()
    {
        string[] arguments = ["-I", "-X", "utf8", "runner with spaces.py", "transcribe",
            "input audio.wav", "lingua \"preferita\""];
        var info = SpeechService.CreateSpeechStartInfo("managed-python.exe", arguments, "fixture-work");
        Assert.Empty(info.Arguments);
        Assert.Equal(arguments, info.ArgumentList);
        Assert.False(info.UseShellExecute);
        Assert.Equal("utf-8", info.StandardOutputEncoding!.WebName);
    }

    [LinuxOwnedMediaFact]
    public async Task An_explicit_cache_only_speech_worker_is_offline_and_survives_switch_off()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("offline-asr-fixture-");
        try
        {
            var internet = new InternetSettingsService(directory.FullName);
            internet.SetEnabled(true);
            using var worker = new SpeechWarmWorker("transcribe", "unused", "unused",
                startInfoForTests: () =>
                {
                    var info = new ProcessStartInfo("/bin/sh")
                    {
                        UseShellExecute = false, RedirectStandardInput = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    info.ArgumentList.Add("-c");
                    info.ArgumentList.Add("""
                        printf '%s\n' '{"ready":true}';
                        while IFS= read -r line; do
                          printf '{"ok":true,"text":"%s:%s"}\n' "$HF_HUB_OFFLINE" "$TRANSFORMERS_OFFLINE";
                        done
                        """);
                    return info;
                }, internet: internet, cacheOnlyInference: true);

            var first = await worker.ExecuteAsync(new { }, CancellationToken.None, TimeSpan.FromSeconds(4));
            Assert.Equal("1:1", first.GetProperty("text").GetString());
            int? pid = worker.ChildProcessId;
            Assert.NotNull(pid);
            internet.SetEnabled(false);
            var second = await worker.ExecuteAsync(new { }, CancellationToken.None, TimeSpan.FromSeconds(4));
            Assert.Equal("1:1", second.GetProperty("text").GetString());
            Assert.Equal(pid, worker.ChildProcessId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [LinuxOwnedMediaFact]
    public async Task Revocation_stops_only_the_exact_network_admitted_child()
    {
        using IDisposable policy = ModelNetworkPolicy.OverrideForTests(false);
        string temporary = Path.Combine(Path.GetTempPath(), "parux-child-internet-test-" + Guid.NewGuid().ToString("N"));
        var settings = new InternetSettingsService(temporary);
        using var waiting = CreateSleeper();
        using var cacheOnly = CreateSleeper();
        try
        {
            settings.SetEnabled(true);
            var active = MediaModelChildEnvironment.Capture(settings);
            settings.UseEnabledEpoch(active.SwitchOff, () =>
            {
                Assert.True(waiting.Start());
                MediaModelProcessRevocation.Attach(waiting, active.SwitchOff);
                return true;
            });
            Assert.True(cacheOnly.Start());
            settings.SetEnabled(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await waiting.WaitForExitAsync(timeout.Token);
            Assert.True(MediaModelProcessRevocation.IsRevoked(waiting));
            Assert.Throws<InvalidOperationException>(() => MediaModelProcessRevocation.ThrowIfRevoked(waiting));
            Assert.False(cacheOnly.HasExited);
            Assert.False(MediaModelProcessRevocation.IsRevoked(cacheOnly));
        }
        finally
        {
            Stop(waiting);
            Stop(cacheOnly);
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }

        static Process CreateSleeper()
        {
            var info = new ProcessStartInfo("/bin/sleep") { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("30");
            return new Process { StartInfo = info, EnableRaisingEvents = true };
        }

        static void Stop(Process child)
        {
            MediaModelProcessRevocation.StopListening(child);
            try
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.WaitForExit(2000);
            }
            catch (InvalidOperationException) { }
        }
    }

    [Fact]
    public void Child_privacy_does_not_override_an_existing_offline_setting()
    {
        using IDisposable scope = ModelNetworkPolicy.OverrideForTests(false);
        var info = new ProcessStartInfo();
        info.Environment["HF_HUB_OFFLINE"] = "1";

        MediaModelChildEnvironment.Apply(info);

        Assert.Equal("1", info.Environment["HF_HUB_OFFLINE"]);
    }
}

internal sealed class LinuxOwnedMediaFactAttribute : FactAttribute
{
    public LinuxOwnedMediaFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sleep"))
            Skip = "The isolated Linux process fixture requires /bin/sleep; native Windows child validation is separate.";
    }
}
