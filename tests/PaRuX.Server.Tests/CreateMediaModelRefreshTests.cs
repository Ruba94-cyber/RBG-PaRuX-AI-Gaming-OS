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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relevant_write_fences_video_before_transport_and_until_refresh_even_when_failed(bool succeeds)
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "same");
        long? before = fixture.Refresh.ReadVideoPreferenceRevision();
        Assert.NotNull(before);
        var write = new TaskCompletionSource();
        int calls = 0;
        Exception? error = null;
        Task pending = fixture.Refresh.MutateAsync(() =>
        {
            Assert.Null(fixture.Refresh.ReadVideoPreferenceRevision());
            calls++;
            return write.Task;
        }, failure => error = failure, affectsVideoPreference: true);
        await fixture.Refresh.MutateAsync(() => { calls++; return Task.CompletedTask; }, _ => Assert.Fail(), affectsVideoPreference: true);
        Assert.Equal(1, calls);
        Assert.Null(fixture.Refresh.ReadVideoPreferenceRevision());

        if (succeeds) write.SetResult();
        else write.SetException(new InvalidOperationException("Synthetic lost or failed write."));
        Assert.Null(fixture.Refresh.ReadVideoPreferenceRevision());
        fixture.Finish(1, "same");
        await pending;
        Assert.Equal(before + 1, fixture.Refresh.ReadVideoPreferenceRevision());
        Assert.Equal(succeeds, error is null);
    }

    [Fact]
    public async Task Non_video_write_and_automatic_refresh_never_advance_the_video_epoch()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "first");
        long? before = fixture.Refresh.ReadVideoPreferenceRevision();
        var write = new TaskCompletionSource();
        Task pending = fixture.Refresh.MutateAsync(() => write.Task, _ => Assert.Fail());
        Assert.Equal(before, fixture.Refresh.ReadVideoPreferenceRevision());
        write.SetResult();
        fixture.Finish(1, "inventory-changed");
        await pending;
        fixture.Refresh.Observe(false);
        fixture.Refresh.Observe(true);
        fixture.Finish(2, "new-observation");
        Assert.Equal(before, fixture.Refresh.ReadVideoPreferenceRevision());
    }

    [Fact]
    public async Task Same_value_or_return_to_old_value_after_a_real_admitted_write_does_not_restore_old_epoch()
    {
        var fixture = new Probe();
        fixture.Refresh.Observe(true);
        fixture.Finish(0, "A");
        long? before = fixture.Refresh.ReadVideoPreferenceRevision();
        for (int i = 1; i <= 3; i++)
        {
            Task write = fixture.Refresh.MutateAsync(() => Task.CompletedTask, _ => Assert.Fail(), affectsVideoPreference: true);
            Assert.Null(fixture.Refresh.ReadVideoPreferenceRevision());
            fixture.Finish(i, i == 2 ? "B" : "A");
            await write;
            Assert.Equal(before + i, fixture.Refresh.ReadVideoPreferenceRevision());
        }
    }

    [Fact]
    public void Actual_controls_classify_only_the_explicit_video_override_and_shared_lane_write()
    {
        const string view = "src/PaRuX.App/Views/MediaModelRow.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, view))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root!.FullName, view));
        Assert.Equal(2, source.Split("affectsVideoPreference:", StringSplitOptions.None).Length - 1);
        Assert.Contains("affectsVideoPreference: kind == \"video\"",
            source[source.IndexOf("private async Task OnModelChangedAsync", StringComparison.Ordinal)..]);
        Assert.Contains("affectsVideoPreference: true", source[..source.IndexOf("internal void ApplyWorkspaceInventory()", StringComparison.Ordinal)]);
        Assert.Contains("if (_loading || _model.SelectedIndex", source);
        Assert.Contains("if (_loading || _lane.SelectedItem", source);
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
