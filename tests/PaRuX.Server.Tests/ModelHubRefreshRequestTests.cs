using System.Collections.Concurrent;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubRefreshRequestTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Superseded_refresh_cannot_publish_or_clear_busy_for_a_delayed_provider(
        bool completesBeforeReplacement, bool succeeds)
    {
        var slot = new ModelHubRefreshRequest();
        var effects = new ConcurrentQueue<string>();
        var delayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        Task previous = RunRefresh(ct => { oldToken = ct; return delayed.Task; }, "old");
        Task latest = RunRefresh(_ => replacement.Task, "new");

        Assert.True(oldToken.IsCancellationRequested);
        // Provider deliberately ignores cancellation and can still use its own token while pending.
        Assert.True(oldToken.WaitHandle.WaitOne(0));

        void FinishDelayed()
        {
            if (succeeds) delayed.SetResult("old catalog");
            else delayed.SetException(new InvalidOperationException("old provider error"));
        }

        if (completesBeforeReplacement)
        {
            FinishDelayed();
            await previous;
            Assert.Empty(effects);
        }
        replacement.SetResult("new catalog");
        await latest;
        if (!completesBeforeReplacement)
        {
            FinishDelayed();
            await previous;
        }
        Assert.Equal(new[] { "new catalog", "new idle" }, effects.ToArray());
        Assert.Throws<ObjectDisposedException>(() => oldToken.WaitHandle);

        async Task RunRefresh(Func<CancellationToken, Task<string>> provider, string label)
        {
            await using var request = slot.Begin();
            try
            {
                string result = await request.Start(provider);
                if (request.IsCurrent) effects.Enqueue(result);
            }
            catch (Exception ex)
            {
                if (request.IsCurrent) effects.Enqueue(ex.Message);
            }
            finally
            {
                if (request.IsCurrent) effects.Enqueue(label + " idle");
            }
        }
    }

    [Fact]
    public async Task One_synchronous_provider_failure_does_not_skip_joining_delayed_siblings()
    {
        var slot = new ModelHubRefreshRequest();
        var delayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        Task refresh = RunRefresh();

        slot.Invalidate();
        Assert.True(token.WaitHandle.WaitOne(0));
        Assert.False(refresh.IsCompleted);
        delayed.SetResult("delayed catalog");
        await Assert.ThrowsAsync<InvalidOperationException>(() => refresh);
        Assert.Throws<ObjectDisposedException>(() => token.WaitHandle);

        async Task RunRefresh()
        {
            await using var request = slot.Begin();
            Task<string> first = request.Start(ct => { token = ct; return delayed.Task; });
            Task<string> second = request.Start<string>(_ => throw new InvalidOperationException("provider initialization"));
            Assert.True(second.IsFaulted);
            await Task.WhenAll(first, second);
        }
    }

    [Fact]
    public async Task Hiding_the_view_invalidates_pending_provider_but_does_not_dispose_its_token()
    {
        var slot = new ModelHubRefreshRequest();
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        await using (var request = slot.Begin())
        {
            Task<string> pending = request.Start(ct => { token = ct; return release.Task; });
            slot.Invalidate();
            Assert.False(request.IsCurrent);
            Assert.True(token.WaitHandle.WaitOne(0));
            release.SetResult("late catalog");
            Assert.Equal("late catalog", await pending);
            Assert.False(request.IsCurrent);
        }
        Assert.Throws<ObjectDisposedException>(() => token.WaitHandle);
    }

    [Fact]
    public void The_view_uses_its_leased_token_and_gates_publish_error_and_busy_cleanup()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
        int begin = view.IndexOf("private async Task RefreshAllAsync()", StringComparison.Ordinal);
        int end = view.IndexOf("private void InvalidatePendingRefresh", begin, StringComparison.Ordinal);
        string refresh = view[begin..end];
        Assert.Contains("await using var request = _refreshRequest.Begin()", refresh);
        Assert.Contains("request.Start(ct => ModelRoutingClient.Current.ReadManagedInventoryForReviewAsync(ct))", refresh);
        Assert.Contains("await Task.WhenAll", refresh);
        Assert.Contains("if (!request.IsCurrent || generation != _refreshGeneration) return;", refresh);
        Assert.Equal(2, refresh.Split("request.IsCurrent && generation == _refreshGeneration").Length - 1);
        Assert.Contains("_refreshRequest.Invalidate();", view[end..]);
    }
}
