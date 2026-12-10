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
    public void Media_search_finishes_on_live_controls_without_a_whole_hub_refresh()
    {
        string root = FindRepositoryRoot();
        string media = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Views", "ModelHubView.MediaCatalogue.cs"));
        string hub = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
        string tabs = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Views", "ModelHubView.Tabs.cs"));
        string search = Between(media, "private async Task SearchMediaDiscoveryAsync", "private void InvalidatePendingMediaSearch");
        string invalidate = Between(media, "private void InvalidatePendingMediaSearch", "private void SetMediaSearchFeedback");

        Assert.Contains("_mediaSearchButton = searchButton;", media, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(_mediaSearchButton, button)", search, StringComparison.Ordinal);
        Assert.Contains("await _mediaSearchRequest.RunAsync(", search, StringComparison.Ordinal);
        Assert.Contains("() => _activeTab == ModelHubTab.Media", search, StringComparison.Ordinal);
        Assert.Contains("string.Equals(_mediaLane, requestedLane, StringComparison.OrdinalIgnoreCase)", search, StringComparison.Ordinal);
        Assert.Contains("_mediaSearching = false;", search, StringComparison.Ordinal);
        Assert.Contains("if (_mediaSearchButton is { } currentButton) currentButton.IsEnabled = true;", search, StringComparison.Ordinal);
        Assert.Contains("SetMediaSearchFeedback(_mediaSearchFeedback);", search, StringComparison.Ordinal);
        Assert.Contains("RenderMediaSearchResults();", search, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshAllAsync", search, StringComparison.Ordinal);
        Assert.DoesNotContain("_status.Text", search, StringComparison.Ordinal);
        Assert.Contains("_mediaSearchRequest.Invalidate();", invalidate, StringComparison.Ordinal);
        Assert.Contains("InvalidatePendingMediaSearch();", Between(media, "tab.Click +=", "laneRow.Children.Add(tab)"), StringComparison.Ordinal);
        Assert.Contains("InvalidatePendingMediaSearch();", Between(hub, "public void OnHidden", "private bool _shownByCaller"), StringComparison.Ordinal);
        Assert.Contains("if (_activeTab == ModelHubTab.Media && tab != ModelHubTab.Media) InvalidatePendingMediaSearch();", tabs, StringComparison.Ordinal);
    }

    private static string Between(string text, string first, string after)
    {
        int start = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf(after, start + first.Length, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "PaRuX.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException("PaRuX.sln could not be located.");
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
