using System.Reflection;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmbeddingColdLoadCancellationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_follower_stops_without_settling_shared_load(bool strictBatch)
    {
        using var engine = new EmbeddingService(string.Empty);
        using var cancel = new CancellationTokenSource();
        var shared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Field("_coldLoad").SetValue(engine, shared);

        var thread = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> waiting = Task.Factory.StartNew(() =>
        {
            thread.SetResult(Thread.CurrentThread);
            return strictBatch
                ? engine.TryEmbedStrictBatch(["fixture"], cancel.Token, out _) is not null
                : engine.TryEmbed("fixture", out _, cancel.Token) is not null;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Thread follower = await thread.Task.WaitAsync(Timeout);
            // The one admitted borrow must already be waiting before we cancel.
            Assert.True(SpinWait.SpinUntil(() => (int)Field("_inFlight").GetValue(engine)! == 1
                && (follower.ThreadState & ThreadState.WaitSleepJoin) != 0, Timeout));
            cancel.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Timeout));
            Assert.Equal(cancel.Token, error.CancellationToken);
            Assert.False(shared.Task.IsCompleted);
            Assert.Equal(0, (int)Field("_inFlight").GetValue(engine)!);
        }
        finally
        {
            shared.TrySetResult(false);
            try { await waiting.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        Assert.Null(engine.TryEmbed("fixture"));
    }

    private static FieldInfo Field(string name) =>
        typeof(EmbeddingService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
}
