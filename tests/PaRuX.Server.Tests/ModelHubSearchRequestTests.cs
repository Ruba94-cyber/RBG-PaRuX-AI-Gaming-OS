using System.Collections.Concurrent;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubSearchRequestTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Superseded_provider_cannot_publish_results_errors_or_busy_cleanup(
        bool oldSucceeds, bool oldFinishesFirst)
    {
        var request = new ModelHubSearchRequest();
        var changes = new ConcurrentQueue<string>();
        var oldResponse = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextResponse = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        CancellationToken nextToken = default;
        Task previous = request.RunAsync(
            ct => { oldToken = ct; return oldResponse.Task; },
            result => changes.Enqueue(result), ex => changes.Enqueue(ex.Message),
            () => changes.Enqueue("old idle"), () => true);
        Task latest = request.RunAsync(
            ct => { nextToken = ct; return nextResponse.Task; },
            result => changes.Enqueue(result), ex => changes.Enqueue(ex.Message),
            () => changes.Enqueue("new idle"), () => true);

        // A provider can still access its token while ignoring cancellation. The token source
        // belongs to that invocation, so replacing it may signal but cannot dispose it yet.
        Assert.True(oldToken.IsCancellationRequested);
        Assert.True(oldToken.WaitHandle.WaitOne(0));
        Assert.False(nextToken.IsCancellationRequested);

        void CompleteOld()
        {
            if (oldSucceeds) oldResponse.SetResult("old rows");
            else oldResponse.SetException(new InvalidOperationException("old failure"));
        }

        if (oldFinishesFirst)
        {
            CompleteOld();
            await previous;
            Assert.Empty(changes);
            Assert.False(nextToken.IsCancellationRequested);
        }
        nextResponse.SetResult("new rows");
        await latest;
        if (!oldFinishesFirst)
        {
            CompleteOld();
            await previous;
        }
        Assert.Equal(new[] { "new rows", "new idle" }, changes.ToArray());
        Assert.Throws<ObjectDisposedException>(() => oldToken.WaitHandle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaving_the_view_or_losing_refresh_ownership_prevents_stale_publication(bool invalidate)
    {
        var request = new ModelHubSearchRequest();
        var changes = new ConcurrentQueue<string>();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        bool ownsView = true;
        Task previous = request.RunAsync(
            ct => { token = ct; return pending.Task; },
            result => changes.Enqueue(result), ex => changes.Enqueue(ex.Message),
            () => changes.Enqueue("old idle"), () => ownsView);
        if (invalidate) request.Invalidate();
        else ownsView = false;
        Assert.Equal(invalidate, token.IsCancellationRequested);
        pending.SetResult("late rows");
        await previous;
        Assert.Empty(changes);
        Assert.Throws<ObjectDisposedException>(() => token.WaitHandle);
    }

    [Fact]
    public async Task A_stale_providers_throwing_cancellation_callback_does_not_fail_the_replacement()
    {
        var request = new ModelHubSearchRequest();
        var changes = new ConcurrentQueue<string>();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous = request.RunAsync(
            ct =>
            {
                ct.Register(() => throw new InvalidOperationException("old cancellation callback"));
                return pending.Task;
            },
            result => changes.Enqueue(result), ex => changes.Enqueue(ex.Message),
            () => changes.Enqueue("old idle"), () => true);

        Task latest = request.RunAsync(
            _ => Task.FromResult("new rows"), result => changes.Enqueue(result), ex => changes.Enqueue(ex.Message),
            () => changes.Enqueue("new idle"), () => true);
        pending.SetResult("old rows");
        await Task.WhenAll(previous, latest);
        Assert.Equal(new[] { "new rows", "new idle" }, changes.ToArray());
    }

    [Fact]
    public async Task Current_provider_failure_keeps_its_error_and_clears_its_busy_indicator()
    {
        var request = new ModelHubSearchRequest();
        var changes = new ConcurrentQueue<string>();
        await request.RunAsync(
            _ => Task.FromException<string>(new InvalidOperationException("provider error")),
            result => changes.Enqueue(result), ex => changes.Enqueue(ex.Message),
            () => changes.Enqueue("idle"), () => true);
        Assert.Equal(new[] { "provider error", "idle" }, changes.ToArray());
    }
}
