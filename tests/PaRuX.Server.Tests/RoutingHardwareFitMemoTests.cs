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
        memo.Store(scope, Key, fit);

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
        memo.Store(retired, Key, low);
        memo.Invalidate();

        var current = memo.Capture();
        Assert.False(memo.IsCurrent(retired));
        Assert.False(memo.TryGet(retired, Key, out _));
        Assert.False(memo.TryGet(current, Key, out _));

        HardwareFitEstimate recovered = new(true, 1024, 2048);
        memo.Store(current, Key, recovered);
        memo.Store(retired, Key, low);

        Assert.True(memo.TryGet(current, Key, out var reused));
        Assert.Same(recovered, reused);
    }

    [Fact]
    public async Task Invalidation_while_publishing_cannot_repopulate_the_new_generation()
    {
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var memo = new RoutingHardwareFitMemo(() =>
        {
            publishing.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Stopwatch.GetTimestamp();
        });
        var retired = memo.Capture();
        Task write = Task.Run(() => memo.Store(retired, Key, new(false, 1024, 512)));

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

    [Fact]
    public void Keys_preserve_file_runtime_stamp_and_profile_boundaries()
    {
        var memo = new RoutingHardwareFitMemo();
        var scope = memo.Capture();
        memo.Store(scope, Key, null);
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
