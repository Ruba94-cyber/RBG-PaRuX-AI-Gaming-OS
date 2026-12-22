using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComfyTextRestoreRetirementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_withdrawn_owner_may_finish_disposing_before_its_cancellation(bool schedulingSuccessor)
    {
        var completed = new CancellationTokenSource();
        // Equivalent to the previous task disposing between the exchange and
        // Cancel: no caller should observe a failure or lose its exact successor.
        completed.Dispose();
        using var next = new CancellationTokenSource();
        CancellationTokenSource? pending = completed;
        ComfyWorkflowRunner.ReplacePendingTextRestore(ref pending, schedulingSuccessor ? next : null);
        Assert.Same(schedulingSuccessor ? next : null, pending);
        Assert.False(next.IsCancellationRequested);
    }

    [Fact]
    public void A_live_old_owner_is_cancelled_without_cancelling_the_exact_new_owner()
    {
        using var old = new CancellationTokenSource();
        using var next = new CancellationTokenSource();
        int oldCancels = 0;
        using var registration = old.Token.Register(() => oldCancels++);
        CancellationTokenSource? pending = old;
        ComfyWorkflowRunner.ReplacePendingTextRestore(ref pending, next);
        Assert.Equal(1, oldCancels);
        Assert.Same(next, pending);
        Assert.False(next.IsCancellationRequested);
        ComfyWorkflowRunner.ReplacePendingTextRestore(ref pending, null);
        Assert.True(next.IsCancellationRequested);
        Assert.Null(pending);
    }

    [Fact]
    public void An_unrelated_callback_failure_is_not_treated_as_source_disposal()
    {
        using var old = new CancellationTokenSource();
        using var next = new CancellationTokenSource();
        var expected = new ObjectDisposedException("fixture callback");
        using var registration = old.Token.Register(() => throw expected);
        CancellationTokenSource? pending = old;
        var error = Assert.Throws<AggregateException>(() =>
            ComfyWorkflowRunner.ReplacePendingTextRestore(ref pending, next));
        Assert.Same(expected, Assert.Single(error.InnerExceptions));
        Assert.Same(next, pending);
        Assert.False(next.IsCancellationRequested);
    }
}
