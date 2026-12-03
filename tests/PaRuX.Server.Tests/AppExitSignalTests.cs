using System.Runtime.Versioning;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppExitSignalTests
{
    [Theory]
    [InlineData(new[] { "PaRuX.exe", "--exit" }, true)]
    [InlineData(new[] { "PaRuX.exe", "--EXIT" }, true)]
    [InlineData(new[] { "PaRuX.exe", "--other", "--exit" }, true)]
    [InlineData(new[] { "PaRuX.exe" }, false)]
    [InlineData(new[] { "--exit" }, false)]            // only the executable path: no argument
    [InlineData(new[] { "PaRuX.exe", "--exit-now" }, false)]
    public void Exit_is_requested_only_by_the_exact_argument(string[] commandLine, bool expected) =>
        Assert.Equal(expected, AppExitSignal.IsExitRequest(commandLine));

    [Fact]
    public void Name_is_stable_for_the_same_folder_and_differs_between_installs()
    {
        string first = Path.Combine("FixtureTools", "PaRuX", "PaRuXData");
        string equivalent = Path.Combine("FixtureTools", "PaRuX", ".", "PaRuXData") + Path.DirectorySeparatorChar;
        string second = Path.Combine("SeparateInstall", "PaRuX", "PaRuXData");
        string name = AppExitSignal.NameFor(first);
        Assert.Equal(name, AppExitSignal.NameFor(equivalent));
        Assert.NotEqual(name, AppExitSignal.NameFor(second));
        Assert.StartsWith(@"Local\PaRuX.App.Exit.", name, StringComparison.Ordinal);
        Assert.DoesNotContain("FixtureTools", name, StringComparison.OrdinalIgnoreCase);
    }

    [WindowsFact("Requires Windows drive and directory separator semantics.")]
    public void Windows_folder_aliases_varying_in_case_and_trailing_separator_use_the_same_event_name()
    {
        string name = AppExitSignal.NameFor(@"C:\Tools\PaRuX\PaRuXData");
        Assert.Equal(name, AppExitSignal.NameFor(@"c:\tools\parux\paruxdata\"));
        Assert.NotEqual(name, AppExitSignal.NameFor(@"E:\PaRuX\PaRuXData"));
    }

    [WindowsFact("Requires native Windows session-local named events.")]
    [SupportedOSPlatform("windows")]
    public void A_listening_instance_receives_the_signal_once_and_nobody_else_does()
    {
        string name = AppExitSignal.NameFor(Path.Combine(Path.GetTempPath(), "parux-exit-" + Guid.NewGuid().ToString("N")));
        Assert.False(AppExitSignal.TrySignal(name));                             // nothing running: honest "not delivered"

        using var received = new ManualResetEventSlim();
        int calls = 0;
        using (AppExitSignal.Listen(name, () => { Interlocked.Increment(ref calls); received.Set(); }))
        {
            Assert.True(AppExitSignal.TrySignal(name));
            Assert.True(received.Wait(TimeSpan.FromSeconds(10)));
            AppExitSignal.TrySignal(name);
            Thread.Sleep(200);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        Assert.False(AppExitSignal.TrySignal(name));                             // listener gone
    }

    [Fact]
    public void Desktop_handles_the_exit_request_before_starting_anything()
    {
        string app = Read("src", "PaRuX.App", "App.xaml.cs");
        int exit = app.IndexOf("AppExitSignal.IsExitRequest(Environment.GetCommandLineArgs())", StringComparison.Ordinal);
        int mutex = app.IndexOf("new Mutex(true, mutexName", StringComparison.Ordinal);
        Assert.True(exit > 0 && mutex > exit, "The exit request must be handled before the single-instance check.");
        Assert.Contains("uiQueue.TryEnqueue(ExitApplication)", app, StringComparison.Ordinal);
    }

    private static string Read(params string[] path)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(new[] { directory!.FullName }.Concat(path).ToArray()));
    }
}
