using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamingEagerRestoreScopeTests
{
    private static GamingUnloadedText Remembered() =>
        new("synthetic.gguf", "chat", "standard", "auto", DateTime.UnixEpoch);

    [Theory]
    [InlineData("ON", false, true, true)]
    [InlineData("on", false, true, true)]
    [InlineData("AUTO", false, true, false)]
    [InlineData("OFF", false, true, false)]
    [InlineData("unknown", false, true, false)]
    [InlineData("ON", true, true, false)]
    [InlineData("ON", false, false, false)]
    public void Only_current_automatic_always_on_recovery_can_capture_a_scope(
        string mode, bool gaming, bool hasEntry, bool expected)
    {
        using var epoch = new CancellationTokenSource();
        var action = GamingRestorePolicy.CaptureEagerRestore(epoch.Token, () => mode, () => gaming,
            () => hasEntry ? Remembered() : null);
        Assert.Equal(expected, action?.Invoke() == true);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("off")]
    [InlineData("unknown")]
    [InlineData("enter-return")]
    [InlineData("replaced-entry")]
    [InlineData("missing-entry")]
    [InlineData("current")]
    public void An_queued_recovery_cannot_inherit_changed_policy_epoch_or_unload_entry(string change)
    {
        using var desktop = new CancellationTokenSource();
        using var laterDesktop = new CancellationTokenSource();
        var entry = Remembered();
        GamingUnloadedText? observed = entry;
        string mode = "ON";
        var exact = GamingRestorePolicy.CaptureEagerRestore(desktop.Token, () => mode, () => false, () => observed);
        Assert.NotNull(exact);
        Assert.True(exact());

        switch (change)
        {
            case "auto": mode = "AUTO"; break;
            case "off": mode = "OFF"; break;
            case "unknown": mode = "invalid"; break;
            case "enter-return": desktop.Cancel(); break; // Gaming left again: current marker is still off.
            case "replaced-entry": observed = entry with { UnloadedUtc = entry.UnloadedUtc.AddTicks(1) }; break;
            case "missing-entry": observed = null; break;
        }

        Assert.Equal(change == "current", exact());
        if (change == "enter-return")
        {
            Assert.True(GamingRestorePolicy.CaptureEagerRestore(laterDesktop.Token, () => mode,
                () => false, () => observed)?.Invoke());
            Assert.False(exact()); // A later open epoch does not revive or replace this scope.
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Policy_and_retired_epoch_are_rechecked_after_the_remembered_entry_read(bool gamingEpoch)
    {
        using var desktop = new CancellationTokenSource();
        var entry = Remembered();
        string mode = "ON";
        bool changeAfterExactRead = false;
        GamingUnloadedText Reader()
        {
            if (changeAfterExactRead)
            {
                if (gamingEpoch) desktop.Cancel();
                else mode = "AUTO";
            }
            return entry;
        }
        var exact = GamingRestorePolicy.CaptureEagerRestore(desktop.Token, () => mode, () => false, Reader);
        Assert.NotNull(exact);
        changeAfterExactRead = true;
        Assert.False(exact());
    }

    [Fact]
    public void A_canceled_or_unowned_epoch_does_not_even_read_the_remembered_model()
    {
        using var desktop = new CancellationTokenSource();
        desktop.Cancel();
        foreach (var epoch in new[] { desktop.Token, CancellationToken.None })
            Assert.Null(GamingRestorePolicy.CaptureEagerRestore(epoch, () => throw new InvalidOperationException(),
                () => throw new InvalidOperationException(), () => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task A_review_retired_while_queued_for_the_real_process_gate_never_enters_start()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-eager-retired-test-");
        try
        {
            using var state = LocalAiPaths.UseStateDirForTests(temp.FullName);
            var process = new LocalAiProcessManager();
            var gate = (SemaphoreSlim)typeof(LocalAiProcessManager).GetField("_gate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(process)!;
            int reads = 0;
            bool current = true;
            bool Checked() { Interlocked.Increment(ref reads); return current; }
            long lifecycle = process.TextLifecycleVersion;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await gate.WaitAsync(timeout.Token);
            Task<LocalAiProcessManager.RuntimeResult> result;
            try
            {
                result = process.StartReviewedGamingRestoreAsync(timeout.Token, Checked);
                Assert.False(result.IsCompleted);
                Assert.Equal(0, reads);
                current = false;
            }
            finally { gate.Release(); }

            Assert.Equal(LocalAiProcessManager.SkippedEagerGamingRestore(), await result.WaitAsync(timeout.Token));
            Assert.Equal(1, reads);
            Assert.Equal(lifecycle, process.TextLifecycleVersion);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Actual_recovery_wiring_only_queues_after_job_and_epoch_reopen_and_never_races_explicit_reload()
    {
        string runtime = ReadSource("src/PaRuX.Server/LocalRuntimeService.cs");
        string orchestration = ReadSource("src/PaRuX.Server/Orchestration/Gaming/WorkloadOrchestrator.cs");
        string stop = Between(runtime, "public async Task<bool> EndGamingAsync(", "internal void ScheduleEagerRestoreAfterGaming(");
        Assert.DoesNotContain("ScheduleEagerRestoreAfterGaming", stop);
        string direct = Between(runtime, "private async Task<RuntimeResult> RunActionCoreAsync", "internal Func<bool> CorporateProbeForTests");
        Assert.Contains("ScheduleEagerRestoreAfterGaming(SetGamingStateAndCaptureEpoch(false));", direct);
        Assert.Contains("if (eagerRestoreStillOwned?.Invoke() == false) return NoEagerRestore();\n                await coordinator.StopAlternativeEnginesAsync", direct.Replace("\r\n", "\n"));
        Assert.Contains("if (eagerRestoreStillOwned?.Invoke() == false) return NoEagerRestore();\n        LocalAiProcessManager.RuntimeResult result", direct.Replace("\r\n", "\n"));
        Assert.Contains("_process.StartReviewedGamingRestoreAsync(cancellationToken, eagerRestoreStillOwned)", direct);
        string manager = ReadSource("src/PaRuX.Server/LocalAiProcessManager.cs");
        string guarded = Between(manager, "private async Task<RuntimeResult> StartTextCoreAsync(",
            "internal Func<int, CancellationToken, Task<long?>> ProcessVramMibProbe");
        Assert.Contains("await _gate.WaitAsync(ct).ConfigureAwait(false);\n        try\n        {\n            if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();", guarded.Replace("\r\n", "\n"));
        Assert.Contains("modelPathOverride = ResolveGamingReloadOverride();", guarded);
        Assert.Contains("ct.ThrowIfCancellationRequested();\n                if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();", guarded.Replace("\r\n", "\n"));


        string restore = Between(orchestration, "private async Task<bool> RestoreAiResourcesCoreAsync", "protected override async Task ExecuteAsync");
        string[] ordered = ["if (!_jobs.CanReopenAfterGaming)", "if (confirmIdle?.Invoke() == false)", "_runtime.EndGamingAsync(ct)",
            "if (!stopped)", "if (!_jobs.TryReopenAfterGaming())", "CancellationToken desktopEpoch = _runtime.SetGamingStateAndCaptureEpoch(false);",
            "if (reloadRuntime)", "_restoreRuntimeToReady(ct)", "_runtimeHealthCheck(ct)",
            "else", "_runtime.ScheduleEagerRestoreAfterGaming(desktopEpoch);"];
        int cursor = 0;
        foreach (string text in ordered)
        {
            int index = restore.IndexOf(text, cursor, StringComparison.Ordinal);
            Assert.True(index >= cursor, "Missing or out of order: " + text);
            cursor = index + text.Length;
        }
        Assert.Equal(1, restore.Split("ScheduleEagerRestoreAfterGaming", StringSplitOptions.None).Length - 1);
    }

    private static string Between(string text, string start, string end)
    {
        int begin = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int finish = text.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin);
        return text[begin..finish];
    }

    private static string ReadSource(string relative)
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
            if (File.Exists(Path.Combine(root.FullName, relative)))
                return File.ReadAllText(Path.Combine(root.FullName, relative));
        throw new FileNotFoundException(relative);
    }
}
