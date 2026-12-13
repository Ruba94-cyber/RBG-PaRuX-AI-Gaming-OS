using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteOptionalStartupWiringTests
{
    [Fact]
    public void Optional_startup_reads_before_admission_and_rechecks_after_await()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "MainWindow.PlayniteStartup.cs"));
        int begin = source.IndexOf("internal async Task ApplyPlayniteStartupAsync", StringComparison.Ordinal);
        int end = source.IndexOf("// The TV-facing game library", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string startup = source[begin..end];
        Assert.Contains("consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)", startup, StringComparison.Ordinal);
        Assert.Contains("!App.IsShuttingDown && !_playniteConsoleHandoffActive", startup, StringComparison.Ordinal);
        Assert.Contains("!_playniteDesktopFallbackAtStartup", startup, StringComparison.Ordinal);
        Assert.Contains("!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()", startup, StringComparison.Ordinal);
        Assert.Contains("!s.Settings.LaunchAtStartup || s.Settings.Skipped || !s.Component.Detected", startup, StringComparison.Ordinal);

        int status = startup.IndexOf("await PlayniteClient.Current.GetStatusAsync()", StringComparison.Ordinal);
        int admit = startup.IndexOf("_consoleLaunchAdmission.Wait(0)", StringComparison.Ordinal);
        int current = startup.IndexOf("if (!CanDispatch()) return;", StringComparison.Ordinal);
        int launch = startup.IndexOf("await PlayniteClient.Current.LaunchAsync(null, PlayniteDisplayId())", StringComparison.Ordinal);
        int watch = startup.IndexOf("if (IsCurrent() && result.Succeeded", StringComparison.Ordinal);
        int release = startup.IndexOf("finally { _consoleLaunchAdmission.Release(); }", StringComparison.Ordinal);
        Assert.True(status >= 0 && status < admit && admit < current && current < launch && launch < watch && watch < release);
    }
}
