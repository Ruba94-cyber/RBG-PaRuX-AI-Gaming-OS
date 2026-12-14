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
    [Fact]
    public void Story_narration_observes_native_failure_without_changing_shared_completion()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        Assert.Contains("failedForAttempt: ChatReadAloudCompletion.ForAttempt(attempt,", view);
        Assert.Contains("if (ExactScene())", view);
        Assert.Contains("StopReadAloudIf(attempt);", view);
        string devices = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/VoiceDevices.cs"));
        Assert.Contains("if (!TryRetire(player)) return;", devices);
        Assert.Contains("Complete(endedForAttempt)", devices);
        Assert.Contains("Complete(failedForAttempt ?? endedForAttempt)", devices);
        Assert.Contains("Ended?.Invoke();", devices);
    }

}
