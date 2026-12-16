using System.Diagnostics;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoutingHardwareFitMemoTests
{
    private static readonly RoutingHardwareFitMemoKey Key = new("candidate.gguf", 100, 1, true, 2, 3);

    [Fact]
    public void Expiry_is_strictly_monotonic_and_exactly_thirty_seconds()
    {
        long captured = Stopwatch.Frequency;
        long now = captured;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        HardwareFitEstimate fit = new(true, 512, 1024);
        memo.Complete(scope, Key, memo.BeginProbe(), fit);

        now = captured - 1;
        Assert.False(memo.TryGet(scope, Key, out _));

        now = captured + 30 * Stopwatch.Frequency - Math.Max(1, Stopwatch.Frequency / 100);
        Assert.True(memo.TryGet(scope, Key, out var reused));
        Assert.Same(fit, reused);

        now = captured + 30 * Stopwatch.Frequency;
        Assert.False(memo.TryGet(scope, Key, out _));
    }

    [Fact]
    public void Retired_scope_cannot_overwrite_the_post_reclaim_estimate()
    {
        var memo = new RoutingHardwareFitMemo();
        var retired = memo.Capture();
        HardwareFitEstimate low = new(false, 1024, 512);
        memo.Complete(retired, Key, memo.BeginProbe(), low);
        memo.Invalidate();

        var current = memo.Capture();
        Assert.False(memo.IsCurrent(retired));
        Assert.False(memo.TryGet(retired, Key, out _));
        Assert.False(memo.TryGet(current, Key, out _));

        HardwareFitEstimate recovered = new(true, 1024, 2048);
        memo.Complete(current, Key, memo.BeginProbe(), recovered);
        memo.Complete(retired, Key, memo.BeginProbe(), low);

        Assert.True(memo.TryGet(current, Key, out var reused));
        Assert.Same(recovered, reused);
    }

    [Fact]
    public async Task Invalidation_while_publishing_cannot_repopulate_the_new_generation()
    {
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var memo = new RoutingHardwareFitMemo(() =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                publishing.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            return Stopwatch.GetTimestamp();
        });
        var retired = memo.Capture();
        var probe = memo.BeginProbe();
        Task write = Task.Run(() => memo.Complete(retired, Key, probe, new(false, 1024, 512)));

        try
        {
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            memo.Invalidate();
        }
        finally
        {
            release.TrySetResult();
            await write;
        }

        Assert.False(memo.TryGet(memo.Capture(), Key, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_positive_cannot_overwrite_or_return_over_a_newer_negative_or_unknown(bool unknown)
    {
        long now = Stopwatch.Frequency;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        var older = memo.BeginProbe();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HardwareFitEstimate?> FinishOlder()
        {
            await release.Task;
            return memo.Complete(scope, Key, older, new(true, 512, 1024));
        }
        Task<HardwareFitEstimate?> pending = FinishOlder();
        var newer = memo.BeginProbe(); // Same clock tick, deliberately distinct observation.
        HardwareFitEstimate? expected = unknown ? null : new(false, 1024, 0);
        memo.Complete(scope, Key, newer, expected);
        release.SetResult();
        Assert.Equal(expected, await pending);
        Assert.True(memo.TryGet(scope, Key, out var cached));
        Assert.Equal(expected, cached);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(30)]
    [InlineData(45)]
    public void Overdue_or_backward_probe_cannot_gain_a_fresh_window(int seconds)
    {
        long now = Stopwatch.Frequency * 50L;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        var probe = memo.BeginProbe();
        now += Stopwatch.Frequency * seconds;
        Assert.Null(memo.Complete(scope, Key, probe, new(true, 512, 1024)));
        Assert.False(memo.TryGet(scope, Key, out _));
    }

    [Fact]
    public void Capacity_does_not_evict_a_fresh_result_that_protects_a_key_from_older_probes()
    {
        long now = Stopwatch.Frequency * 50L;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        var old = memo.BeginProbe();
        now += Stopwatch.Frequency;
        HardwareFitEstimate current = new(false, 1024, 0);
        memo.Complete(scope, Key, memo.BeginProbe(), current);
        for (int i = 0; i < 260; i++)
            memo.Complete(scope, Key with { LastWriteUtcTicks = i + 2 }, memo.BeginProbe(), current);
        Assert.Equal(256, scope.Entries.Count);
        Assert.Same(current, memo.Complete(scope, Key, old, new(true, 0, 1024)));
        now += Stopwatch.Frequency * 30L;
        Assert.Same(current, memo.Complete(scope, Key with { FileLength = 700 }, memo.BeginProbe(), current));
        Assert.Equal(1, scope.Entries.Count);
    }

    [Fact]
    public void Keys_preserve_file_runtime_stamp_and_profile_boundaries()
    {
        var memo = new RoutingHardwareFitMemo();
        var scope = memo.Capture();
        memo.Complete(scope, Key, memo.BeginProbe(), null);
        Assert.True(memo.TryGet(scope, Key, out var unavailable));
        Assert.Null(unavailable);
        foreach (var changed in new[]
        {
            Key with { NormalizedPath = "replacement.gguf" },
            Key with { FileLength = 200 },
            Key with { LastWriteUtcTicks = 10 },
            Key with { GpuDetected = false },
            Key with { RoutingInputsStamp = 20 },
            Key with { ExecutionProfileRevision = 30 }
        })
            Assert.False(memo.TryGet(scope, changed, out _));
    }
}
