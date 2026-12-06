using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerAdmissionTests
{
    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(0, 2, true)]
    [InlineData(0, 3, false)]
    [InlineData(3, 1, false)]
    public async Task PublishesOnlySuccessfulStatusAndCleanExitAfterDisposal(int exitCode, int workerStatus, bool publish)
    {
        var status = (ArchiveWorkerStatus)workerStatus;
        var lease = new TestLease(await MakeOutput(status)) { Exit = _ => Task.FromResult(exitCode) };
        var result = await new ArchiveWorkerAdmission().AdmitAsync(lease.Id, lease, default);
        Assert.Equal(publish ? ArchiveWorkerAdmissionStatus.Published : ArchiveWorkerAdmissionStatus.Discarded, result.Status);
        Assert.Equal(publish ? status : (ArchiveWorkerStatus?)null, result.WorkerStatus);
        Assert.Equal(publish ? 1 : 0, result.Records.Length);
        Assert.Equal(exitCode != 0, Assert.Single(lease.StopArgs));
        Assert.False(lease.Output.CanRead);
    }

    [Fact]
    public async Task DifferentIdentityRemainsCallerOwnedAndDoesNotTouchItsStream()
    {
        var lease = new TestLease(await MakeOutput());
        var result = await new ArchiveWorkerAdmission().AdmitAsync(Guid.NewGuid(), lease, default);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Rejected, result.Status);
        Assert.Empty(lease.StopArgs);
        Assert.Equal(0, lease.OutputGets);
    }

    [Fact]
    public async Task PartialOutputStopsOnlyAdmittedLeaseWithoutWaitingForExit()
    {
        var lease = new TestLease(new MemoryStream("PRXA\x01"u8.ToArray(), writable: false))
        {
            Exit = _ => throw new InvalidOperationException("Exit should not be queried.")
        };
        var result = await new ArchiveWorkerAdmission().AdmitAsync(lease.Id, lease, default);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, result.Status);
        Assert.Empty(result.Records);
        Assert.True(Assert.Single(lease.StopArgs));
        Assert.Equal(0, lease.ExitCalls);
    }

    [Fact]
    public async Task TerminalAndEofAreNotEnoughWhileExitIsPendingAndCancellationDiscardsLateExit()
    {
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new TestLease(await MakeOutput())
        {
            Exit = _ => { waiting.SetResult(); return exit.Task; },
            Cleanup = (_, _) => { cleanupStarted.SetResult(); return Task.CompletedTask; }
        };
        var unrelated = new TestLease(await MakeOutput());
        using var owner = new CancellationTokenSource();
        var gate = new ArchiveWorkerAdmission();
        Task<ArchiveWorkerAdmissionResult> pending = gate.AdmitAsync(lease.Id, lease, owner.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(pending.IsCompleted);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Rejected, (await gate.AdmitAsync(unrelated.Id, unrelated, default)).Status);
        Assert.Empty(unrelated.StopArgs);
        owner.Cancel();
        await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(pending.IsCompleted);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Rejected, (await gate.AdmitAsync(unrelated.Id, unrelated, default)).Status);
        exit.SetResult(0);
        var rejected = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, rejected.Status);
        Assert.Empty(rejected.Records);
        Assert.True(Assert.Single(lease.StopArgs));
        Assert.Equal(ArchiveWorkerAdmissionStatus.Published, (await gate.AdmitAsync(unrelated.Id, unrelated, default)).Status);
    }

    [Fact]
    public async Task WorkDeadlineStopsLeaseEvenWithNonReturningExitWait()
    {
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new TestLease(await MakeOutput()) { Exit = _ => exit.Task };
        var gate = new ArchiveWorkerAdmission(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
        var result = await gate.AdmitAsync(lease.Id, lease, default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, result.Status);
        Assert.Empty(result.Records);
        Assert.True(Assert.Single(lease.StopArgs));
        exit.SetResult(0);
        var next = new TestLease(await MakeOutput());
        Assert.Equal(ArchiveWorkerAdmissionStatus.Rejected, (await gate.AdmitAsync(next.Id, next, default)).Status);
        Assert.Equal(0, next.OutputGets);
        Assert.Empty(next.StopArgs);
    }

    [Fact]
    public async Task CleanupDeadlineDiscardsAndPreventsFurtherAdmissionsEvenWithCleanExit()
    {
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new TestLease(await MakeOutput()) { Cleanup = (_, _) => cleanup.Task };
        var next = new TestLease(await MakeOutput());
        var gate = new ArchiveWorkerAdmission(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100));
        var result = await gate.AdmitAsync(lease.Id, lease, default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, result.Status);
        Assert.Empty(result.Records);
        Assert.False(Assert.Single(lease.StopArgs));
        cleanup.SetResult();
        Assert.Equal(ArchiveWorkerAdmissionStatus.Rejected, (await gate.AdmitAsync(next.Id, next, default)).Status);
        Assert.Empty(next.StopArgs);
        lease.Output.Dispose();
    }

    [Fact]
    public async Task Changed_cleanup_identity_discards_and_quarantines_the_gate()
    {
        Guid admitted = Guid.NewGuid();
        Guid reported = admitted;
        var lease = new TestLease(await MakeOutput())
        {
            IdentityProbe = () => reported,
            Cleanup = (_, _) =>
            {
                reported = Guid.NewGuid();
                return Task.CompletedTask;
            }
        };
        var next = new TestLease(await MakeOutput());
        var gate = new ArchiveWorkerAdmission();

        var outcome = await gate.AdmitAsync(admitted, lease, default);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, outcome.Status);
        Assert.Empty(outcome.Records);
        Assert.False(Assert.Single(lease.StopArgs));
        Assert.Equal(ArchiveWorkerAdmissionStatus.Rejected, (await gate.AdmitAsync(next.Id, next, default)).Status);
        Assert.Empty(next.StopArgs);
        Assert.Equal(0, next.OutputGets);
    }

    [Fact]
    public async Task CancellationWhileCleanupIsPendingSuppressesPreviouslyValidOutput()
    {
        using var owner = new CancellationTokenSource();
        var lease = new TestLease(await MakeOutput())
        {
            Cleanup = (_, cleanupToken) =>
            {
                owner.Cancel();
                Assert.False(cleanupToken.IsCancellationRequested);
                return Task.CompletedTask;
            }
        };
        var result = await new ArchiveWorkerAdmission().AdmitAsync(lease.Id, lease, owner.Token);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Discarded, result.Status);
        Assert.Empty(result.Records);
    }

    private static async Task<Stream> MakeOutput(ArchiveWorkerStatus status = ArchiveWorkerStatus.Complete)
    {
        using var wire = new MemoryStream();
        ArchiveWorkerText[] text = status == ArchiveWorkerStatus.Failed ? [] : [new("docs/a.txt", "a benign fixture")];
        await ArchiveWorkerProtocol.WriteAsync(wire, new(status, text), default);
        return new MemoryStream(wire.ToArray(), writable: false);
    }

    private sealed class TestLease(Stream stream) : IArchiveWorkerLease
    {
        public Guid Identity => IdentityProbe?.Invoke() ?? Id;
        internal Func<Guid>? IdentityProbe { get; init; }
        internal Guid Id { get; } = Guid.NewGuid();
        internal List<bool> StopArgs { get; } = [];
        internal int OutputGets { get; private set; }
        internal int ExitCalls { get; private set; }
        internal Func<CancellationToken, Task<int>> Exit { get; init; } = _ => Task.FromResult(0);
        internal Func<bool, CancellationToken, Task> Cleanup { get; init; } = (_, _) => Task.CompletedTask;
        public Stream Output { get { OutputGets++; return stream; } }
        public Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            ExitCalls++;
            return Exit(cancellationToken);
        }

        public async Task StopAndDisposeAsync(bool stop, CancellationToken cancellationToken)
        {
            StopArgs.Add(stop);
            await Cleanup(stop, cancellationToken);
            stream.Dispose();
        }
    }
}
