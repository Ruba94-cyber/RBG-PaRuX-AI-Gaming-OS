using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatReadAloudCompletionTests
{
    [Fact]
    public void Queued_completion_cannot_stop_the_new_clip_after_the_owner_switches()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        CancellationTokenSource? active = first;
        var dispatcher = new Queue<Action>();
        int stopped = 0;
        var ended = ChatReadAloudCompletion.ForAttempt(first, () => active, dispatcher.Enqueue, () => stopped++);
        ended();
        Assert.Single(dispatcher);

        active = second;
        dispatcher.Dequeue()();
        Assert.Equal(0, stopped);

        ChatReadAloudCompletion.ForAttempt(second, () => active, dispatcher.Enqueue,
            () => { stopped++; active = null; })();
        dispatcher.Dequeue()();
        Assert.Equal(1, stopped);
        Assert.Null(active);
    }

    [Fact]
    public void Stopped_or_disposed_attempt_does_not_touch_a_later_owner()
    {
        using var first = new CancellationTokenSource();
        CancellationTokenSource? active = first;
        var dispatcher = new Queue<Action>();
        int stopped = 0;
        var ended = ChatReadAloudCompletion.ForAttempt(first, () => active, dispatcher.Enqueue, () => stopped++);
        ended();
        first.Dispose();
        active = null;
        dispatcher.Dequeue()();
        Assert.Equal(0, stopped);
    }

    [Fact]
    public void Disposed_intake_token_can_still_identify_the_current_native_completion()
    {
        using var attempt = new CancellationTokenSource();
        var dispatcher = new Queue<Action>();
        bool stopped = false;
        ChatReadAloudCompletion.ForAttempt(attempt, () => attempt, dispatcher.Enqueue, () => stopped = true)();
        attempt.Dispose();
        dispatcher.Dequeue()();
        Assert.True(stopped);
    }
}
