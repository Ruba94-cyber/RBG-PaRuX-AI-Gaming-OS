using PaRuX.Server.Knowledge;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchStopTests
{
    [Fact]
    public async Task Retired_search_and_old_stop_never_cancel_or_complete_a_replacement()
    {
        using var original = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        CancellationTokenSource? current = original;
        var stop = new DocumentSearchStopOffer(original);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> PublishWhenCurrentAsync(CancellationTokenSource search)
        {
            await pending.Task;
            return ReferenceEquals(current, search);
        }

        var oldResult = PublishWhenCurrentAsync(original);
        Assert.True(stop.TryStop(current, () =>
        {
            current = null; // retire before notifying cancellation callbacks
            original.Cancel();
        }));
        current = replacement;
        Assert.False(stop.TryStop(current, () => throw new InvalidOperationException("Retired search")));
        Assert.True(original.IsCancellationRequested);
        Assert.False(replacement.IsCancellationRequested);
        pending.SetResult(true);
        Assert.False(await oldResult);
    }

    [Fact]
    public void Exact_stop_is_consumed_only_once_and_stale_button_does_not_touch_current_state()
    {
        using var original = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        var stop = new DocumentSearchStopOffer(original);
        void NoTouch() => throw new InvalidOperationException("No retirement authorized");
        Assert.False(stop.TryStop(null, NoTouch));
        Assert.False(stop.TryStop(replacement, NoTouch));
        Assert.True(stop.TryStop(original, original.Cancel));
        Assert.False(stop.TryStop(original, NoTouch));
    }

    [Fact]
    public void Cancellation_before_a_synchronous_candidate_read_does_not_call_the_reader()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => DocumentSearchReadFence.ReadCurrent(
            () => throw new InvalidOperationException("No SQL or hydration allowed"), cancelled.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancelled_candidate_or_hydration_read_never_returns_a_row_or_empty_result(bool readReturns)
    {
        using var cancelled = new CancellationTokenSource();
        bool entered = false;
        Assert.Throws<OperationCanceledException>(() => DocumentSearchReadFence.ReadCurrent(() =>
        {
            entered = true;
            cancelled.Cancel();
            return readReturns;
        }, cancelled.Token));
        Assert.True(entered);
    }

    [Fact]
    public void Uncancelled_reader_keeps_row_order_and_stops_at_eof()
    {
        using var rows = ((IEnumerable<int>)new[] { 9, 4, 2 }).GetEnumerator();
        var found = new List<int>();
        while (DocumentSearchReadFence.ReadCurrent(rows.MoveNext, CancellationToken.None))
            found.Add(rows.Current);
        Assert.Equal(new[] { 9, 4, 2 }, found);
    }
}
