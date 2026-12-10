using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateMediaModelRefreshTests
{
    [Fact]
    public void Combined_visibility_starts_one_read_pair_and_kind_switches_are_local()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(false);
        Assert.Empty(fixture.Lanes);
        fixture.Refresh.Observe(true);
        fixture.Refresh.Observe(true); // Loaded, Visibility and OnShown can coalesce.
        Assert.Single(fixture.Lanes);
        Assert.Single(fixture.Models);
        fixture.Finish(0, "first");
        Assert.Equal("first-edit", fixture.Refresh.Current!.ForKind("edit")!.CurrentFile);
        Assert.Equal("first-image", fixture.Refresh.Current.ForKind("image")!.CurrentFile);
        Assert.Null(fixture.Refresh.Current.ForKind("IMAGE"));
        Assert.Single(fixture.Lanes);
        Assert.Single(fixture.Models);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lane_and_inventory_fail_independently(bool laneFails)
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        var failure = new InvalidOperationException("Fixture read failure.");
        if (laneFails)
        {
            fixture.Lanes[0].Reply.SetException(failure);
            fixture.Models[0].Reply.SetResult(Models("valid"));
        }
        else
        {
            fixture.Lanes[0].Reply.SetResult(Lane("valid"));
            fixture.Models[0].Reply.SetException(failure);
        }
        var batch = Assert.IsType<CreateMediaModelRefresh.Batch>(fixture.Refresh.Current);
        Assert.Equal(laneFails ? null : "valid", batch.Lane.Value?.Lane);
        Assert.Equal(laneFails ? "valid-edit" : null, batch.ForKind("edit")?.CurrentFile);
        Assert.Same(failure, laneFails ? batch.Lane.Error : batch.Checkpoints.Error);
        Assert.Null(laneFails ? batch.Checkpoints.Error : batch.Lane.Error);
    }

    [Fact]
    public void Collapse_cancels_previous_epoch_and_ignores_noncooperative_old_results()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Refresh.Observe(false);
        Assert.True(fixture.Lanes[0].Token.IsCancellationRequested);
        Assert.True(fixture.Models[0].Token.IsCancellationRequested);
        Assert.Null(fixture.Refresh.Current);
        fixture.Refresh.Observe(true);
        fixture.Refresh.Observe(true);
        Assert.Equal(2, fixture.Lanes.Count);
        Assert.Equal(2, fixture.Models.Count);
        Assert.NotEqual(fixture.Lanes[0].Token, fixture.Lanes[1].Token);
        fixture.Finish(1, "latest");
        int repaints = fixture.Repaints;
        fixture.Finish(0, "retired");
        Assert.Equal(repaints, fixture.Repaints);
        Assert.Equal("latest-edit", fixture.Refresh.Current!.ForKind("edit")!.CurrentFile);
    }

    [Fact]
    public async Task Exact_setting_write_serializes_and_refetches_once_without_reusing_previous_inventory()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "old");
        TaskCompletionSource write = new();
        int writes = 0;
        Task mutation = fixture.Refresh.MutateAsync(() => { writes++; return write.Task; }, _ => Assert.Fail());
        await fixture.Refresh.MutateAsync(() => { writes++; return Task.CompletedTask; }, _ => Assert.Fail());
        Assert.Equal(1, writes);
        Assert.Null(fixture.Refresh.Current);
        Assert.Single(fixture.Lanes);
        write.SetResult();
        Assert.Equal(2, fixture.Lanes.Count);
        Assert.Equal(2, fixture.Models.Count);
        fixture.Finish(1, "saved");
        await mutation;
        Assert.Equal("saved-edit", fixture.Refresh.Current!.ForKind("edit")!.CurrentFile);
    }

    [Fact]
    public async Task Write_failure_from_previous_visibility_does_not_paint_new_epoch()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "old");
        TaskCompletionSource write = new();
        var mutation = fixture.Refresh.MutateAsync(() => write.Task, _ => Assert.Fail());
        fixture.Refresh.Observe(false);
        fixture.Refresh.Observe(true);
        Assert.Single(fixture.Lanes);
        write.SetException(new InvalidOperationException("Retired visual context."));
        fixture.Finish(1, "new");
        await mutation;
        Assert.Equal(2, fixture.Lanes.Count);
        Assert.Equal(2, fixture.Models.Count);
        Assert.Equal("new-edit", fixture.Refresh.Current!.ForKind("edit")!.CurrentFile);
    }

    [Fact]
    public async Task Same_visible_write_failure_is_reported_only_after_fresh_inventory()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "before");
        var failure = new InvalidOperationException("Rejected model fixture.");
        Exception? reported = null;
        Task mutation = fixture.Refresh.MutateAsync(() => Task.FromException(failure), error => reported = error);
        Assert.Null(reported);
        Assert.Null(fixture.Refresh.Current);
        fixture.Finish(1, "after");
        await mutation;
        Assert.Same(failure, reported);
        Assert.Equal("after-edit", fixture.Refresh.Current!.ForKind("edit")!.CurrentFile);
    }

    [Fact]
    public async Task Hidden_workspace_does_not_refetch_or_report_after_a_write_finishes()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "old");
        TaskCompletionSource write = new();
        var mutation = fixture.Refresh.MutateAsync(() => write.Task, _ => Assert.Fail());
        fixture.Refresh.Observe(false);
        write.SetException(new InvalidOperationException("Hidden visual context."));
        await mutation;
        Assert.Single(fixture.Lanes);
        Assert.Single(fixture.Models);
        Assert.Null(fixture.Refresh.Current);
    }

    private static MediaLaneStatus Lane(string label) => new() { Lane = label };
    private static List<MediaCheckpointStatus> Models(string label) =>
        [new() { Type = "edit", CurrentFile = label + "-edit" }, new() { Type = "image", CurrentFile = label + "-image" }];

    private sealed class Probe
    {
        internal readonly List<(CancellationToken Token, TaskCompletionSource<MediaLaneStatus> Reply)> Lanes = [];
        internal readonly List<(CancellationToken Token, TaskCompletionSource<List<MediaCheckpointStatus>> Reply)> Models = [];
        internal CreateMediaModelRefresh Refresh { get; }
        internal int Repaints;

        internal Probe() => Refresh = new(
            token => Queue(Lanes, token),
            token => Queue(Models, token),
            () => Repaints++);

        internal void Finish(int index, string label)
        {
            Lanes[index].Reply.SetResult(Lane(label));
            Models[index].Reply.SetResult(CreateMediaModelRefreshTests.Models(label));
        }

        private static Task<T> Queue<T>(List<(CancellationToken Token, TaskCompletionSource<T> Reply)> calls, CancellationToken token)
        {
            TaskCompletionSource<T> reply = new();
            calls.Add((token, reply));
            return reply.Task;
        }
    }
}
