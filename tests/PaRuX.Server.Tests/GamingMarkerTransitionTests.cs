using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamingMarkerTransitionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_guard_cannot_observe_a_missing_marker_until_both_existing_stops_confirm(bool confirmed)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-gaming-marker-test-");
        try
        {
            string marker = Path.Combine(temp.FullName, "game-active.json");
            var transition = new GamingMarkerTransition();
            Assert.True(transition.Enter(() => File.WriteAllText(marker, "{}"), () => true, default));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var allowStop = new ManualResetEventSlim(false);
            Task<GamingMarkerTransition.ReleaseResult> operation = Task.Run(() =>
                transition.TryLeave(marker, () =>
                {
                    Assert.True(File.Exists(marker));
                    checking.SetResult();
                    allowStop.Wait(timeout.Token);
                    return confirmed;
                }, timeout.Token));
            try
            {
                await checking.Task.WaitAsync(timeout.Token);
                Assert.True(File.Exists(marker));
                Assert.False(operation.IsCompleted);
            }
            finally { allowStop.Set(); }
            Assert.Equal(confirmed ? GamingMarkerTransition.ReleaseResult.Released :
                GamingMarkerTransition.ReleaseResult.StopUnconfirmed, await operation.WaitAsync(timeout.Token));
            Assert.Equal(!confirmed, File.Exists(marker));
            if (!confirmed)
            {
                Assert.Equal(GamingMarkerTransition.ReleaseResult.Released, transition.TryLeave(marker, () => true, default));
                Assert.False(File.Exists(marker));
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_new_GameStart_retires_a_blocked_GameStop_even_when_observed_file_metadata_is_identical()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-gaming-marker-test-");
        try
        {
            string marker = Path.Combine(temp.FullName, "game-active.json");
            var transition = new GamingMarkerTransition();
            var stamp = new GamingMarkerTransition.MarkerStamp(2, DateTime.UnixEpoch, DateTime.UnixEpoch);
            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var release = new ManualResetEventSlim(false);
            Assert.True(transition.Enter(() => File.WriteAllText(marker, "{}"), () => true, default));
            int removals = 0;
            Task<GamingMarkerTransition.ReleaseResult> pending = Task.Run(() =>
                transition.TryLeave(() => stamp, () => removals++, () =>
                {
                    checking.SetResult();
                    release.Wait(deadline.Token);
                    return true;
                }, deadline.Token));
            try
            {
                await checking.Task.WaitAsync(deadline.Token);
                // Admission of the new start does not wait on the old native stop.
                Assert.True(transition.Enter(() => File.WriteAllText(marker, "{ }"), () => true, default));
            }
            finally { release.Set(); }

            Assert.Equal(GamingMarkerTransition.ReleaseResult.MarkerChanged, await pending.WaitAsync(deadline.Token));
            Assert.Equal("{ }", File.ReadAllText(marker));
            Assert.Equal(0, removals);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("disappeared")]
    [InlineData("unreadable")]
    [InlineData("remove-denied")]
    [InlineData("still-present")]
    [InlineData("canceled")]
    [InlineData("legacy-absent")]
    public void Delayed_or_unconfirmed_release_cannot_manufacture_reopen_evidence(string scenario)
    {
        using var caller = new CancellationTokenSource();
        var original = new GamingMarkerTransition.MarkerStamp(17, DateTime.UnixEpoch, DateTime.UnixEpoch);
        GamingMarkerTransition.MarkerStamp? held = scenario == "legacy-absent" ? null : original;
        bool stopped = false;
        int removals = 0;
        var transition = new GamingMarkerTransition();

        GamingMarkerTransition.MarkerStamp? Observe()
        {
            if (stopped && scenario == "unreadable") throw new UnauthorizedAccessException();
            return held;
        }
        void Remove()
        {
            removals++;
            if (scenario == "remove-denied") throw new UnauthorizedAccessException();
            if (scenario != "still-present") held = null;
        }
        bool Stop()
        {
            stopped = true;
            if (scenario == "changed") held = original with { Bytes = 18 };
            if (scenario == "disappeared") held = null;
            if (scenario == "canceled") caller.Cancel();
            return true;
        }

        if (scenario == "canceled") Assert.ThrowsAny<OperationCanceledException>(() =>
            transition.TryLeave(Observe, Remove, Stop, caller.Token));
        else Assert.Equal(scenario switch
        {
            "legacy-absent" => GamingMarkerTransition.ReleaseResult.Released,
            "changed" or "disappeared" => GamingMarkerTransition.ReleaseResult.MarkerChanged,
            _ => GamingMarkerTransition.ReleaseResult.MarkerUnconfirmed
        }, transition.TryLeave(Observe, Remove, Stop, caller.Token));
        Assert.True(stopped);
        Assert.Equal(scenario is "remove-denied" or "still-present" ? 1 : 0, removals);
    }

    [Fact]
    public void Existing_runtime_uses_only_its_existing_targeted_stop_inside_marker_admission()
    {
        const string relative = "src/PaRuX.Server/LocalAiProcessManager.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("case \"GameStart\":", StringComparison.Ordinal);
        int end = source.IndexOf("default:", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string branches = source[begin..end];
        Assert.Contains("GamingMarker.Enter", branches);
        Assert.Contains("}, StopAll, ct)", branches);
        Assert.Contains("GamingMarker.TryLeave(LocalAiPaths.GameMarkerFile, StopAll, ct)", branches);
        Assert.DoesNotContain("TryDelete(LocalAiPaths.GameMarkerFile)", branches);
    }
}
