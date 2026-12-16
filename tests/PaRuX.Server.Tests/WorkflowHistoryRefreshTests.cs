using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowHistoryRefreshTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Superseded_reply_never_updates_history_or_finishes_the_current_load(bool supersededFailed, bool returnsFirst)
    {
        var refresh = new WorkflowHistoryRefresh();
        var older = new TaskCompletionSource<List<WorkflowDto>>();
        var newer = new TaskCompletionSource<List<WorkflowDto>>();
        List<WorkflowDto> newest = [new() { Id = "fixture-v2", VersionNumber = 2 }];
        var events = new List<string>();
        var first = refresh.RunAsync(_ => older.Task, _ => events.Add("published older"),
            _ => events.Add("failed older"), () => events.Add("finished older"));
        var second = refresh.RunAsync(_ => newer.Task, rows =>
        {
            Assert.Same(newest, rows);
            events.Add("published newer");
        }, _ => events.Add("failed newer"), () => events.Add("finished newer"));

        if (returnsFirst)
        {
            CompleteOlder();
            await first;
            Assert.Empty(events);
        }

        newer.SetResult(newest);
        await second;
        if (!returnsFirst)
        {
            CompleteOlder();
            await first;
        }
        Assert.Equal(new[] { "published newer", "finished newer" }, events);

        void CompleteOlder()
        {
            if (supersededFailed) older.SetException(new IOException("old fixture failure"));
            else older.SetResult([new() { Id = "fixture-v1", VersionNumber = 1 }]);
        }
    }

    [Fact]
    public async Task Current_error_remains_visible_and_old_success_cannot_replace_it()
    {
        var refresh = new WorkflowHistoryRefresh();
        var older = new TaskCompletionSource<List<WorkflowDto>>();
        var events = new List<string>();
        var first = refresh.RunAsync(_ => older.Task, _ => events.Add("published older"),
            _ => events.Add("failed older"), () => events.Add("finished older"));
        var error = new IOException("current fixture failure");
        await refresh.RunAsync(_ => Task.FromException<List<WorkflowDto>>(error),
            _ => events.Add("published newer"), exception =>
            {
                Assert.Same(error, exception);
                events.Add("failed newer");
            }, () => events.Add("finished newer"));
        older.SetResult([new() { Id = "fixture-v1", VersionNumber = 1 }]);
        await first;
        Assert.Equal(new[] { "failed newer", "finished newer" }, events);
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Retiring_the_view_retires_its_read_without_finishing_or_publishing(bool reopen, bool fails)
    {
        var refresh = new WorkflowHistoryRefresh();
        var retiredReply = new TaskCompletionSource<List<WorkflowDto>>();
        var events = new List<string>();
        CancellationToken retiredToken = default;
        var retired = refresh.RunAsync(token =>
        {
            retiredToken = token;
            return retiredReply.Task;
        }, _ => events.Add("published retired"), _ => events.Add("failed retired"), () => events.Add("finished retired"));

        refresh.Retire();
        if (reopen)
            await refresh.RunAsync(_ => Task.FromResult(new List<WorkflowDto>()),
                _ => events.Add("published reopened"), _ => events.Add("failed reopened"), () => events.Add("finished reopened"));
        if (fails) retiredReply.SetException(new IOException("retired response"));
        else retiredReply.SetResult([]);
        await retired.WaitAsync(TimeSpan.FromSeconds(8));

        Assert.True(retiredToken.IsCancellationRequested);
        Assert.Equal(reopen ? new[] { "published reopened", "finished reopened" } : Array.Empty<string>(), events);
    }

    [Fact]
    public async Task A_new_read_cancels_the_old_transport_without_waiting_for_its_result()
    {
        var refresh = new WorkflowHistoryRefresh();
        var olderReply = new TaskCompletionSource<List<WorkflowDto>>();
        CancellationToken olderToken = default;
        var events = new List<string>();
        var older = refresh.RunAsync(token =>
        {
            olderToken = token;
            return olderReply.Task;
        }, _ => events.Add("published older"), _ => events.Add("failed older"), () => events.Add("finished older"));
        await refresh.RunAsync(_ => Task.FromResult(new List<WorkflowDto>()),
            _ => events.Add("published newer"), _ => events.Add("failed newer"), () => events.Add("finished newer"));
        try
        {
            Assert.True(olderToken.IsCancellationRequested);
            await older.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(new[] { "published newer", "finished newer" }, events);
        }
        finally { olderReply.TrySetResult([]); }
    }

    [Fact]
    public async Task A_nonresponding_read_releases_busy_without_replacing_previous_results()
    {
        var refresh = new WorkflowHistoryRefresh(TimeSpan.FromMilliseconds(100));
        var lateReply = new TaskCompletionSource<List<WorkflowDto>>();
        CancellationToken deadline = default;
        var events = new List<string>();
        var read = refresh.RunAsync(token =>
        {
            deadline = token;
            return lateReply.Task;
        }, _ => events.Add("published late"), ex => events.Add(ex is TimeoutException ? "timed out" : "failed"),
            () => events.Add("finished"));
        try
        {
            await read.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(deadline.IsCancellationRequested);
            Assert.Equal(new[] { "timed out", "finished" }, events);
        }
        finally { lateReply.TrySetResult([]); }
    }

    [Fact]
    public void Hiding_or_unloading_the_workflow_workspace_retires_history_and_clears_busy()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"))
            .Replace("\r\n", "\n");
        Assert.Contains("Unloaded += (_, _) => RetireHistoryRead();", view);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireHistoryRead();", view);
        Assert.Contains("_historyRefresh.Retire();\n            SetBusy(false);", view);
        Assert.Contains("if (!IsCurrent()) return Task.CompletedTask;", view);
        Assert.Contains("ct => WorkflowClient.Current.ReadAuthoringHistoryAsync(requiredPeer, allowInitialStart, ct),", view);
    }
}
