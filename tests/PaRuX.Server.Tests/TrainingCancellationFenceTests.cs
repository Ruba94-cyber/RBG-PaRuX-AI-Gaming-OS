using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingCancellationFenceTests
{
    [Fact]
    public void Owner_cancel_wins_over_late_checkpoint_read_without_requeue()
    {
        var fixture = new Job();
        Assert.Null(fixture.Cancel());
        Assert.False(TrainingLabService.TryQueueTrainingRecovery(fixture.Gate, fixture.Status, ref fixture.Claimed, "Checkpoint verified"));
        Assert.Equal("cancelled", fixture.Status.Status);
        Assert.Equal("Cancelled", fixture.Status.Stage);
    }

    [Fact]
    public void Owner_cancel_before_final_admission_starts_nothing()
    {
        var fixture = new Job();
        Assert.True(TrainingLabService.TryQueueTrainingRecovery(fixture.Gate, fixture.Status, ref fixture.Claimed, "Checkpoint verified"));
        Assert.Null(fixture.Cancel());
        Assert.False(fixture.Start());
        Assert.Equal(0, fixture.Starts);
        Assert.Null(fixture.Process);
    }

    [Fact]
    public void Cancel_after_accepted_start_observes_only_the_exact_published_process()
    {
        var fixture = new Job();
        var unrelated = new Job();
        Assert.True(fixture.Start());
        Assert.True(unrelated.Start());
        Assert.False(fixture.Start()); // an accepted launch cannot be repeated on a running entry
        Assert.Equal("running", fixture.Status.Status);
        Assert.Same(fixture.Process, fixture.Cancel());
        Assert.Equal(1, fixture.Starts);
        Assert.NotSame(unrelated.Process, fixture.Process);
        Assert.Equal("running", unrelated.Status.Status);
    }

    [Fact]
    public void Cancel_during_dispatch_cannot_observe_an_unpublished_process()
    {
        var fixture = new Job();
        Task<object?>? cancel = null;
        using var requested = new ManualResetEventSlim(false);
        Assert.True(TrainingLabService.TryStartActiveTraining(fixture.Gate, fixture.Status, CancellationToken.None,
            () =>
            {
                cancel = Task.Run(() =>
                {
                    requested.Set();
                    return fixture.Cancel();
                });
                Assert.True(requested.Wait(TimeSpan.FromSeconds(2)));
                Assert.False(cancel.IsCompleted);
                fixture.Process = new object();
            }, "Starting"));
        Assert.Same(fixture.Process, cancel!.GetAwaiter().GetResult());
        Assert.Equal("cancelled", fixture.Status.Status);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    public void Other_settled_jobs_never_regress(string status)
    {
        var fixture = new Job();
        fixture.Status.Status = status;
        Assert.False(TrainingLabService.TryQueueTrainingRecovery(fixture.Gate, fixture.Status, ref fixture.Claimed, "Checkpoint verified"));
        Assert.Null(fixture.Cancel());
        Assert.False(fixture.Start());
        Assert.Equal(status, fixture.Status.Status);
        Assert.Equal(0, fixture.Starts);
    }

    [Fact]
    public void Exactly_one_executor_claims_once_and_late_recovery_keeps_its_stage()
    {
        var fixture = new Job();
        Assert.True(fixture.Claim());
        Assert.False(fixture.Claim());
        Assert.False(TrainingLabService.TryQueueTrainingRecovery(fixture.Gate, fixture.Status, ref fixture.Claimed, "Outdated"));
        Assert.True(fixture.Start());
        Assert.False(TrainingLabService.TryQueueTrainingRecovery(fixture.Gate, fixture.Status, ref fixture.Claimed, "Outdated"));
        Assert.Equal("running", fixture.Status.Status);
        Assert.Equal("Starting", fixture.Status.Stage);
    }

    [Fact]
    public void Cleanup_for_an_outdated_process_cannot_clear_the_exact_live_reference()
    {
        var fixture = new Job();
        Assert.True(fixture.Start());
        object accepted = Assert.IsType<object>(fixture.Process);
        Assert.False(TrainingLabService.ClearExactTrainingProcess(fixture.Gate, ref fixture.Process, new object()));
        Assert.Same(accepted, fixture.Process);
        Assert.True(TrainingLabService.ClearExactTrainingProcess(fixture.Gate, ref fixture.Process, accepted));
        Assert.Null(fixture.Process);
    }

    [Fact]
    public void Unclaimed_but_running_entry_cannot_be_falsely_requeued()
    {
        var fixture = new Job();
        fixture.Status.Status = "running";
        Assert.False(fixture.Claim());
        Assert.False(TrainingLabService.TryQueueTrainingRecovery(fixture.Gate, fixture.Status, ref fixture.Claimed, "Outdated"));
        Assert.Equal("running", fixture.Status.Status);
    }

    [Fact]
    public void Execution_token_already_cancelled_prevents_process_start()
    {
        var fixture = new Job();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            TrainingLabService.TryStartActiveTraining(fixture.Gate, fixture.Status, stop.Token,
                () => fixture.Starts++, "Starting"));
        Assert.Equal(0, fixture.Starts);
        Assert.Equal("queued", fixture.Status.Status);
    }

    private sealed class Job
    {
        internal readonly object Gate = new();
        internal readonly TrainingJobStatus Status = new();
        internal object? Process;
        internal bool Claimed;
        internal int Starts;

        internal bool Claim() => TrainingLabService.TryClaimTrainingRun(Gate, Status, ref Claimed);

        internal object? Cancel()
        {
            TrainingLabService.TryCancelActiveTraining(Gate, Status, ref Process, out object? started);
            return started;
        }

        internal bool Start() => TrainingLabService.TryStartActiveTraining(Gate, Status, CancellationToken.None,
            () => { Starts++; Process = new object(); }, "Starting");
    }
}
