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
        var first = refresh.RunAsync(() => older.Task, _ => events.Add("published older"),
            _ => events.Add("failed older"), () => events.Add("finished older"));
        var second = refresh.RunAsync(() => newer.Task, rows =>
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
        var first = refresh.RunAsync(() => older.Task, _ => events.Add("published older"),
            _ => events.Add("failed older"), () => events.Add("finished older"));
        var error = new IOException("current fixture failure");
        await refresh.RunAsync(() => Task.FromException<List<WorkflowDto>>(error),
            _ => events.Add("published newer"), exception =>
            {
                Assert.Same(error, exception);
                events.Add("failed newer");
            }, () => events.Add("finished newer"));
        older.SetResult([new() { Id = "fixture-v1", VersionNumber = 1 }]);
        await first;
        Assert.Equal(new[] { "failed newer", "finished newer" }, events);
    }
}
