using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrivateComicPanelJobsTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Move(TimeSpan by) => _timestamp += by.Ticks;
    }

    private static readonly Guid Desktop = Guid.NewGuid();
    private static readonly PrivateComicPanelModel Model = new("reviewed-standard", new string('b', 64), new string('c', 64));
    private static PrivateComicPanelRequest Request() => new(Guid.NewGuid(), "A lighthouse in watercolor", Model);
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR4nGOo/w8AAgABf//RyUkAAAAASUVORK5CYII=");

    [Fact]
    public void Observation_is_read_only_and_retained_bytes_require_the_exact_local_receipt()
    {
        var jobs = new PrivateComicPanelJobs(new ManualClock());
        var request = Request();
        var handle = jobs.TryReserve(Desktop, request, Model, false)!;
        for (int n = 0; n < 5; n++)
            Assert.Equal(PrivateComicPanelJobPhase.Reserved, jobs.Observe(Desktop, handle).Phase);
        Assert.Null(jobs.TryReserve(Desktop, request, Model, false));
        Assert.Null(jobs.TryTakeForDispatch(Guid.NewGuid(), handle, Model, false));
        var dispatch = jobs.TryTakeForDispatch(Desktop, handle, Model, false)!;
        Assert.Equal(request, dispatch.Request);
        Assert.Null(jobs.TryTakeForDispatch(Desktop, handle, Model, false));
        Assert.Equal(PrivateComicPanelJobPhase.Rendering, jobs.Observe(Desktop, handle).Phase);
        var png = Png();
        Assert.False(jobs.Finish(Desktop, dispatch with { }, png, false));
        Assert.True(jobs.Finish(Desktop, dispatch, png, false));
        Array.Clear(png);
        var exact = jobs.Observe(Desktop, handle);
        Assert.Equal(PrivateComicPanelJobPhase.Ready, exact.Phase);
        Assert.Equal(Png().Length, exact.PngLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Png())).ToLowerInvariant(), exact.Sha256);
        Assert.Null(jobs.ReadReady(Guid.NewGuid(), handle, exact.Sha256!));
        Assert.Null(jobs.ReadReady(Desktop, handle with { AttemptId = Guid.NewGuid() }, exact.Sha256!));
        Assert.Null(jobs.ReadReady(Desktop, handle, new string('a', 64)));
        Assert.Equal(jobs.Observe(Desktop, handle with { JobId = Guid.NewGuid() }), jobs.Observe(Guid.NewGuid(), handle));
        using var first = jobs.ReadReady(Desktop, handle, exact.Sha256!);
        Assert.NotNull(first);
        Assert.Equal(Png(), first.Png);
        first.Dispose();
        Assert.All(first.Png, value => Assert.Equal(0, value));
        using var second = jobs.ReadReady(Desktop, handle, exact.Sha256!);
        Assert.Equal(Png(), second?.Png);
        Assert.False(jobs.Finish(Desktop, dispatch, Png(), false));
    }

    [Theory]
    [InlineData("missing-selection")]
    [InlineData("publisher-changed")]
    [InlineData("runtime-changed")]
    [InlineData("gaming")]
    [InlineData("unapproved-desktop")]
    [InlineData("invalid-attempt")]
    [InlineData("pathy-model")]
    [InlineData("invalid-prompt")]
    public void Reservation_fails_closed_before_admitting_a_job(string condition)
    {
        var jobs = new PrivateComicPanelJobs(new ManualClock());
        var request = Request();
        var desktop = Desktop;
        PrivateComicPanelModel? admitted = Model;
        if (condition == "missing-selection") admitted = null;
        if (condition == "publisher-changed") admitted = Model with { PublisherSha256 = new string('d', 64) };
        if (condition == "runtime-changed") admitted = Model with { RuntimeSha256 = new string('d', 64) };
        if (condition == "unapproved-desktop") desktop = Guid.Empty;
        if (condition == "invalid-attempt") request = request with { AttemptId = Guid.Empty };
        if (condition == "pathy-model")
        {
            admitted = Model with { VariantId = "some/path" };
            request = request with { ExactLocalModel = admitted };
        }
        if (condition == "invalid-prompt") request = request with { ReviewedPrompt = new string('x', 4_001) };
        Assert.Null(jobs.TryReserve(desktop, request, admitted, condition == "gaming"));
        Assert.NotNull(jobs.TryReserve(Desktop, Request(), Model, false)); // refused input did not occupy the worker
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_retired_model_or_gaming_at_dispatch_cannot_be_replaced_or_replayed(bool gaming)
    {
        var jobs = new PrivateComicPanelJobs(new ManualClock());
        var request = Request();
        var saved = jobs.TryReserve(Desktop, request, Model, false)!;
        Assert.Null(jobs.TryTakeForDispatch(Desktop, saved, gaming ? Model : null, gaming));
        Assert.Equal(PrivateComicPanelJobPhase.Refused, jobs.Observe(Desktop, saved).Phase);
        Assert.Null(jobs.TryTakeForDispatch(Desktop, saved, Model, false));
        Assert.Null(jobs.TryReserve(Desktop, request, Model, false));
    }

    [Theory]
    [InlineData("not-png")]
    [InlineData("dimensions")]
    [InlineData("truncated")]
    [InlineData("gaming")]
    public void Refused_output_is_not_observable_as_a_private_asset(string condition)
    {
        var jobs = new PrivateComicPanelJobs(new ManualClock());
        var handle = jobs.TryReserve(Desktop, Request(), Model, false)!;
        var dispatch = jobs.TryTakeForDispatch(Desktop, handle, Model, false)!;
        var png = Png();
        if (condition == "not-png") png = [0xff, 0xd8, 0xff, 0xd9];
        if (condition == "truncated") png = png[..^12];
        if (condition == "dimensions") BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16..), 9000);
        Assert.False(jobs.Finish(Desktop, dispatch, png, condition == "gaming"));
        Assert.Equal(new PrivateComicPanelObservation(PrivateComicPanelJobPhase.Refused, null, null), jobs.Observe(Desktop, handle));
    }

    [Fact]
    public void Timed_out_render_does_not_free_the_worker_until_exact_exit()
    {
        var clock = new ManualClock();
        var jobs = new PrivateComicPanelJobs(clock);
        var request = Request();
        var old = jobs.TryReserve(Desktop, request, Model, false)!;
        var dispatch = jobs.TryTakeForDispatch(Desktop, old, Model, false)!;
        clock.Move(TimeSpan.FromMinutes(10));
        Assert.Equal(PrivateComicPanelJobPhase.Unavailable, jobs.Observe(Desktop, old).Phase);
        Assert.Null(jobs.TryReserve(Desktop, Request(), Model, false));
        Assert.False(jobs.AcknowledgeWorkerExit(Desktop, dispatch with { }));
        Assert.True(jobs.AcknowledgeWorkerExit(Desktop, dispatch));
        Assert.False(jobs.AcknowledgeWorkerExit(Desktop, dispatch));
        Assert.Null(jobs.TryReserve(Desktop, request, Model, false));
        Assert.NotNull(jobs.TryReserve(Desktop, Request(), Model, false));
    }

    [Fact]
    public void Expiry_and_core_restart_do_not_recreate_an_old_attempt_on_observation()
    {
        var clock = new ManualClock();
        var jobs = new PrivateComicPanelJobs(clock);
        var request = Request();
        var reserved = jobs.TryReserve(Desktop, request, Model, false)!;
        var dispatch = jobs.TryTakeForDispatch(Desktop, reserved, Model, false)!;
        Assert.True(jobs.Finish(Desktop, dispatch, Png(), false));
        string digest = jobs.Observe(Desktop, reserved).Sha256!;
        clock.Move(TimeSpan.FromMinutes(5));
        Assert.Null(jobs.ReadReady(Desktop, reserved, digest));
        Assert.Null(jobs.TryReserve(Desktop, request, Model, false));
        clock.Move(TimeSpan.FromMinutes(-5));
        Assert.Null(jobs.ReadReady(Desktop, reserved, digest));
        var restarted = new PrivateComicPanelJobs(clock);
        Assert.Equal(PrivateComicPanelJobPhase.Unavailable, restarted.Observe(Desktop, reserved).Phase);
        Assert.Null(restarted.TryTakeForDispatch(Desktop, reserved, Model, false));
        Assert.Null(restarted.ReadReady(Desktop, reserved, digest));
    }

    [Fact]
    public void No_new_result_silently_displaces_an_unexpired_panel()
    {
        var clock = new ManualClock();
        var jobs = new PrivateComicPanelJobs(clock);
        var handles = new List<PrivateComicPanelJobHandle>();
        for (int n = 0; n < 4; n++)
        {
            var handle = jobs.TryReserve(Desktop, Request(), Model, false)!;
            Assert.NotNull(handle);
            handles.Add(handle);
            var dispatch = jobs.TryTakeForDispatch(Desktop, handle, Model, false)!;
            Assert.True(jobs.Finish(Desktop, dispatch, Png(), false));
        }
        Assert.Null(jobs.TryReserve(Desktop, Request(), Model, false));
        Assert.All(handles, handle => Assert.Equal(PrivateComicPanelJobPhase.Ready, jobs.Observe(Desktop, handle).Phase));
        clock.Move(TimeSpan.FromMinutes(5));
        Assert.All(handles, handle => Assert.Equal(PrivateComicPanelJobPhase.Unavailable, jobs.Observe(Desktop, handle).Phase));
        Assert.NotNull(jobs.TryReserve(Desktop, Request(), Model, false));
    }

    [Fact]
    public async Task The_exact_reservation_grants_only_one_dispatch_with_concurrent_takers()
    {
        var jobs = new PrivateComicPanelJobs(new ManualClock());
        var handle = jobs.TryReserve(Desktop, Request(), Model, false)!;
        var values = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => jobs.TryTakeForDispatch(Desktop, handle, Model, false))));
        var dispatch = Assert.Single(values.OfType<PrivateComicPanelDispatch>());
        Assert.True(jobs.AcknowledgeWorkerExit(Desktop, dispatch));
    }

    [Fact]
    public void Abandonment_is_exact_and_never_claims_a_running_renderer_has_exited()
    {
        var jobs = new PrivateComicPanelJobs(new ManualClock());
        var request = Request();
        var reserved = jobs.TryReserve(Desktop, request, Model, false)!;
        Assert.False(jobs.AbandonReservation(Guid.NewGuid(), reserved));
        Assert.True(jobs.AbandonReservation(Desktop, reserved));
        Assert.Null(jobs.TryReserve(Desktop, request, Model, false));
        var running = jobs.TryReserve(Desktop, Request(), Model, false)!;
        var dispatch = jobs.TryTakeForDispatch(Desktop, running, Model, false)!;
        Assert.False(jobs.AbandonReservation(Desktop, running));
        Assert.Null(jobs.TryReserve(Desktop, Request(), Model, false));
        Assert.True(jobs.AcknowledgeWorkerExit(Desktop, dispatch));
    }

    [Fact]
    public void Private_panel_jobs_are_not_registered_or_projected_by_ordinary_media()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string server = Path.Combine(root.FullName, "src", "PaRuX.Server");
        var references = Directory.EnumerateFiles(server, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(path => File.ReadAllText(path).Contains(nameof(PrivateComicPanelJobs), StringComparison.Ordinal));
        Assert.Equal("PrivateComicPanelJobs.cs", Path.GetFileName(Assert.Single(references)));
    }

    [Fact]
    public void Reservation_expiry_cannot_be_reversed_or_credited_to_a_new_dispatch()
    {
        var clock = new ManualClock();
        var jobs = new PrivateComicPanelJobs(clock);
        var request = Request();
        var reserved = jobs.TryReserve(Desktop, request, Model, false)!;
        clock.Move(TimeSpan.FromMinutes(2));
        Assert.Null(jobs.TryTakeForDispatch(Desktop, reserved, Model, false));
        clock.Move(TimeSpan.FromMinutes(-2));
        Assert.Null(jobs.TryReserve(Desktop, request, Model, false));
        Assert.NotNull(jobs.TryReserve(Desktop, Request(), Model, false));
    }
}
