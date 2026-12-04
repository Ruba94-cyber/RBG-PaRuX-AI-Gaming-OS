using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaExecutionCoordinatorOwnershipTests
{
    [Fact]
    public async Task Only_the_issued_writer_can_authorize_or_release_a_transition()
    {
        var coordinator = new MediaExecutionCoordinator();
        using var owner = await coordinator.AcquireAsync("text-transition:standard", default);
        // Same label is diagnostic only; it is not proof of issuance.
        using var unissued = new MediaExecutionCoordinator.Lease(coordinator, owner.Name, MediaExecutionCoordinator.LeaseKind.Media);
        Assert.True(coordinator.IsCurrentMediaWriter(owner, "text-"));
        Assert.False(coordinator.IsCurrentMediaWriter(unissued, "text-"));
        unissued.Dispose();
        Assert.Equal("text-transition:standard", coordinator.Snapshot().ActiveOwner);
        Assert.True(coordinator.IsCurrentMediaWriter(owner, "text-"));
        Assert.False(coordinator.IsCurrentMediaWriter(owner, "media-"));

        owner.Dispose();
        Assert.True(coordinator.TryAcquireMaintenance(owner.Name, out var replacement));
        using (replacement)
        {
            Assert.False(coordinator.IsCurrentMediaWriter(owner, "text-"));
            Assert.True(coordinator.IsCurrentMediaWriter(replacement, "text-"));
        }
        Assert.Null(coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task Disposing_an_unissued_same_label_writer_keeps_queued_readers_waiting()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var coordinator = new MediaExecutionCoordinator();
        using var writer = await coordinator.AcquireAsync("text-transition:standard", timeout.Token);
        using var unissued = new MediaExecutionCoordinator.Lease(coordinator, writer.Name, MediaExecutionCoordinator.LeaseKind.Media);
        unissued.Dispose();

        var waiting = coordinator.AcquireTextAsync("chat", timeout.Token);
        try { Assert.False(waiting.IsCompleted); }
        finally
        {
            writer.Dispose();
            using var reader = await waiting;
        }
    }

    [Fact]
    public async Task Pre_cancelled_writer_does_not_suspend_its_context_reader()
    {
        var coordinator = new MediaExecutionCoordinator();
        using var scope = MediaExecutionCoordinator.EnterContextScope();
        using var reader = await coordinator.AcquireTextAsync("chat", default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var refused = await coordinator.AcquireAsync("text-transition:standard", new CancellationToken(true));
        });
        var after = coordinator.Snapshot();
        Assert.Equal(1, after.ActiveTextReaders);
        Assert.Equal(0, after.Waiting);
        Assert.Null(after.ActiveOwner);
    }

    [Fact]
    public async Task Pre_cancelled_reader_and_availability_wait_do_not_succeed_on_idle_gpu()
    {
        var coordinator = new MediaExecutionCoordinator();
        var stopped = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var refused = await coordinator.AcquireTextAsync("chat", stopped);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.WaitForMediaAvailabilityAsync(stopped));

        Assert.Equal(0, coordinator.Snapshot().ActiveTextReaders);
        Assert.Null(coordinator.Snapshot().ActiveOwner);
    }
}
