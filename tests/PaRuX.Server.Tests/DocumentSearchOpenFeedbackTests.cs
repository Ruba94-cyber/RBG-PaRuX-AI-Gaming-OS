using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchOpenFeedbackTests
{
    [Fact]
    public async Task Retiring_results_ignores_pending_feedback_and_rejects_late_clicks()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var retired = feedback.BeginResults();
        var old = new TaskCompletionSource<string>();
        var status = new List<string>();
        int opens = 0;
        Task opening = feedback.OpenAsync(retired, () => { opens++; return old.Task; }, status.Add);

        feedback.RetireResults();
        await feedback.OpenAsync(retired, () => { opens++; return Task.FromResult("stale click"); }, status.Add);
        old.SetResult("old completion");
        await opening;

        Assert.Equal(1, opens);
        Assert.Empty(status);
    }

    [Fact]
    public async Task Replacing_results_cannot_publish_feedback_from_the_previous_list()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var previous = feedback.BeginResults();
        var old = new TaskCompletionSource<string>();
        var status = new List<string>();
        Task opening = feedback.OpenAsync(previous, () => old.Task, status.Add);

        var current = feedback.BeginResults();
        await feedback.OpenAsync(current, () => Task.FromResult("current list"), status.Add);
        old.SetResult("previous list");
        await opening;

        Assert.Equal(new[] { "current list" }, status);
    }

    [Fact]
    public async Task Hiding_suspends_retained_rows_without_reviving_the_pending_click_on_return()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var list = feedback.BeginResults();
        var pending = new TaskCompletionSource<string>();
        var status = new List<string>();
        int opens = 0;
        Task opening = feedback.OpenAsync(list, () => { opens++; return pending.Task; }, status.Add);

        feedback.Suspend();
        await feedback.OpenAsync(list, () => { opens++; return Task.FromResult("hidden click"); }, status.Add);
        feedback.Resume();
        pending.SetResult("completion from before hiding");
        await opening;

        Assert.Equal(1, opens);
        Assert.Empty(status);
        await feedback.OpenAsync(list, () => { opens++; return Task.FromResult("click after reshow"); }, status.Add);
        Assert.Equal(2, opens);
        Assert.Equal(new[] { "click after reshow" }, status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_latest_admitted_click_can_publish_in_either_completion_order(bool newerFinishesFirst)
    {
        var feedback = new DocumentSearchOpenFeedback();
        var list = feedback.BeginResults();
        var earlier = new TaskCompletionSource<string>();
        var newer = new TaskCompletionSource<string>();
        var status = new List<string>();
        Task first = feedback.OpenAsync(list, () => earlier.Task, status.Add);
        Task second = feedback.OpenAsync(list, () => newer.Task, status.Add);

        if (newerFinishesFirst)
        {
            newer.SetResult("latest click");
            await second;
        }

        earlier.SetResult("earlier click");
        await first;

        if (!newerFinishesFirst)
        {
            Assert.Empty(status);
            newer.SetResult("latest click");
            await second;
        }

        Assert.Equal(new[] { "latest click" }, status);
    }
}
