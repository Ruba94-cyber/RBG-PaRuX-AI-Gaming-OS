using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalInferenceEngineCoordinatorStopTests
{
    [Fact]
    public async Task Failed_stops_do_not_skip_owned_peers_and_never_report_success()
    {
        var expected = new InvalidOperationException("Fixture exit uncertain");
        var timeout = new OperationCanceledException("Fixture internal timeout");
        var order = new List<int>();

        InvalidOperationException result = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalInferenceEngineCoordinator.StopOwnedAlternativesAsync(
                [
                    _ => { order.Add(1); throw expected; },
                    _ => { order.Add(2); return Task.FromException(timeout); },
                    _ => { order.Add(3); return Task.CompletedTask; }
                ],
                CancellationToken.None));

        Assert.Equal([1, 2, 3], order);
        Assert.Equal([expected, timeout], Assert.IsType<AggregateException>(result.InnerException).InnerExceptions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_cancellation_prevents_new_stops_and_is_not_reported_as_cleanup_failure(bool stopFaults)
    {
        using var cancel = new CancellationTokenSource();
        bool laterCalled = false;
        OperationCanceledException result = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalInferenceEngineCoordinator.StopOwnedAlternativesAsync(
                [
                    ct =>
                    {
                        Assert.Equal(cancel.Token, ct);
                        cancel.Cancel();
                        return stopFaults ? Task.FromException(new IOException("Fixture cancellation race")) : Task.CompletedTask;
                    },
                    _ => { laterCalled = true; return Task.CompletedTask; }
                ],
                cancel.Token));

        Assert.Equal(cancel.Token, result.CancellationToken);
        Assert.False(laterCalled);
    }

    [Fact]
    public async Task Nothing_to_stop_honors_pre_cancel_and_successful_stops_return_normally()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalInferenceEngineCoordinator.StopOwnedAlternativesAsync([], cancel.Token));
        await LocalInferenceEngineCoordinator.StopOwnedAlternativesAsync(
            [_ => Task.CompletedTask, _ => Task.CompletedTask], CancellationToken.None);
    }
}
